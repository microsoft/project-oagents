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
/// What the turn alone can check, it checks where the handler stages the event, which can catch the exception: an agent
/// sending itself the event it's handling, and two different events with one identity. Retrying can't change either, so a
/// handler that lets the exception escape dead-letters its event. A different event with the identity of one the agent sent
/// before, which isn't delivered yet, throws when the turn commits: the runtime then restarts the agent to discard the
/// turn, and dead-letters the event.
/// </para>
/// </remarks>
internal sealed class AgentTurn(AgentContext agent, IInboxHandlerContext delivery, AgentEvent @event, int attempt, CancellationToken cancellationToken)
    : EventContext
{
    private readonly List<Staged> _staged = [];
    private readonly Dictionary<MessageId, Staged> _byIdentity = [];

    public override AgentId Agent => agent.Id;

    public override AgentEvent Event => @event;

    public override CancellationToken CancellationToken => cancellationToken;

    public override int Attempt => attempt;

    public override void Publish<TEvent>(TEvent payload, string? subject = null) =>
        Publish(CausedByThisEvent(agent.Runtime.CreateEvent(payload, agent.Source, subject ?? @event.Subject)));

    public override void Publish(AgentEvent outgoing)
    {
        ArgumentNullException.ThrowIfNull(outgoing);
        Stage([.. agent.Runtime.Routing.Current.Resolve(outgoing.Type, outgoing.Subject, outgoing.TenantId).Select(receiver => Message(receiver, outgoing))]);
    }

    public override void Send<TEvent>(AgentId target, TEvent payload) =>
        Send(target, CausedByThisEvent(agent.Runtime.CreateEvent(payload, agent.Source, @event.Subject)));

    public override void Send(AgentId target, AgentEvent outgoing)
    {
        ArgumentNullException.ThrowIfNull(outgoing);
        Stage([Message(target, outgoing)]);
    }

    public void Schedule<TEvent>(TEvent payload, DateTimeOffset at)
        where TEvent : notnull => Schedule(CausedByThisEvent(agent.Runtime.CreateEvent(payload, agent.Source, @event.Subject)), at);

    public void Schedule(AgentEvent outgoing, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(outgoing);
        Send(agent.Id, outgoing with { DeliverAt = at });
    }

    /// <summary>Stages the turn's events in the outbox, after the handler returned: the inbox's next journal write commits them.</summary>
    public void Commit(IOutbox outbox)
    {
        foreach (var staged in _staged)
        {
            try
            {
                outbox.Send(staged.Message);
            }
            catch (InvalidOperationException exception)
            {
                throw new InvalidOperationException(
                    $"Agent '{agent.Id}' couldn't send event '{staged.Event.Id}' from '{staged.Event.Source}' to '{staged.Receiver}', as when a different event with that identity, which the agent sent before, isn't delivered yet: give each event an id of its own. {exception.Message}",
                    exception);
            }
        }
    }

    // An event the runtime creates from a payload records what caused it, and carries over the context.
    private AgentEvent CausedByThisEvent(AgentEvent outgoing) => outgoing with
    {
        CausationId = @event.Id,
        CorrelationId = @event.CorrelationId ?? @event.Id,
        TenantId = @event.TenantId,
        SessionId = @event.SessionId,
        Actor = @event.Actor,
        TraceParent = @event.TraceParent,
        TraceState = @event.TraceState,
    };

    private Staged Message(AgentId receiver, AgentEvent outgoing)
    {
        var message = EventEnvelopes.ToOutboxMessage(outgoing, receiver, agent.Runtime.Resolver.GetGrainId(receiver));

        // The delivery's identity names the receiver, so this is the agent sending itself the event it's handling.
        if (message.Envelope.MessageId == delivery.Message.Envelope.MessageId)
        {
            throw new StagingException(
                $"Agent '{agent.Id}' is handling event '{outgoing.Id}' from '{outgoing.Source}', and an agent gets an event once: give a copy that it sends itself, such as to handle later, an id of its own.");
        }

        return new Staged(receiver, outgoing, message);
    }

    // All of a call's events are checked before any is staged, so a call that throws stages none.
    private void Stage(Staged[] messages)
    {
        var added = new List<Staged>(messages.Length);
        foreach (var staged in messages)
        {
            var id = staged.Message.Envelope.MessageId;
            var earlier = _byIdentity.GetValueOrDefault(id) ?? added.Find(other => other.Message.Envelope.MessageId == id);
            if (earlier is null)
            {
                added.Add(staged);
            }
            else if (!earlier.SameAs(staged))
            {
                throw new StagingException(
                    $"Agent '{agent.Id}' already staged a different event '{staged.Event.Id}' from '{staged.Event.Source}' for '{staged.Receiver}': an event's source and id identify it, so give each event an id of its own.");
            }
        }

        foreach (var staged in added)
        {
            _staged.Add(staged);
            _byIdentity.Add(staged.Message.Envelope.MessageId, staged);
        }
    }

    private sealed record Staged(AgentId Receiver, AgentEvent Event, OutboxMessage Message)
    {
        // The same event for the same receiver, staged again, which the outbox would coalesce too.
        public bool SameAs(Staged other) =>
            Message.ReceiverId == other.Message.ReceiverId
            && Message.Envelope.DeliverAt == other.Message.Envelope.DeliverAt
            && Message.Envelope.Payload.AsSpan().SequenceEqual(other.Message.Envelope.Payload);
    }
}

/// <summary>Takes the inbox's agent events and hands them to the agent.</summary>
internal sealed class AgentInboxHandler(AgentContext agent, IGrainContext grain) : IInboxHandler
{
    public bool CanHandle(InboxMessage message) => string.Equals(message.Envelope.Subject, EventEnvelopes.Subject, StringComparison.Ordinal);

    public ValueTask HandleAsync(IInboxHandlerContext context, CancellationToken cancellationToken)
    {
        if (!EventEnvelopes.TryDecode(context.Message.Envelope, out var @event, out var error))
        {
            context.Fail(error);
            agent.Runtime.Instruments.DeadLettered(agent.Id.Type, eventType: null, "unreadable");
            return ValueTask.CompletedTask;
        }

        var instance = grain.GrainInstance ?? throw new InvalidOperationException($"Agent '{agent.Id}' has no instance to handle event '{@event.Id}'.");
        return agent.HandleAsync(context, @event, instance, cancellationToken);
    }
}
