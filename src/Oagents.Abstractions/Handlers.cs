namespace Oagents;

/// <summary>Handles the events of one type that an agent receives.</summary>
/// <typeparam name="TEvent">The event's payload type.</typeparam>
/// <remarks>
/// <para>
/// Events from a <c>durable</c> topic are handled effectively once. A handler does its fallible, asynchronous work first, with
/// local values, then stages its state changes and its outgoing events through the <see cref="EventContext"/>. The runtime
/// commits the delivery, the state and the outgoing events together, in one journal write, once the handler returns.
/// </para>
/// <para>
/// A handler that throws commits nothing, and its event is retried later, as the agent's retry policy says, while the agent
/// handles its other events; once the attempts run out, the event is dead-lettered. Throw
/// <see cref="PermanentFailureException"/> for an event that can never be handled, to dead-letter it at once.
/// <see cref="EventContext.Attempt"/> counts the attempts.
/// </para>
/// <para>An agent handles one message at a time, so handlers need no locks.</para>
/// </remarks>
public interface IHandle<in TEvent>
    where TEvent : notnull
{
    /// <summary>Handles an event.</summary>
    /// <param name="event">The event's payload.</param>
    /// <param name="context">The event's envelope, and the operations a handler stages.</param>
    /// <returns>A task that completes when the event is handled.</returns>
    ValueTask HandleAsync(TEvent @event, EventContext context);
}

/// <summary>Answers the requests of one type that an agent receives.</summary>
/// <typeparam name="TRequest">The request's type.</typeparam>
/// <typeparam name="TResponse">The response's type.</typeparam>
/// <remarks>A request is a direct call, for queries: it isn't journaled, and it's answered at most once.</remarks>
public interface IHandleRequest<in TRequest, TResponse>
    where TRequest : notnull
{
    /// <summary>Answers a request.</summary>
    /// <param name="request">The request.</param>
    /// <param name="context">The request's context.</param>
    /// <returns>The response.</returns>
    ValueTask<TResponse> HandleAsync(TRequest request, RequestContext context);
}

/// <summary>What a handler knows about the event it handles, and the operations it stages.</summary>
/// <remarks>
/// The runtime implements this. Staged operations take effect when the handler returns, with its state changes: if the
/// handler throws, none of them do. An event that the runtime puts in an envelope, from a payload, is caused by
/// <see cref="Event"/>: the runtime sets its <see cref="AgentEvent.CausationId"/> to <see cref="Event"/>'s id, carries over
/// the correlation, or starts one with <see cref="Event"/>'s id, and carries over the tenant, session, actor and trace. An
/// event passed in its envelope is staged as it is, so staging the same event again delivers it once. Its source and id
/// identify it: a different event with the identity of one the handler staged, or that the agent sent and isn't delivered
/// yet, throws <see cref="InvalidOperationException"/> where it's staged, which the handler can catch; if it doesn't, the
/// handled event is dead-lettered, since retrying it can't help.
/// </remarks>
public abstract class EventContext
{
    /// <summary>Gets the agent that handles the event.</summary>
    public abstract AgentId Agent { get; }

    /// <summary>Gets the event's envelope: its attributes, and its payload as delivered.</summary>
    public abstract AgentEvent Event { get; }

    /// <summary>Gets the token that cancels the handler, such as when the agent's silo shuts down.</summary>
    public abstract CancellationToken CancellationToken { get; }

    /// <summary>
    /// Gets which attempt at handling the event this is: 1 at first, and one more each time the runtime retries the event
    /// after its handler threw.
    /// </summary>
    public abstract int Attempt { get; }

    /// <summary>Stages an event to publish on its topic: the payload type's event type, and a source.</summary>
    /// <typeparam name="TEvent">The payload type: a type registered with an event type name, never <see cref="AgentEvent"/>.</typeparam>
    /// <param name="event">The payload.</param>
    /// <param name="subject">The topic source, or <see langword="null"/> for the handled event's <see cref="AgentEvent.Subject"/>.</param>
    public abstract void Publish<TEvent>(TEvent @event, string? subject = null)
        where TEvent : notnull;

    /// <summary>Stages an event to publish on the topic of its type and <see cref="AgentEvent.Subject"/>.</summary>
    /// <param name="event">The event, in its envelope.</param>
    /// <exception cref="InvalidOperationException">A different event has the event's identity, and isn't delivered yet.</exception>
    public abstract void Publish(AgentEvent @event);

    /// <summary>Stages an event to send to one agent.</summary>
    /// <typeparam name="TEvent">The payload type: a type registered with an event type name, never <see cref="AgentEvent"/>.</typeparam>
    /// <param name="target">The agent.</param>
    /// <param name="event">The payload.</param>
    public abstract void Send<TEvent>(AgentId target, TEvent @event)
        where TEvent : notnull;

    /// <summary>Stages an event to send to one agent.</summary>
    /// <param name="target">The agent.</param>
    /// <param name="event">The event, in its envelope.</param>
    /// <exception cref="InvalidOperationException">A different event has the event's identity, and isn't delivered yet.</exception>
    public abstract void Send(AgentId target, AgentEvent @event);
}

/// <summary>What a request handler knows about the request it answers.</summary>
/// <remarks>The runtime implements this.</remarks>
public abstract class RequestContext
{
    /// <summary>Gets the agent that answers the request.</summary>
    public abstract AgentId Agent { get; }

    /// <summary>Gets the agent that asked, or <see langword="null"/> when a client did.</summary>
    public abstract AgentId? Caller { get; }

    /// <summary>Gets the token that cancels the request, such as when its caller gives up.</summary>
    public abstract CancellationToken CancellationToken { get; }
}
