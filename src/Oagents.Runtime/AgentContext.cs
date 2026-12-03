using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Oagents.Runtime;
using Orleans.Durable.Journaling;
using Orleans.Durable.Messaging;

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
/// passed in its envelope is staged as it is, so the same event staged again is delivered once.
/// </para>
/// </remarks>
public sealed class AgentContext
{
    private readonly AgentRuntime _runtime;
    private readonly IOutbox _outbox;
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
        Source = id.ToSource(_runtime.ClusterName);
        State = new AgentState(services.GetRequiredService<IDurableStateManager>());
        Logger = services.GetRequiredService<ILoggerFactory>().CreateLogger($"Oagents.Agents.{id.Type}");
        _outbox = services.GetRequiredService<IOutbox>();

        // Registered while the agent is constructed, so that events recovered from the journal find it.
        services.GetRequiredService<IInbox>().Register(new AgentInboxHandler(this, grain));
    }

    /// <summary>Gets the agent's id.</summary>
    public AgentId Id { get; }

    /// <summary>Gets the source of the events the agent publishes: <c>oagents://{cluster}/{type}/{key}</c>.</summary>
    public string Source { get; }

    /// <summary>Gets the agent's journaled state.</summary>
    public AgentState State { get; }

    /// <summary>Gets the agent's logger.</summary>
    public ILogger Logger { get; }

    /// <summary>Gets the clock that stamps the agent's events.</summary>
    public TimeProvider Time => _runtime.Time;

    internal AgentRuntime Runtime => _runtime;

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

    /// <summary>Handles one event from the inbox, and stages its outcome: the turn's events, and the delivery's completion.</summary>
    internal async ValueTask HandleAsync(IInboxHandlerContext inbox, AgentEvent @event, object agent, CancellationToken cancellationToken)
    {
        var turn = new AgentTurn(this, inbox, @event, cancellationToken);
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
                inbox.Fail($"Event '{@event.Id}' from '{@event.Source}' has a payload that isn't a {eventType.PayloadType.Name}: {exception.Message}");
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
            inbox.Fail($"Agent '{Id}' has no handler for event '{@event.Id}' of type '{@event.Type}'.");
            return;
        }

        _turn = turn;
        try
        {
            await handle();
        }
        finally
        {
            _turn = null;
        }

        // From here to the end, nothing awaits: the outbox stages the turn's events, and the inbox commits them with the
        // handler's state changes and the delivery's completion.
        turn.Commit(_outbox);
        inbox.Complete();
    }
}
