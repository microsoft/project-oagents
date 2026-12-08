using Orleans.Durable.Messaging;

namespace Oagents.Runtime;

/// <summary>One event's handling: the events the handler stages, which commit with its state when it returns.</summary>
/// <remarks>
/// <para>
/// Staged events wait here until the handler returns, rather than in the outbox: the outbox writes into the activation's
/// journal buffer, which a delivery that interleaves with an awaiting handler persists, so an event staged before an await
/// would commit even if the handler then threw.
/// </para>
/// <para>
/// The turn checks each event where the handler stages it, which can catch the exception: an agent sending itself the event
/// it's handling; two different events with one identity in the turn; and a different event with the identity of one the
/// agent sent another agent before, which isn't delivered yet (<see cref="SentEvents"/>). Retrying can't change any of
/// them, so a handler that lets the exception escape dead-letters its event. A different event with the identity of one the
/// agent sent itself before, which it hasn't handled yet, throws when the turn commits, where the agent's own inbox sees
/// it: the runtime then restarts the agent to discard the turn, and retries the event.
/// </para>
/// </remarks>
internal sealed class AgentTurn(AgentContext agent, IInboxHandlerContext delivery, AgentEvent @event, int attempt, CancellationToken cancellationToken)
    : EventContext
{
    private readonly List<Staged> _staged = [];
    private readonly Dictionary<MessageId, Staged> _byIdentity = [];
    private readonly Dictionary<string, Staged> _byEvent = new(StringComparer.Ordinal);
    private List<EphemeralMessage>? _ephemeral;
    private Dictionary<string, ScheduleEntry?>? _schedules;
    private HashSet<(string Source, string Id, string Type, string Operation, AgentId? Receiver)>? _published;

    public override AgentId Agent => agent.Id;

    public override AgentEvent Event => @event;

    public override CancellationToken CancellationToken => cancellationToken;

    public override int Attempt => attempt;

    /// <summary>Gets the changes to the agent's schedules that the turn staged: each schedule's setting, or its removal.</summary>
    public IReadOnlyDictionary<string, ScheduleEntry?>? Schedules => _schedules;

    public override void Publish<TEvent>(TEvent payload, string? subject = null) =>
        Publish(CausedByThisEvent(agent.Runtime.CreateEvent(payload, agent.Source, subject ?? @event.Subject)), created: true);

    public override void Publish(AgentEvent outgoing)
    {
        ArgumentNullException.ThrowIfNull(outgoing);
        Publish(outgoing, created: false);
    }

    public override void Send<TEvent>(AgentId target, TEvent payload) =>
        Send(target, CausedByThisEvent(agent.Runtime.CreateEvent(payload, agent.Source, @event.Subject)), created: true);

    public override void Send(AgentId target, AgentEvent outgoing)
    {
        ArgumentNullException.ThrowIfNull(outgoing);
        Send(target, outgoing, created: false);
    }

    public void Schedule<TEvent>(TEvent payload, DateTimeOffset at)
        where TEvent : notnull => Send(agent.Id, CausedByThisEvent(agent.Runtime.CreateEvent(payload, agent.Source, @event.Subject)) with { DeliverAt = at }, created: true);

    public void Schedule(AgentEvent outgoing, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(outgoing);
        Send(agent.Id, outgoing with { DeliverAt = at }, created: false);
    }

    public override ValueTask<TResponse> AskAsync<TRequest, TResponse>(AgentId target, TRequest request, CancellationToken cancellationToken = default) =>
        agent.AskAsync<TRequest, TResponse>(target, request, @event, CancellationToken, cancellationToken);

    /// <summary>Stages a change to one of the agent's schedules: its setting, or, with <see langword="null"/>, its removal.</summary>
    public void StageSchedule(string name, ScheduleEntry? entry) => (_schedules ??= new(StringComparer.Ordinal))[name] = entry;

    /// <summary>
    /// Stages the turn's events, after the handler returned: those for the agent itself in its own inbox, and the others with
    /// the agent's sent events, for the outbox; and the changes to its schedules. The inbox's next journal write commits them,
    /// and releases the turn's events of ephemeral topics, which aren't journaled: last, so that a turn that fails to commit
    /// releases none.
    /// </summary>
    public void Commit(IOutbox outbox, SentEvents sent, ScheduleTable schedules, IEphemeralOutbox? ephemeral)
    {
        List<OutgoingDelivery> outgoing = [];
        foreach (var staged in _staged)
        {
            if (!staged.ToSelf)
            {
                outgoing.Add(new OutgoingDelivery(
                    staged.Message.Envelope.MessageId,
                    staged.EventKey,
                    staged.Receiver,
                    staged.Message.Envelope.Payload,
                    staged.Event.DeliverAt,
                    Ordered: !staged.Tap && staged.Event.DeliverAt is null && agent.Runtime.IsOrdered(staged.Event.Type)));
                continue;
            }

            try
            {
                outbox.Send(staged.Message);
            }
            catch (InvalidOperationException exception)
            {
                throw new InvalidOperationException(
                    $"Agent '{agent.Id}' couldn't send itself event '{staged.Event.Id}' from '{staged.Event.Source}', as when a different event with that identity, which it sent itself before, isn't handled yet: give each event an id of its own. {exception.Message}",
                    exception);
            }
        }

        // The checks where the handler staged them leave a conflict only with a redrive that ran while the handler waited.
        try
        {
            sent.Send(outbox, outgoing);
        }
        catch (InvalidOperationException exception)
        {
            throw new InvalidOperationException($"Agent '{agent.Id}' couldn't send the events it staged: give each event an id of its own. {exception.Message}", exception);
        }

        if (_schedules is { Count: > 0 } changes)
        {
            schedules.Apply(changes);
        }

        if (_ephemeral is { Count: > 0 } released)
        {
            (ephemeral ?? throw new InvalidOperationException($"Agent '{agent.Id}' has no ephemeral outbox for the events of ephemeral topics it published.")).Stage(released);
        }

        if (_published is { } published)
        {
            foreach (var entry in published)
            {
                agent.Runtime.Instruments.Published(agent.Id.Type, entry.Type, entry.Operation);
            }
        }
    }

    private AgentEvent CausedByThisEvent(AgentEvent outgoing) => EventEnvelopes.CausedBy(outgoing, @event);

    // An event that the runtime created from a payload carries the span that publishes it, as its creation context.
    private void Publish(AgentEvent outgoing, bool created)
    {
        using var span = agent.StartProducer(OagentsActivities.Publish, outgoing, receiver: null, created);
        try
        {
            if (created)
            {
                outgoing = OagentsActivities.Stamp(outgoing, span);
            }

            Check(outgoing);
            if (agent.Intercept(AgentOperations.Publish, outgoing, receiver: null, @event) is not { } intercepted)
            {
                OagentsActivities.Ended(span, "dropped");
                return;
            }

            outgoing = intercepted;
            if (agent.Runtime.IsEphemeral(outgoing.Type))
            {
                StageEphemeral(outgoing);
            }
            else if (agent.Runtime.IsStream(outgoing.Type))
            {
                // The stream transport's publisher hands the event to the stream, which delivers it to the topic's subscribers.
                Stage([agent.Runtime.Stream is null
                    ? throw new StagingException($"Event type '{outgoing.Type}' is a stream topic, but this silo has no stream transport to publish it: add one, such as with AddNatsStreams.")
                    : Message(StreamAgents.PublisherOf(outgoing), outgoing), .. Tapped(outgoing)]);
            }
            else
            {
                Stage([.. agent.Runtime.Routing.Current.Resolve(outgoing.Type, outgoing.Subject, outgoing.TenantId).Select(receiver => Message(receiver, outgoing)), .. Tapped(outgoing)]);
            }
        }
        catch (Exception exception)
        {
            OagentsActivities.Failed(span, exception);
            throw;
        }

        Published(outgoing, OagentsActivities.Publish, receiver: null);
    }

    private void Send(AgentId target, AgentEvent outgoing, bool created)
    {
        using var span = agent.StartProducer(OagentsActivities.Send, outgoing, target, created);
        try
        {
            if (created)
            {
                outgoing = OagentsActivities.Stamp(outgoing, span);
            }

            Check(outgoing);

            // What the agent sends itself is its own: interceptors and policies see it neither here nor where it's received.
            if (target != agent.Id)
            {
                if (agent.Intercept(AgentOperations.Send, outgoing, target, @event) is not { } intercepted)
                {
                    OagentsActivities.Ended(span, "dropped");
                    return;
                }

                outgoing = intercepted;
            }

            Stage([Message(target, outgoing), .. Tapped(outgoing)]);
        }
        catch (Exception exception)
        {
            OagentsActivities.Failed(span, exception);
            throw;
        }

        Published(outgoing, OagentsActivities.Send, target);
    }

    // Counted as the turn commits: once for each operation and receiver, however often the turn stages the event, as it's
    // delivered once. The runtime's own agents' events were counted where they were published.
    private void Published(AgentEvent outgoing, string operation, AgentId? receiver)
    {
        if (!StreamAgents.IsOwn(agent.Id.Type))
        {
            (_published ??= []).Add((outgoing.Source, outgoing.Id, outgoing.Type, operation, receiver));
        }
    }

    // A request handler that kept this turn, which interleaved with it, stages nothing; and a request type's events are asked.
    private void Check(AgentEvent outgoing)
    {
        agent.CheckNotAnswering();
        if (agent.Runtime.RequestError(outgoing) is { } error)
        {
            throw new StagingException(error);
        }
    }

    // An event of an ephemeral topic isn't journaled, so it's written now, as its transport carries it: then it goes as it was,
    // whatever becomes of the memory that its data was given in. It has no identity checks, since no journal keeps it.
    private void StageEphemeral(AgentEvent outgoing)
    {
        if (agent.Runtime.Ephemeral is not { } transport)
        {
            throw new StagingException($"Event type '{outgoing.Type}' is an ephemeral topic, but this silo has no ephemeral transport to publish it: add one, such as with AddNatsEphemeralTopics.");
        }

        if (outgoing.DeliverAt is not null)
        {
            throw new StagingException($"Event '{outgoing.Id}' from '{outgoing.Source}' is of an ephemeral topic, '{outgoing.Type}', whose events go when their turn commits: it can't have a delivery time.");
        }

        (_ephemeral ??= []).Add(transport.Write(outgoing));
    }

    // The journal tap gets each event that the turn commits, once, whatever else gets it, but the copies that a stream's
    // dispatcher sends a topic's subscribers, whose publisher's turn handed the event to the tap.
    private Staged[] Tapped(AgentEvent outgoing) =>
        agent.Runtime.Taps && agent.Id.Type != StreamAgents.DispatcherType
            ? [Message(StreamAgents.TapOf(outgoing), outgoing) with { Tap = true }]
            : [];

    private Staged Message(AgentId receiver, AgentEvent outgoing)
    {
        var grain = agent.Runtime.Resolver.GetGrainId(receiver);
        var message = EventEnvelopes.ToOutboxMessage(outgoing, receiver, grain);

        // The delivery's identity names the receiver, so this is the agent sending itself the event it's handling.
        if (message.Envelope.MessageId == delivery.Message.Envelope.MessageId)
        {
            throw new StagingException(
                $"Agent '{agent.Id}' is handling event '{outgoing.Id}' from '{outgoing.Source}', and an agent gets an event once: give a copy that it sends itself, such as to handle later, an id of its own.");
        }

        var toSelf = grain == agent.GrainId;
        return new Staged(receiver, outgoing, toSelf ? EventEnvelopes.ToSelf(message) : message, EventEnvelopes.EventKeyOf(outgoing), toSelf);
    }

    // All of a call's events are checked before any is staged, so a call that throws stages none. An event's source and id
    // identify it, for every receiver: one identity, one event, until every delivery of it is done.
    private void Stage(Staged[] messages)
    {
        var added = new List<Staged>(messages.Length);
        foreach (var staged in messages)
        {
            var earlier = _byEvent.GetValueOrDefault(staged.EventKey) ?? added.Find(other => other.EventKey == staged.EventKey);
            if (earlier is not null && !earlier.SameEvent(staged))
            {
                throw new StagingException(
                    $"Agent '{agent.Id}' already staged a different event '{staged.Event.Id}' from '{staged.Event.Source}': an event's source and id identify it, so give each event an id of its own.");
            }

            if (earlier is null && agent.Sent.TryGetPending(staged.EventKey, out var pending) && !pending.AsSpan().SequenceEqual(staged.Message.Envelope.Payload))
            {
                throw new StagingException(
                    $"Agent '{agent.Id}' sent a different event '{staged.Event.Id}' from '{staged.Event.Source}' before, which isn't delivered yet: an event's source and id identify it, so give each event an id of its own.");
            }

            var id = staged.Message.Envelope.MessageId;
            if (!_byIdentity.ContainsKey(id) && !added.Exists(other => other.Message.Envelope.MessageId == id))
            {
                added.Add(staged);
            }
        }

        foreach (var staged in added)
        {
            _staged.Add(staged);
            _byIdentity.Add(staged.Message.Envelope.MessageId, staged);
            _byEvent.TryAdd(staged.EventKey, staged);
        }
    }

    private sealed record Staged(AgentId Receiver, AgentEvent Event, OutboxMessage Message, string EventKey, bool ToSelf)
    {
        /// <summary>Whether this is the journal tap's copy, which isn't one of an ordered topic's numbered deliveries.</summary>
        public bool Tap { get; init; }

        // The same event, whatever its receiver: the payload holds every attribute, the delivery time included.
        public bool SameEvent(Staged other) => Message.Envelope.Payload.AsSpan().SequenceEqual(other.Message.Envelope.Payload);
    }
}

/// <summary>Takes the inbox's agent events and hands them to the agent.</summary>
internal sealed class AgentInboxHandler(AgentContext agent, IGrainContext grain) : IInboxHandler
{
    public bool CanHandle(InboxMessage message) => string.Equals(message.Envelope.Subject, EventEnvelopes.Subject, StringComparison.Ordinal);

    public ValueTask HandleAsync(IInboxHandlerContext context, CancellationToken cancellationToken)
    {
        var instance = grain.GrainInstance ?? throw new InvalidOperationException($"Agent '{agent.Id}' has no instance to handle message '{context.Message.Envelope.MessageId}'.");
        return agent.HandleAsync(context, instance, cancellationToken);
    }
}
