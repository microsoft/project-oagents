using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Oagents.Runtime;
using Orleans.Configuration;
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
/// <para>
/// The agent answers requests (<see cref="IHandleRequest{TRequest, TResponse}"/>) between its events' turns: a request waits
/// for the handler that runs to return, unless the agent type interleaves its type (<see cref="InterleaveAttribute"/>), and
/// gives up a little before Orleans' response timeout, <c>SiloMessagingOptions.ResponseTimeout</c>, or when the silo stops.
/// A request handler only reads: changing the agent's state or staging events throws. One that doesn't stop when its
/// request gives up keeps the agent's turn until it returns, and the runtime restarts the agent if it doesn't return
/// within another deadline.
/// </para>
/// </remarks>
public sealed class AgentContext
{
    /// <summary>The most requests that wait for the agent's turn at once: those beyond it aren't answered.</summary>
    internal const int MaxWaitingRequests = 1000;

    /// <summary>The most interleaved requests that run at once: those beyond it aren't answered.</summary>
    internal const int MaxInterleavedRequests = 100;

    /// <summary>The name of the state that holds the version of the agent's state: <c>oagents.state.version</c>.</summary>
    internal const string StateVersionName = "oagents.state.version";

    // After the journal's recovery, at SetupState, and before durable messaging starts, at Activate, which can write it.
    private const int MigrationStage = GrainLifecycleStage.SetupState + 1;

    // Once durable messaging has started, at Activate, which dead-letters what activations interrupted for too long, and before
    // its loop runs, at Last.
    private const int ScheduleStage = GrainLifecycleStage.Activate + 1;

    private readonly AgentRuntime _runtime;
    private readonly IOutbox _outbox;
    private readonly GrainId _grainId;
    private readonly ContainedFailures _failures;
    private readonly SentEvents _sent;
    private readonly OrderedStreams _ordering;
    private readonly ScheduleTable _schedules;
    private readonly IEphemeralOutbox? _ephemeral;
    private readonly IDurableValue<int> _stateVersion;
    private readonly IGrainContext _grain;
    private readonly IGrainFactory _grains;

    // An event's turn, or a request's, holds the gate: so the agent's requests see each turn's state whole, as it ends.
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly TimeSpan _deadline;
    private readonly CancellationToken _stopping;

    // Cancelled when the agent restarts to be rid of a request handler that doesn't return: its requests stop waiting.
    private readonly CancellationTokenSource _restarting = new();
    private int _waiting;

    // The interleaved requests whose handlers run, which a continuation on the thread pool counts down.
    private int _interleaving;

    // Why the agent doesn't answer requests: a turn failed, and the inbox restarts the agent to discard the turn's changes.
    private string? _fence;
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
        _grain = grain;
        _grains = services.GetRequiredService<IGrainFactory>();
        _deadline = DeadlineOf(services.GetRequiredService<IOptions<SiloMessagingOptions>>().Value.ResponseTimeout);
        _stopping = services.GetService<IHostApplicationLifetime>()?.ApplicationStopping ?? CancellationToken.None;
        _failures = services.GetRequiredService<ContainedFailures>();
        Source = id.ToSource(_runtime.ClusterName);
        State = new AgentState(services.GetRequiredService<IDurableStateManager>(), services.GetRequiredService<JournalValues>(), Declared);
        Logger = services.GetRequiredService<ILoggerFactory>().CreateLogger($"Oagents.Agents.{id.Type}");
        _outbox = services.GetRequiredService<IOutbox>();
        var state = services.GetRequiredService<IDurableStateManager>();
        _sent = new SentEvents(id, _runtime.Resolver, state);
        _ordering = new OrderedStreams(
            id, grain.GrainId, _runtime, _outbox, state, services.GetRequiredService<IOptions<DurableMessagingOptions>>().Value, Logger);
        _schedules = new ScheduleTable(id, grain.GrainId, Source, _runtime, _outbox, _sent, state, Logger);
        Schedules = new AgentSchedules(this);

        // Only with an ephemeral transport: the state journals nothing, but the journal's directory lists it.
        _ephemeral = _runtime.Ephemeral is null ? null : state.GetOrAddState<IEphemeralOutbox>(EphemeralOutbox.StateName);

        // The version of the agent's state, which the agent's class migrates to once the journal is recovered.
        _stateVersion = state.GetOrAddValue<int>(StateVersionName);
        grain.ObservableLifecycle.Subscribe(
            nameof(AgentState),
            MigrationStage,
            _ =>
            {
                MigrateState();
                return Task.CompletedTask;
            },
            static _ => Task.CompletedTask);

        // Registered while the agent is constructed, so that the events and deliveries recovered from the journal find them.
        _outbox.Register(_sent);
        services.GetRequiredService<IInbox>()
            .Register((IInboxMessageSink)_ordering)
            .Register(new AgentInboxHandler(this, grain))
            .Register((IInboxHandler)_ordering)
            .Register(_schedules);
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

        // What the inbox dead-lettered of the schedules' messages as it started, which a wake-up that it held among them would
        // leave the schedules without; then the schedules that the agent's class declares: written at once, so that the next
        // wake-up is durable.
        var diagnostics = services.GetRequiredService<IMessagingDiagnostics>();
        grain.ObservableLifecycle.Subscribe(
            nameof(ScheduleTable),
            ScheduleStage,
            async cancellationToken =>
            {
                var declared = _runtime.Schedules.Of(Id.Type);
                if (declared.Count > 0)
                {
                    CheckHandlesSchedules(declared: true);
                }

                var changed = _schedules.Reconcile(diagnostics.InboxDeadLetters);
                changed |= _schedules.Declare(declared);
                if (changed)
                {
                    await state.WriteStateAsync(cancellationToken);
                }
            },
            static _ => Task.CompletedTask);

        // As durable messaging installs its own, so that IDeadLetters reaches the agent's dead letters through it, and asks
        // reach the agent's request handlers.
        grain.SetComponent<IDeadLettersExtension>(new DeadLettersExtension(
            this, grain.GrainId, diagnostics, _outbox, _sent, _ordering, state));
        grain.SetComponent<IAgentRequestsExtension>(new AgentRequestsExtension(this));
    }

    /// <summary>Gets the agent's id.</summary>
    public AgentId Id { get; }

    /// <summary>Gets the source of the events the agent publishes: <c>oagents://{cluster}/{type}/{key}</c>.</summary>
    public string Source { get; }

    /// <summary>Gets the agent's journaled state.</summary>
    public AgentState State { get; }

    /// <summary>
    /// Gets the agent's schedules: named times, once or at each occurrence of a cron expression, at which the runtime sends the
    /// agent a <see cref="ScheduleTriggered"/> event, and which it can change or cancel until they trigger; and those that its
    /// class declares (<see cref="ScheduleAttribute"/>), which it keeps as declared.
    /// </summary>
    public AgentSchedules Schedules { get; }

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

    /// <summary>Gets the turn of the event that the agent handles.</summary>
    /// <exception cref="InvalidOperationException">The agent isn't handling an event, or is answering a request.</exception>
    internal AgentTurn CurrentTurn
    {
        get
        {
            // A request that interleaves with a handler runs while the handler's turn is current.
            CheckNotAnswering();
            return _turn ?? throw new InvalidOperationException(
                $"Agent '{Id}' isn't handling an event: an agent stages events only in a handler, which commits them with its state.");
        }
    }

    internal AgentRuntime Runtime => _runtime;

    /// <summary>Gets the agent's schedules, as its journal holds them.</summary>
    internal ScheduleTable ScheduleTable => _schedules;

    /// <summary>
    /// Gets the changes to the agent's schedules that the handler of its event staged, which what reads them sees: none for a
    /// request's handler, even one that interleaves with the event's.
    /// </summary>
    internal IReadOnlyDictionary<string, ScheduleEntry?>? StagedSchedules => State.Changes.Answering ? null : _turn?.Schedules;

    internal GrainId GrainId => _grainId;

    /// <summary>Gets the events the agent sent other agents that aren't delivered yet.</summary>
    internal SentEvents Sent => _sent;

    /// <summary>Gets how many requests wait for the agent's turn.</summary>
    internal int Waiting => _waiting;

    /// <summary>Gets how many interleaved requests' handlers run.</summary>
    internal int Interleaving => Volatile.Read(ref _interleaving);

    /// <summary>Gets whether a turn failed, so that the agent answers no request until the inbox restarts it.</summary>
    internal bool Fenced => _fence is not null;

    /// <summary>
    /// Throws unless the agent class handles the event of its schedules' occurrences, <see cref="ScheduleTriggered"/>, or every
    /// event: its occurrences would otherwise be dead-lettered.
    /// </summary>
    /// <param name="declared">Whether the schedules are those that the agent's class declares, which it sets as it activates.</param>
    /// <exception cref="InvalidOperationException">The agent class doesn't handle <see cref="ScheduleTriggered"/>.</exception>
    internal void CheckHandlesSchedules(bool declared = false)
    {
        var agent = _grain.GrainInstance;
        if (agent is IHandle<AgentEvent>
            || (agent is not null && _runtime.EventTypes.TryGet(ScheduleTriggered.TypeName, out var registered) && registered.CanHandle(agent)))
        {
            return;
        }

        var schedules = declared ? "the schedules that its class declares" : "schedules";
        throw new InvalidOperationException(agent is IHandle<ScheduleTriggered>
            ? $"Agent '{Id}' can't have {schedules}: event type '{ScheduleTriggered.TypeName}', which its class handles, isn't registered where it runs. The Oagents source generator registers it in an assembly whose agents handle it; or register it in code, with OagentsEventsJsonContext's contract."
            : $"Agent '{Id}' can't have {schedules}: its class doesn't handle their occurrences' event, '{ScheduleTriggered.TypeName}'. Implement IHandle<ScheduleTriggered>.");
    }

    /// <summary>Throws in a request handler's flow, which only reads.</summary>
    /// <exception cref="InvalidOperationException">The current flow answers a request.</exception>
    internal void CheckNotAnswering()
    {
        if (State.Changes.Answering)
        {
            throw new InvalidOperationException($"Agent '{Id}' is answering a request, which only reads: the agent's event handlers stage events.");
        }
    }

    // A piece of state that the agent declares, as it's constructed: one that the registrations don't have, as the agent declares
    // it, isn't in the agent states' registry, whose schemas a test checks, so the silo warns of it, once, and of a few at most.
    private void Declared(StateKind kind, string name, Type? keyType, Type valueType)
    {
        var declared = new StateDeclaration(Id.Type, name, kind, keyType, valueType);
        switch (_runtime.States.Report(declared, out var registered))
        {
            case UnregisteredState.New:
                DispatchLog.UnregisteredState(Logger, Id.Type, name, declared.Describe(), registered is null ? "isn't registered" : $"is registered as {registered.Describe()}");
                break;
            case UnregisteredState.More:
                DispatchLog.MoreUnregisteredState(Logger, Id.Type, name);
                break;
        }
    }

    // As the agent activates, once its journal is recovered: migrates its state to its class's version, which commits with the
    // agent's next journal write, so that every write of this activation's has the version; or refuses state that a later
    // version wrote, before anything writes the journal, so that the release that wrote it reads it whole again.
    private void MigrateState()
    {
        if (_grain.GrainInstance is not Agent agent)
        {
            return;
        }

        var version = agent.VersionOfState;
        if (version < 0)
        {
            throw new InvalidOperationException($"Agent '{Id}' has state version {version}: an agent class's StateVersion is 0 or more.");
        }

        var recovered = _stateVersion.Value;
        if (recovered > version)
        {
            _runtime.Instruments.StateRefused(Id.Type);
            throw new InvalidOperationException(
                $"Agent '{Id}' has state of version {recovered}, which a later release wrote, and its class reads version {version}: it runs only where its class reads version {recovered} or later, so its events wait for such a silo.");
        }

        if (recovered < version)
        {
            agent.Migrate(recovered);
            _stateVersion.Value = version;
            _runtime.Instruments.StateMigrated(Id.Type, recovered, version);
            DispatchLog.StateMigrated(Logger, Id, recovered, version);
        }
    }

    /// <summary>
    /// Handles one event from the inbox, in a turn of its own, and stages its outcome: the turn's events and the delivery's
    /// completion, or, if the handler throws, the delivery's completion and a copy of it that retries the event later, or a
    /// dead letter. An event of an ordered topic that came early is held instead, and one that came late is dead-lettered.
    /// </summary>
    internal async ValueTask HandleAsync(IInboxHandlerContext inbox, object agent, CancellationToken cancellationToken)
    {
        var delivery = new Delivery(inbox);
        var entered = false;
        try
        {
            await _gate.WaitAsync(cancellationToken);
            entered = true;
            await AdmitAsync(delivery, agent, cancellationToken);
        }
        catch (Exception) when (!delivery.Ended)
        {
            // A delivery that ends without an outcome fails the inbox, which restarts the agent from its journal: until then,
            // its state can hold the turn's changes, so it answers no request, fenced before the requests that wait go on.
            _fence ??= $"Agent '{Id}' is recovering from a failed turn: ask again.";
            throw;
        }
        finally
        {
            if (entered)
            {
                _gate.Release();
            }
        }
    }

    /// <summary>
    /// Answers a request, in a turn of its own, after the handler that runs returns, unless the agent type interleaves the
    /// request's type; or says why the agent couldn't. The request gives up at its deadline: when its asker cancels it, when
    /// the silo stops, or a little before Orleans' response timeout, so that the asker hears why rather than timing out.
    /// </summary>
    internal async Task<AgentAnswer> AnswerAsync(byte[] message, CancellationToken cancellationToken)
    {
        var started = _runtime.Time.GetTimestamp();
        RequestType? requestType = null;
        AgentAnswer? answer = null;
        Activity? span = null;
        try
        {
            AgentEvent request;
            try
            {
                request = AgentEventProtobufFormat.Deserialize(message);
            }
            catch (FormatException exception)
            {
                return answer = AgentAnswer.Not(
                    AgentAnswerKind.Unreadable, $"Agent '{Id}' got a request that isn't an event in the CloudEvents protobuf format: {exception.Message}");
            }

            // The span of the answer, a child of the ask's: the runtime's own agents have none.
            span = StreamAgents.IsOwn(Id.Type) ? null : OagentsActivities.StartAnswer(Id, request);
            if (!_runtime.Requests.TryGet(request.Type, out requestType))
            {
                return answer = AgentAnswer.Not(
                    AgentAnswerKind.Unreadable,
                    $"Agent '{Id}' got request '{request.Id}' from '{request.Source}' of type '{request.Type}', which isn't a request type where the agent runs: register it in the agent's silos as in the asker's process.");
            }

            if (_grain.GrainInstance is not { } agent)
            {
                return answer = AgentAnswer.Not(AgentAnswerKind.Unavailable, $"Agent '{Id}' has no instance to answer request '{request.Id}': ask again.");
            }

            if (!requestType.CanAnswer(agent))
            {
                return answer = AgentAnswer.Not(
                    AgentAnswerKind.NoHandler,
                    $"Agent '{Id}' has no handler for request '{request.Id}' of type '{request.Type}': its class doesn't implement IHandleRequest<{requestType.PayloadType.Name}, {requestType.ResponseType.Name}>.");
            }

            // The request meets the agent's policies and interceptors, which can change it, before its payload is read.
            if (!StreamAgents.IsOwn(Id.Type))
            {
                Intake intake;
                try
                {
                    intake = _runtime.Interception.Incoming(request, Id, isRequest: true, attempt: 1, Logger);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    InterceptionLog.RequestInterceptionFailed(Logger, exception, Id, request.Id, request.Source, request.Type);
                    OagentsActivities.Failed(span, exception);
                    return answer = AgentAnswer.Not(
                        AgentAnswerKind.Failed,
                        $"Agent '{Id}' couldn't take request '{request.Id}' from '{request.Source}', since an interceptor failed: {exception.GetType().Name}: {exception.Message}");
                }

                if (intake.Decision == InterceptionDecision.Deny)
                {
                    return answer = AgentAnswer.Not(
                        AgentAnswerKind.Denied, $"Agent '{Id}' refused request '{request.Id}' from '{request.Source}' of type '{request.Type}': {intake.Reason}");
                }

                request = intake.Event;
            }

            object payload;
            try
            {
                payload = requestType.Event.Decode(request);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return answer = AgentAnswer.Not(
                    AgentAnswerKind.Unreadable, $"Request '{request.Id}' from '{request.Source}' has a payload that isn't a {requestType.PayloadType.Name}: {exception.Message}");
            }

            return answer = await AnswerInTurnAsync(agent, request, requestType, payload, span, cancellationToken);
        }
        finally
        {
            var outcome = answer?.Kind switch
            {
                AgentAnswerKind.Answered => "answered",
                AgentAnswerKind.NoHandler => "no_handler",
                AgentAnswerKind.Unreadable => "unreadable",
                AgentAnswerKind.Unavailable => "unavailable",
                AgentAnswerKind.Denied => "denied",
                null when cancellationToken.IsCancellationRequested => "cancelled",
                _ => "failed",
            };
            _runtime.Instruments.Answered(Id.Type, requestType?.Name, outcome, _runtime.Time.GetElapsedTime(started));
            OagentsActivities.Answered(span, outcome, answer?.Reason);
            span?.Dispose();
        }
    }

    /// <summary>Asks another agent, from a handler of the agent's events or requests: caused by the event or the request.</summary>
    /// <exception cref="InvalidOperationException">
    /// <typeparamref name="TRequest"/> isn't a request type with <typeparamref name="TResponse"/> as its response, or the
    /// target is the agent itself.
    /// </exception>
    internal async ValueTask<TResponse> AskAsync<TRequest, TResponse>(
        AgentId target, TRequest request, AgentEvent cause, CancellationToken handling, CancellationToken cancellationToken)
        where TRequest : notnull
    {
        ArgumentNullException.ThrowIfNull(request);
        var requestType = _runtime.Requests.Get<TRequest, TResponse>();
        if (target == Id)
        {
            throw new InvalidOperationException(
                $"Agent '{Id}' can't ask itself: it reads its own state, and a request waits for the turn that its handler holds.");
        }

        var own = StreamAgents.IsOwn(Id.Type);
        var asked = EventEnvelopes.CausedBy(_runtime.CreateEvent(request, Source, subject: null), cause);
        using var span = own ? null : OagentsActivities.StartAsk(asked, Id, target);
        try
        {
            asked = OagentsActivities.Stamp(asked, span);
            if (!own)
            {
                asked = _runtime.Interception.Asking(asked, Id, target, cause, Logger);
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(handling, cancellationToken);
            var response = await Asks.AskAsync(_grains, _runtime, target, asked, requestType, linked.Token);
            OagentsActivities.Asked(span, exception: null);
            return response;
        }
        catch (Exception exception)
        {
            OagentsActivities.Asked(span, exception);
            throw;
        }
    }

    /// <summary>Starts the span of an event that the agent's turn publishes or sends: the runtime's own agents have none.</summary>
    internal Activity? StartProducer(string operation, AgentEvent outgoing, AgentId? receiver, bool created) =>
        StreamAgents.IsOwn(Id.Type) ? null : OagentsActivities.StartProducer(operation, outgoing, Id, receiver, created);

    /// <summary>
    /// Has the process's interceptors and policies decide on an event that the agent publishes or sends another agent, while it
    /// handles <paramref name="cause"/>: the runtime's own agents' events go as they are.
    /// </summary>
    /// <returns>The event to stage, as the interceptors changed it; null when one dropped it.</returns>
    /// <exception cref="OperationDeniedException">An interceptor or a policy denied it.</exception>
    internal AgentEvent? Intercept(AgentOperations operation, AgentEvent outgoing, AgentId? receiver, AgentEvent cause) =>
        StreamAgents.IsOwn(Id.Type) ? outgoing : _runtime.Interception.Outgoing(operation, outgoing, Id, receiver, cause, Logger);

    // Nine tenths of Orleans' response timeout, within which the asker expects the answer: none, if it has none.
    private static TimeSpan DeadlineOf(TimeSpan responseTimeout) =>
        responseTimeout > TimeSpan.Zero && responseTimeout < TimeSpan.FromMilliseconds(int.MaxValue) ? responseTimeout * 0.9 : Timeout.InfiniteTimeSpan;

    private async Task<AgentAnswer> AnswerInTurnAsync(
        object agent, AgentEvent request, RequestType requestType, object payload, Activity? span, CancellationToken cancellationToken)
    {
        // The request's own token, which its handler sees: its asker cancelling it, the silo stopping or the agent restarting,
        // or its deadline.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopping, _restarting.Token);
        if (_deadline != Timeout.InfiniteTimeSpan)
        {
            deadline.CancelAfter(_deadline);
        }

        var interleaves = _runtime.Interleaves(Id.Type, requestType.Name);
        var entered = false;
        var handedOver = false;
        try
        {
            if (interleaves)
            {
                if (Volatile.Read(ref _interleaving) >= MaxInterleavedRequests)
                {
                    return AgentAnswer.Not(AgentAnswerKind.Unavailable, $"Agent '{Id}' runs {MaxInterleavedRequests} interleaved requests already: ask again later.");
                }
            }
            else
            {
                if (_waiting >= MaxWaitingRequests)
                {
                    return AgentAnswer.Not(AgentAnswerKind.Unavailable, $"Agent '{Id}' has {_waiting} requests waiting for its turn already: ask again later.");
                }

                var waiting = _runtime.Time.GetTimestamp();
                _waiting++;
                try
                {
                    await _gate.WaitAsync(deadline.Token);
                    entered = true;
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    return NotInTime(request, waiting: true);
                }
                finally
                {
                    _waiting--;
                    _runtime.Instruments.RequestWait(Id.Type, requestType.Name, _runtime.Time.GetElapsedTime(waiting));
                }
            }

            // A turn failed while the request waited: its handler would read the turn's changes, which the restart discards.
            if (_fence is { } fence)
            {
                return AgentAnswer.Not(AgentAnswerKind.Unavailable, fence);
            }

            var answering = AnswerReadOnlyAsync(requestType, agent, payload, new AgentRequest(this, request, deadline.Token)).AsTask();
            if (interleaves)
            {
                Interlocked.Increment(ref _interleaving);
                _ = answering.ContinueWith(
                    _ => Interlocked.Decrement(ref _interleaving),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }

            byte[] response;
            try
            {
                response = await answering.WaitAsync(deadline.Token);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                return NotInTime(request, waiting: false);
            }
            catch (Exception) when (_fence is { } failing && !cancellationToken.IsCancellationRequested)
            {
                // A handler that interleaves can fail on what a failed turn left, or as the agent restarts: no fault of its own.
                return AgentAnswer.Not(AgentAnswerKind.Unavailable, failing);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                DispatchLog.RequestFailed(Logger, exception, Id, request.Id, request.Source, request.Type);
                OagentsActivities.Failed(span, exception);
                return AgentAnswer.Not(
                    AgentAnswerKind.Failed,
                    $"Agent '{Id}' failed to answer request '{request.Id}' of type '{request.Type}': {exception.GetType().FullName}: {exception.Message}");
            }
            finally
            {
                if (!answering.IsCompleted)
                {
                    handedOver = entered;
                    _ = RunOnAsync(answering, request, requestType.Name, entered);
                }
            }

            // For a request that interleaves, a turn can fail while it runs, and leave changes in the state that the restart
            // discards: the answer could have read them.
            return _fence is { } failed ? AgentAnswer.Not(AgentAnswerKind.Unavailable, failed) : AgentAnswer.Of(response);
        }
        finally
        {
            if (entered && !handedOver)
            {
                _gate.Release();
            }
        }
    }

    // A handler that runs on after its request gave up on it, as it hadn't stopped when cancelled. It keeps the agent's turn,
    // if it had it, until it returns, so the agent's next turns and requests wait for it, as for a handler of its events. If
    // it doesn't return within another deadline, only a restart frees the agent from it.
    private async Task RunOnAsync(Task answering, AgentEvent request, string requestType, bool turn)
    {
        _runtime.Instruments.Overdue(Id.Type, requestType, 1);
        try
        {
            await (_deadline == Timeout.InfiniteTimeSpan ? answering : answering.WaitAsync(_deadline));
        }
        catch (TimeoutException) when (!answering.IsCompleted)
        {
            Restart(request);
            return;
        }
        catch (Exception)
        {
            // It failed after its request gave up on it: no one awaits it any more.
        }
        finally
        {
            _runtime.Instruments.Overdue(Id.Type, requestType, -1);
        }

        if (turn)
        {
            _gate.Release();
        }
    }

    // Restarts the agent, which only a restart frees from a handler that doesn't return: the requests that wait for its turn
    // stop waiting, and the next activation recovers from the journal, which the handler, only reading, never changed.
    private void Restart(AgentEvent request)
    {
        _fence ??= $"Agent '{Id}' is restarting, since the handler of request '{request.Id}' didn't return after the request gave up on it: ask again.";
        DispatchLog.RequestHandlerStuck(Logger, Id, request.Id, request.Source, request.Type);
        _restarting.Cancel();
        _grain.Deactivate(new DeactivationReason(
            DeactivationReasonCode.ApplicationError,
            $"The handler of request '{request.Id}' of agent '{Id}' didn't return after the request gave up on it."));
    }

    // In an async method of its own, whose flow the answering ends with: what the request handler runs, it runs answering.
    private async ValueTask<byte[]> AnswerReadOnlyAsync(RequestType requestType, object agent, object payload, AgentRequestContext context)
    {
        State.Changes.Answering = true;
        return await requestType.AnswerAsync(agent, payload, context);
    }

    private AgentAnswer NotInTime(AgentEvent request, bool waiting) => AgentAnswer.Not(
        AgentAnswerKind.Unavailable,
        _fence ?? (_stopping.IsCancellationRequested
            ? $"Agent '{Id}' is stopping, so it didn't answer request '{request.Id}': ask again."
            : waiting
                ? $"Agent '{Id}' didn't get a turn for request '{request.Id}' within {_deadline}, while its handlers ran: ask again later."
                : $"Agent '{Id}' didn't answer request '{request.Id}' within {_deadline}."));

    // Admits an event to the agent: ordered topics' events in their order.
    private async ValueTask AdmitAsync(IInboxHandlerContext inbox, object agent, CancellationToken cancellationToken)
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

        // An occurrence of a schedule that the agent cancelled or set again since it triggered.
        if (_schedules.Discards(delivery, out var fired))
        {
            inbox.Complete();
            return;
        }

        if (!EventEnvelopes.TryDecode(delivery.Envelope, out var @event, out var error))
        {
            Fail(inbox, order, eventType: null, "unreadable", error);
            return;
        }

        // The span of the event's handling at this attempt, which ends with its outcome: the runtime's own agents have none.
        var attempt = EventEnvelopes.AttemptOf(delivery.Envelope);
        using var span = StreamAgents.IsOwn(Id.Type) ? null : OagentsActivities.StartHandle(Id, @event, attempt);
        try
        {
            await HandleAsync(inbox, order, agent, @event, attempt, fired, span, cancellationToken);
        }
        catch (Exception exception)
        {
            // A turn that ends without its outcome fails the inbox, which restarts the agent and runs the delivery again.
            OagentsActivities.Restarted(span, exception);
            throw;
        }
    }

    private async ValueTask HandleAsync(
        IInboxHandlerContext inbox, Order? order, object agent, AgentEvent @event, int attempt, string? fired, Activity? span, CancellationToken cancellationToken)
    {
        var delivery = inbox.Message;

        // The event's type, if the agent handles it: with its own version's handler, or else with the first later version's
        // that it handles, through upcasters.
        EventType? upcastTo = null;
        var eventType = _runtime.EventTypes.TryGet(@event.Type, out var registered)
            && (registered.CanHandle(agent) || _runtime.Upcasters.TryFind(registered, agent, out upcastTo))
                ? registered
                : null;

        // The handler threw after it changed state, or the turn failed to commit, and restarting the agent discarded that:
        // the failure is contained now, without handling the event again.
        if (_failures.TryGet(_grainId, delivery, out var failure))
        {
            Contain(inbox, order, @event, upcastTo, attempt, failure, exception: null, span);
            return;
        }

        var due = delivery.Envelope.DeliverAt is { } deliverAt && deliverAt > delivery.SentAt ? deliverAt : delivery.SentAt;
        _runtime.Instruments.Age(Id.Type, @event.Type, _runtime.Time.GetUtcNow() - due);

        // The event meets the agent's policies and interceptors, at each attempt, but for what the agent sent itself, its
        // schedules' occurrences among them, and the runtime's own agents' events.
        if (!StreamAgents.IsOwn(Id.Type) && !EventEnvelopes.IsToSelf(delivery.Envelope) && !ScheduleTable.TryGetOccurrence(delivery.Envelope, out _, out _))
        {
            Intake intake;
            try
            {
                intake = _runtime.Interception.Incoming(@event, Id, isRequest: false, attempt, Logger);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                // An interceptor that throws fails the attempt, as a handler that throws before it changes anything does.
                Contain(inbox, order, @event, upcastTo, attempt, HandlerFailure.Of(exception), exception, span);
                return;
            }

            switch (intake.Decision)
            {
                case InterceptionDecision.Deny:
                    Fail(inbox, order, @event.Type, "denied", $"Agent '{Id}' was denied event '{@event.Id}' from '{@event.Source}' of type '{@event.Type}': {intake.Reason}", span);
                    return;
                case InterceptionDecision.Drop:
                    // Done without its handler: an ordered topic's sequence moves on past it, as past a handled event.
                    if (order is { } dropped)
                    {
                        _ordering.Done(dropped.Sender, dropped.Sequence);
                    }

                    inbox.Complete();
                    _runtime.Instruments.Dropped(Id.Type, @event.Type);
                    OagentsActivities.Ended(span, "dropped");
                    return;
                default:
                    @event = intake.Event;
                    break;
            }
        }

        var turn = new AgentTurn(this, inbox, @event, attempt, cancellationToken);

        // A one-shot schedule is done once its occurrence is handled: in its turn, which the handler can set it again in.
        if (fired is not null)
        {
            turn.StageSchedule(fired, entry: null);
        }

        Func<ValueTask> handle;
        if (eventType is not null)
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
                Fail(inbox, order, @event.Type, "unreadable", $"Event '{@event.Id}' from '{@event.Source}' has a payload that isn't a {eventType.PayloadType.Name}: {exception.Message}", span, exception);
                return;
            }

            if (upcastTo is not null)
            {
                try
                {
                    payload = _runtime.Upcasters.Upcast(eventType, payload, upcastTo);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    // An upcaster is a pure function, so one that throws always will, as a payload that doesn't read.
                    Fail(inbox, order, @event.Type, "unreadable", $"Event '{@event.Id}' from '{@event.Source}' couldn't be upcast from {eventType.PayloadType.Name} to {upcastTo.PayloadType.Name}, which agent '{Id}' handles: {exception.Message}", span, exception);
                    return;
                }
            }

            var handler = upcastTo ?? eventType;
            handle = () => handler.HandleAsync(agent, payload, turn);
        }
        else if (agent is IHandle<AgentEvent> envelopes)
        {
            handle = () => envelopes.HandleAsync(@event, turn);
        }
        else
        {
            Fail(inbox, order, @event.Type, "no_handler", $"Agent '{Id}' has no handler for event '{@event.Id}' of type '{@event.Type}'.", span);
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
                Contain(inbox, order, @event, upcastTo, attempt, HandlerFailure.Of(exception), exception, span);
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
            turn.Commit(_outbox, _sent, _schedules, _ephemeral);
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
        OagentsActivities.Ended(span, "completed");
        if (upcastTo is not null)
        {
            _runtime.Instruments.Upcast(Id.Type, @event.Type, upcastTo.Name);
        }
    }

    // An event of an ordered topic whose number the agent moved past, giving up on it, before it arrived.
    private void Late(IInboxHandlerContext inbox, string sender, long sequence)
    {
        var known = EventEnvelopes.TryDecode(inbox.Message.Envelope, out var @event, out _);
        inbox.Fail(
            $"Agent '{Id}' gave up waiting for {(known ? $"event '{@event!.Id}' from '{@event.Source}'" : $"message '{inbox.Message.Envelope.MessageId}'")}, number {sequence} of the ordered events that '{sender}' sends it, and moved past it before it arrived: redrive it to handle it out of order.");
        _runtime.Instruments.DeadLettered(Id.Type, known ? @event!.Type : null, "late");
    }

    // A dead letter ends the agent's part in its event, so the sender's sequence moves on, and a one-shot schedule whose
    // occurrence it is is done, in the same journal write: before the outcome, since a send that throws after it would commit
    // what came before it, with the outcome. The reason is the metric's and the span's, and the description the dead letter's.
    private void Fail(
        IInboxHandlerContext inbox,
        Order? order,
        string? eventType,
        string reason,
        string description,
        Activity? span = null,
        Exception? exception = null,
        string? errorType = null)
    {
        if (order is { } done)
        {
            _ordering.Done(done.Sender, done.Sequence);
        }

        _schedules.Failed(inbox.Message);

        inbox.Fail(description);
        _runtime.Instruments.DeadLettered(Id.Type, eventType, reason);
        OagentsActivities.DeadLettered(span, reason, description, errorType, exception);
    }

    /// <summary>
    /// Ends a failed attempt, in one journal write: with the delivery's completion and a copy of it that the agent sends
    /// itself to handle the event again later, or, when no attempt is left, with a dead letter.
    /// </summary>
    private void Contain(
        IInboxHandlerContext inbox, Order? order, AgentEvent @event, EventType? upcastTo, int attempt, HandlerFailure failure, Exception? exception, Activity? span)
    {
        // The retry policy is the handler's: of the version that the event was upcast to, if it was.
        var policy = _runtime.RetryPolicyFor(Id.Type, upcastTo?.Name ?? @event.Type);
        if (failure.Permanent || attempt >= policy.MaxAttempts)
        {
            var reason = failure.Permanent
                ? $"Agent '{Id}' can never handle event '{@event.Id}' from '{@event.Source}': {failure.Reason}"
                : $"Agent '{Id}' failed to handle event '{@event.Id}' from '{@event.Source}' at {attempt} attempt(s), all that its retry policy allows: {failure.Reason}";
            Fail(inbox, order, @event.Type, failure.Permanent ? "permanent" : "attempts_exhausted", reason, span, exception, failure.ErrorType);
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
        OagentsActivities.Retried(span, failure, exception);
        DispatchLog.Retrying(Logger, exception, Id, @event.Id, @event.Source, @event.Type, attempt, policy.MaxAttempts, at);
    }

    // A delivery's place in an ordered topic: its sender, and its number in the sender's sequence.
    private readonly record struct Order(string Sender, long Sequence);

    // The inbox's delivery, which knows whether it has its outcome: the inbox fails if it ends without one.
    private sealed class Delivery(IInboxHandlerContext inbox) : IInboxHandlerContext
    {
        public bool Ended { get; private set; }

        public InboxMessage Message => inbox.Message;

        public void Complete()
        {
            inbox.Complete();
            Ended = true;
        }

        public void Fail(string reason)
        {
            inbox.Fail(reason);
            Ended = true;
        }
    }
}
