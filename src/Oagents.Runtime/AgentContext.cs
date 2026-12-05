using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Oagents.Runtime;
using Orleans.Durable.Journaling;
using Orleans.Durable.Messaging;
using Orleans.Durable.Messaging.Configuration;

namespace Oagents;

/// <summary>An agent's handle on the runtime: its identity, state, clock and logger, and the events it stages.</summary>
/// <remarks>
/// <para>
/// The runtime creates one context for each activation of an agent and passes it to the agent class's constructor.
/// </para>
/// <para>
/// <see cref="Publish{TEvent}(TEvent, string?)"/>, <see cref="Send{TEvent}(AgentId, TEvent)"/> and
/// <see cref="Schedule{TEvent}(TEvent, DateTimeOffset)"/> stage events in the event the agent is handling, as its
/// <see cref="EventContext"/> does: they take effect when the handler returns, with its state changes, and not at all if it
/// throws. Outside a handler they throw. A payload gets an envelope from the runtime, caused by the handled event; an event
/// passed in its envelope is staged as it is, so the same event staged again is delivered once, and a different event with
/// the identity of one the agent sent another agent, which isn't delivered yet, is refused where it's staged.
/// </para>
/// <para>
/// An event for another agent is journaled once, however many agents it's for: the outbox journals a reference to each
/// delivery. An event of an ordered topic (<see cref="Hosting.OagentsOptions.AddOrderedTopic(string)"/>) is numbered in the
/// agent's sequence for its receiver, which handles the agent's numbered events in that order.
/// </para>
/// <para>
/// A handler that throws doesn't stop the agent: the runtime retries its event later, as the agent's
/// <see cref="RetryPolicy"/> says, and handles the agent's other events meanwhile. Once the attempts run out, or at once
/// for a <see cref="PermanentFailureException"/>, it dead-letters the event, where <see cref="IDeadLetters"/> finds it.
/// </para>
/// </remarks>
public sealed class AgentContext
{
    private readonly AgentRuntime _runtime;
    private readonly IOutbox _outbox;
    private readonly GrainId _grainId;
    private readonly ContainedFailures _failures;
    private readonly SentEvents _sent;
    private readonly OrderedStreams _ordering;
    private readonly IEphemeralOutbox? _ephemeral;
    private AgentTurn? _turn;

    internal AgentContext(IServiceProvider services)
    {
        var grain = services.GetRequiredService<IGrainContext>();
        _runtime = services.GetRequiredService<AgentRuntime>();
        if (!_runtime.Resolver.TryGetAgentId(grain.GrainId, out var id))
        {
            throw new InvalidOperationException(
                $"Grain '{grain.GrainId}' isn't an agent: an agent class derives from Agent and names its agent type with [Agent(\"type\")].");
        }

        Id = id;
        _grainId = grain.GrainId;
        _failures = services.GetRequiredService<ContainedFailures>();
        Source = id.ToSource(_runtime.ClusterName);
        State = new AgentState(services.GetRequiredService<IDurableStateManager>(), services.GetRequiredService<JournalValues>());
        Logger = services.GetRequiredService<ILoggerFactory>().CreateLogger($"Oagents.Agents.{id.Type}");
        _outbox = services.GetRequiredService<IOutbox>();
        var state = services.GetRequiredService<IDurableStateManager>();
        _sent = new SentEvents(id, _runtime.Resolver, state);
        _ordering = new OrderedStreams(
            id, grain.GrainId, _runtime, _outbox, state, services.GetRequiredService<IOptions<DurableMessagingOptions>>().Value, Logger);

        // Only with an ephemeral transport: the state journals nothing, but the journal's directory lists it.
        _ephemeral = _runtime.Ephemeral is null ? null : state.GetOrAddState<IEphemeralOutbox>(EphemeralOutbox.StateName);

        // Registered while the agent is constructed, so that the events and deliveries recovered from the journal find them.
        _outbox.Register(_sent);
        services.GetRequiredService<IInbox>()
            .Register((IInboxMessageSink)_ordering)
            .Register(new AgentInboxHandler(this, grain))
            .Register((IInboxHandler)_ordering);
        grain.ObservableLifecycle.Subscribe(
            nameof(OrderedStreams),
            GrainLifecycleStage.Activate,
            _ =>
            {
                _ordering.Activated();
                return Task.CompletedTask;
            },
            static _ => Task.CompletedTask);
        grain.ObservableLifecycle.Subscribe(
            nameof(OrderedStreams),
            GrainLifecycleStage.SetupState,
            static _ => Task.CompletedTask,
            _ =>
            {
                _ordering.Deactivated();
                return Task.CompletedTask;
            });

        // As durable messaging installs its own, so that IDeadLetters reaches the agent's dead letters through it.
        grain.SetComponent<IDeadLettersExtension>(new DeadLettersExtension(
            this, grain.GrainId, services.GetRequiredService<IMessagingDiagnostics>(), _outbox, _sent, _ordering, state));
    }

    /// <summary>Gets the agent's id.</summary>
    public AgentId Id { get; }

    /// <summary>Gets the source of the events the agent publishes: <c>oagents://{cluster}/{type}/{key}</c>.</summary>
    public string Source { get; }

    /// <summary>Gets the agent's journaled state.</summary>
    public AgentState State { get; }

    /// <summary>Gets the agent's logger.</summary>
    public ILogger Logger { get; }

    /// <summary>
    /// Gets the clock that stamps the agent's events: durable time, the clock of Orleans' Durable Jobs, which retries,
    /// scheduled events and inboxes wait on.
    /// </summary>
    public TimeProvider Time => _runtime.Time;

    /// <summary>Stages an event to publish on its topic: the payload type's event type, and a subject.</summary>
    /// <typeparam name="TEvent">The payload type: a type registered with an event type name, never <see cref="AgentEvent"/>.</typeparam>
    /// <param name="event">The payload.</param>
    /// <param name="subject">The topic source, or <see langword="null"/> for the handled event's subject.</param>
    /// <exception cref="InvalidOperationException">The agent isn't handling an event.</exception>
    public void Publish<TEvent>(TEvent @event, string? subject = null)
        where TEvent : notnull => CurrentTurn.Publish(@event, subject);

    /// <summary>Stages an event to publish on the topic of its type and subject.</summary>
    /// <param name="event">The event, in its envelope.</param>
    /// <exception cref="InvalidOperationException">The agent isn't handling an event.</exception>
    public void Publish(AgentEvent @event) => CurrentTurn.Publish(@event);

    /// <summary>Stages an event to send to one agent.</summary>
    /// <typeparam name="TEvent">The payload type: a type registered with an event type name, never <see cref="AgentEvent"/>.</typeparam>
    /// <param name="target">The agent.</param>
    /// <param name="event">The payload.</param>
    /// <exception cref="InvalidOperationException">The agent isn't handling an event.</exception>
    public void Send<TEvent>(AgentId target, TEvent @event)
        where TEvent : notnull => CurrentTurn.Send(target, @event);

    /// <summary>Stages an event to send to one agent.</summary>
    /// <param name="target">The agent.</param>
    /// <param name="event">The event, in its envelope.</param>
    /// <exception cref="InvalidOperationException">The agent isn't handling an event.</exception>
    public void Send(AgentId target, AgentEvent @event) => CurrentTurn.Send(target, @event);

    /// <summary>Stages an event that the agent sends itself, to handle at a later time.</summary>
    /// <typeparam name="TEvent">The payload type: a type registered with an event type name, never <see cref="AgentEvent"/>.</typeparam>
    /// <param name="event">The payload.</param>
    /// <param name="at">When to handle the event: its <see cref="AgentEvent.DeliverAt"/>.</param>
    /// <exception cref="InvalidOperationException">The agent isn't handling an event.</exception>
    /// <remarks>The event is durable once the handler commits, so it's handled even if the agent's silo restarts meanwhile.</remarks>
    public void Schedule<TEvent>(TEvent @event, DateTimeOffset at)
        where TEvent : notnull => CurrentTurn.Schedule(@event, at);

    /// <summary>Stages an event that the agent sends itself, to handle at a later time.</summary>
    /// <param name="event">The event, in its envelope.</param>
    /// <param name="at">When to handle the event: its <see cref="AgentEvent.DeliverAt"/>.</param>
    /// <exception cref="InvalidOperationException">The agent isn't handling an event.</exception>
    public void Schedule(AgentEvent @event, DateTimeOffset at) => CurrentTurn.Schedule(@event, at);

    private AgentTurn CurrentTurn => _turn ?? throw new InvalidOperationException(
        $"Agent '{Id}' isn't handling an event: an agent stages events only in a handler, which commits them with its state.");

    internal AgentRuntime Runtime => _runtime;

    internal GrainId GrainId => _grainId;

    /// <summary>Gets the events the agent sent other agents that aren't delivered yet.</summary>
    internal SentEvents Sent => _sent;

    /// <summary>
    /// Handles one event from the inbox, and stages its outcome: the turn's events and the delivery's completion, or, if the
    /// handler throws, the delivery's completion and a copy of it that retries the event later, or a dead letter. An event of
    /// an ordered topic that came early is held instead, and one that came late is dead-lettered.
    /// </summary>
    internal async ValueTask HandleAsync(IInboxHandlerContext inbox, object agent, CancellationToken cancellationToken)
    {
        switch (_ordering.Admit(inbox.Message, out var sender, out var sequence))
        {
            case Admission.Held:
                inbox.Complete();
                return;
            case Admission.Late:
                Late(inbox, sender!, sequence);
                return;
            case Admission.Next:
                try
                {
                    await HandleAsync(inbox, new Order(sender!, sequence), agent, cancellationToken);
                }
                finally
                {
                    _ordering.Handled();
                }

                return;
            default:
                await HandleAsync(inbox, order: null, agent, cancellationToken);
                return;
        }
    }

    private async ValueTask HandleAsync(IInboxHandlerContext inbox, Order? order, object agent, CancellationToken cancellationToken)
    {
        var delivery = inbox.Message;
        if (!EventEnvelopes.TryDecode(delivery.Envelope, out var @event, out var error))
        {
            Fail(inbox, order, error);
            _runtime.Instruments.DeadLettered(Id.Type, eventType: null, "unreadable");
            return;
        }

        var attempt = EventEnvelopes.AttemptOf(delivery.Envelope);

        // The handler threw after it changed state, or the turn failed to commit, and restarting the agent discarded that:
        // the failure is contained now, without handling the event again.
        if (_failures.TryGet(_grainId, delivery, out var failure))
        {
            Contain(inbox, order, @event, attempt, failure, exception: null);
            return;
        }

        var due = delivery.Envelope.DeliverAt is { } deliverAt && deliverAt > delivery.SentAt ? deliverAt : delivery.SentAt;
        _runtime.Instruments.Age(Id.Type, @event.Type, _runtime.Time.GetUtcNow() - due);

        var turn = new AgentTurn(this, inbox, @event, attempt, cancellationToken);
        Func<ValueTask> handle;
        if (_runtime.EventTypes.TryGet(@event.Type, out var eventType) && eventType.CanHandle(agent))
        {
            object payload;
            try
            {
                payload = eventType.Decode(@event);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // A payload that doesn't read, whether its JSON or its type's own checks reject it, never will: nothing is
                // staged yet, so the dead letter commits alone.
                Fail(inbox, order, $"Event '{@event.Id}' from '{@event.Source}' has a payload that isn't a {eventType.PayloadType.Name}: {exception.Message}");
                _runtime.Instruments.DeadLettered(Id.Type, @event.Type, "unreadable");
                return;
            }

            handle = () => eventType.HandleAsync(agent, payload, turn);
        }
        else if (agent is IHandle<AgentEvent> envelopes)
        {
            handle = () => envelopes.HandleAsync(@event, turn);
        }
        else
        {
            Fail(inbox, order, $"Agent '{Id}' has no handler for event '{@event.Id}' of type '{@event.Type}'.");
            _runtime.Instruments.DeadLettered(Id.Type, @event.Type, "no_handler");
            return;
        }

        var changes = State.Changes.Count;
        var started = _runtime.Time.GetTimestamp();
        _turn = turn;
        try
        {
            await handle();
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            // While the silo stops, whatever the handler throws, it's stopped rather than failed: the inbox runs the delivery
            // again after the agent's recovery, at the same attempt.
            _runtime.Instruments.HandlerDuration(Id.Type, @event.Type, _runtime.Time.GetElapsedTime(started));
            if (State.Changes.Count == changes)
            {
                // Nothing is staged: the turn holds the handler's events, and it changed no state. So the attempt ends here.
                Contain(inbox, order, @event, attempt, HandlerFailure.Of(exception), exception);
                return;
            }

            // The change is in the journal's next write, which only restarting the agent discards.
            _failures.Add(_grainId, delivery, HandlerFailure.Of(exception));
            DispatchLog.RollingBack(Logger, exception, Id, @event.Id, @event.Source, @event.Type);
            throw;
        }
        finally
        {
            _turn = null;
        }

        _runtime.Instruments.HandlerDuration(Id.Type, @event.Type, _runtime.Time.GetElapsedTime(started));

        // From here to the end, nothing awaits: the outbox stages the turn's events, and the inbox commits them with the
        // handler's state changes and the delivery's completion.
        try
        {
            turn.Commit(_outbox, _sent, _ephemeral);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Some of the turn's events can be in the outbox already, so only restarting the agent discards the turn.
            _failures.Add(_grainId, delivery, HandlerFailure.Of(exception));
            DispatchLog.CommitFailed(Logger, exception, Id, @event.Id, @event.Source, @event.Type);
            throw;
        }

        if (order is { } done)
        {
            _ordering.Done(done.Sender, done.Sequence);
        }

        inbox.Complete();
        _runtime.Instruments.Completed(Id.Type, @event.Type);
    }

    // An event of an ordered topic whose number the agent moved past, giving up on it, before it arrived.
    private void Late(IInboxHandlerContext inbox, string sender, long sequence)
    {
        var known = EventEnvelopes.TryDecode(inbox.Message.Envelope, out var @event, out _);
        inbox.Fail(
            $"Agent '{Id}' gave up waiting for {(known ? $"event '{@event!.Id}' from '{@event.Source}'" : $"message '{inbox.Message.Envelope.MessageId}'")}, number {sequence} of the ordered events that '{sender}' sends it, and moved past it before it arrived: redrive it to handle it out of order.");
        _runtime.Instruments.DeadLettered(Id.Type, known ? @event!.Type : null, "late");
    }

    // A dead letter ends the agent's part in its event, so the sender's sequence moves on, in the same journal write: before
    // the outcome, since a send that throws after it would commit what came before it, with the outcome.
    private void Fail(IInboxHandlerContext inbox, Order? order, string reason)
    {
        if (order is { } done)
        {
            _ordering.Done(done.Sender, done.Sequence);
        }

        inbox.Fail(reason);
    }

    /// <summary>
    /// Ends a failed attempt, in one journal write: with the delivery's completion and a copy of it that the agent sends
    /// itself to handle the event again later, or, when no attempt is left, with a dead letter.
    /// </summary>
    private void Contain(IInboxHandlerContext inbox, Order? order, AgentEvent @event, int attempt, HandlerFailure failure, Exception? exception)
    {
        var policy = _runtime.RetryPolicyFor(Id.Type, @event.Type);
        if (failure.Permanent || attempt >= policy.MaxAttempts)
        {
            var reason = failure.Permanent
                ? $"Agent '{Id}' can never handle event '{@event.Id}' from '{@event.Source}': {failure.Reason}"
                : $"Agent '{Id}' failed to handle event '{@event.Id}' from '{@event.Source}' at {attempt} attempt(s), all that its retry policy allows: {failure.Reason}";
            Fail(inbox, order, reason);
            _runtime.Instruments.DeadLettered(Id.Type, @event.Type, failure.Permanent ? "permanent" : "attempts_exhausted");
            DispatchLog.DeadLettered(Logger, exception, Id, @event.Id, @event.Source, @event.Type, attempt, reason);
            return;
        }

        var delay = policy.DelayBefore(attempt + 1);
        var at = _runtime.Time.GetUtcNow() + delay + delay * (Random.Shared.NextDouble() / 4);
        _outbox.Send(EventEnvelopes.RetryOf(inbox.Message, _grainId, attempt + 1, at));

        // The copy carries the event's number, so the sender's later events wait for it.
        if (order is { } retrying)
        {
            _ordering.Retrying(retrying.Sender, retrying.Sequence);
        }

        inbox.Complete();

        _runtime.Instruments.Retried(Id.Type, @event.Type);
        DispatchLog.Retrying(Logger, exception, Id, @event.Id, @event.Source, @event.Type, attempt, policy.MaxAttempts, at);
    }

    // A delivery's place in an ordered topic: its sender, and its number in the sender's sequence.
    private readonly record struct Order(string Sender, long Sequence);
}
