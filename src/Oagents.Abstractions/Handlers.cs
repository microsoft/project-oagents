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
/// <typeparam name="TRequest">The request's type: a payload type registered with an event type name, for asks only.</typeparam>
/// <typeparam name="TResponse">The response's type.</typeparam>
/// <remarks>
/// <para>
/// A request is a direct call, for queries: it isn't journaled, nor retried, and it's answered at most once. It waits for
/// the agent's turn, so it never runs while a handler of the agent's events does, or another request, and it reads the
/// state as the agent's handled events left it. The journal writes that state after a batch of events, so a request can
/// read it a little before it's durable: if the write fails, the agent recovers from its journal and handles those events
/// again. A request isn't ordered with the events sent before it, which the agent may not have handled yet.
/// </para>
/// <para>
/// A handler reads state, and asks other agents: changing the agent's state or staging events throws
/// <see cref="InvalidOperationException"/>, so nothing a request does reaches the journal. Keep the values in the agent's
/// state immutable, since changing an object that a value holds, in place, is a change that the runtime can't see.
/// </para>
/// <para>
/// A request that must answer while the agent handles an event, such as an AI agent's status during a model call, can
/// interleave with its handlers: the runtime's <c>[Interleave]</c> on the handler opts its request type in.
/// </para>
/// </remarks>
public interface IHandleRequest<in TRequest, TResponse>
    where TRequest : notnull
{
    /// <summary>Answers a request.</summary>
    /// <param name="request">The request.</param>
    /// <param name="context">The request's context.</param>
    /// <returns>The response.</returns>
    ValueTask<TResponse> HandleAsync(TRequest request, AgentRequestContext context);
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

    /// <summary>
    /// Asks another agent: a direct request that its <see cref="IHandleRequest{TRequest, TResponse}"/> answers, caused by
    /// <see cref="Event"/>, as a staged event is. Ask with the handler's other asynchronous work, before it changes state: an
    /// attempt that's retried asks again.
    /// </summary>
    /// <typeparam name="TRequest">The request's type: a payload type registered with an event type name, and its response type.</typeparam>
    /// <typeparam name="TResponse">The response's type.</typeparam>
    /// <param name="target">The agent, never the one that handles the event.</param>
    /// <param name="request">The request.</param>
    /// <param name="cancellationToken">A token that cancels the request, besides <see cref="CancellationToken"/>.</param>
    /// <returns>The response.</returns>
    /// <exception cref="AgentRequestException">The agent couldn't answer.</exception>
    /// <exception cref="InvalidOperationException">
    /// <typeparamref name="TRequest"/> isn't a request type with <typeparamref name="TResponse"/> as its response, or the target
    /// is the agent itself.
    /// </exception>
    /// <remarks>
    /// An agent whose handler waits for an answer that needs its own turn, through a chain of asks that comes back to it,
    /// waits until the request's deadline: agents converse with events, and ask only for what they read.
    /// </remarks>
    public abstract ValueTask<TResponse> AskAsync<TRequest, TResponse>(AgentId target, TRequest request, CancellationToken cancellationToken = default)
        where TRequest : notnull;
}

/// <summary>What a request handler knows about the request it answers.</summary>
/// <remarks>The runtime implements this.</remarks>
public abstract class AgentRequestContext
{
    /// <summary>Gets the agent that answers the request.</summary>
    public abstract AgentId Agent { get; }

    /// <summary>Gets the agent that asked, or <see langword="null"/> when a client did.</summary>
    public abstract AgentId? Caller { get; }

    /// <summary>
    /// Gets the request's envelope: its id, its source, the asker, and, from an agent's handler, the correlation, tenant,
    /// session, actor and trace of the event it handles.
    /// </summary>
    public abstract AgentEvent Request { get; }

    /// <summary>Gets the token that cancels the request: when its caller gives up, its deadline passes, or the agent stops.</summary>
    /// <remarks>
    /// A handler that doesn't stop when it's cancelled keeps the agent's turn until it returns, though its response is lost,
    /// so the agent's events and requests wait for it; if it doesn't return within another deadline, the runtime restarts
    /// the agent, which recovers from its journal without it.
    /// </remarks>
    public abstract CancellationToken CancellationToken { get; }

    /// <summary>
    /// Asks another agent, as <see cref="EventContext.AskAsync{TRequest, TResponse}(AgentId, TRequest, CancellationToken)"/>
    /// does, caused by <see cref="Request"/>.
    /// </summary>
    /// <typeparam name="TRequest">The request's type: a payload type registered with an event type name, and its response type.</typeparam>
    /// <typeparam name="TResponse">The response's type.</typeparam>
    /// <param name="target">The agent, never the one that answers this request.</param>
    /// <param name="request">The request.</param>
    /// <param name="cancellationToken">A token that cancels the request, besides <see cref="CancellationToken"/>.</param>
    /// <returns>The response.</returns>
    /// <exception cref="AgentRequestException">The agent couldn't answer.</exception>
    /// <exception cref="InvalidOperationException">
    /// <typeparamref name="TRequest"/> isn't a request type with <typeparamref name="TResponse"/> as its response, or the target
    /// is the agent itself.
    /// </exception>
    public abstract ValueTask<TResponse> AskAsync<TRequest, TResponse>(AgentId target, TRequest request, CancellationToken cancellationToken = default)
        where TRequest : notnull;
}
