namespace Oagents;

/// <summary>Publishes events, sends them, and asks agents, from outside the agents: a gateway, a service or a test.</summary>
/// <remarks>
/// <para>
/// The runtime implements this. Publishing and sending are durable: the task completes once the runtime has accepted the
/// event, and the event is then delivered even if the caller goes away. An event's <see cref="AgentEvent.Id"/>, with its
/// <see cref="AgentEvent.Source"/>, is its identity, so publishing or sending the same event again delivers it once.
/// </para>
/// <para>
/// The runtime retries a delivery with the same event while an agent's inbox is full, and a few times when it fails for a
/// moment, as while the agent's silo goes away. A call that still fails throws; to retry it, publish or send the same event
/// again, in its envelope, since a payload gets an envelope with a new id at each call.
/// </para>
/// <para>Asking is a direct call: it isn't journaled, and the agent answers it at most once.</para>
/// </remarks>
public interface IAgentClient
{
    /// <summary>Publishes an event on the topic of its type and <see cref="AgentEvent.Subject"/>.</summary>
    /// <param name="event">The event, in its envelope, with a subject.</param>
    /// <param name="cancellationToken">A token that stops waiting for the runtime to accept the event.</param>
    /// <returns>A task that completes when the runtime has accepted the event.</returns>
    ValueTask PublishAsync(AgentEvent @event, CancellationToken cancellationToken = default);

    /// <summary>Publishes an event on its topic: the payload type's event type, and <paramref name="subject"/>.</summary>
    /// <typeparam name="TEvent">The payload type: a type registered with an event type name, never <see cref="AgentEvent"/>.</typeparam>
    /// <param name="event">The payload.</param>
    /// <param name="subject">The topic source, such as the campaign the event belongs to.</param>
    /// <param name="cancellationToken">A token that stops waiting for the runtime to accept the event.</param>
    /// <returns>A task that completes when the runtime has accepted the event.</returns>
    ValueTask PublishAsync<TEvent>(TEvent @event, string subject, CancellationToken cancellationToken = default)
        where TEvent : notnull;

    /// <summary>Sends an event to one agent.</summary>
    /// <param name="target">The agent.</param>
    /// <param name="event">The event, in its envelope.</param>
    /// <param name="cancellationToken">A token that stops waiting for the runtime to accept the event.</param>
    /// <returns>A task that completes when the runtime has accepted the event.</returns>
    ValueTask SendAsync(AgentId target, AgentEvent @event, CancellationToken cancellationToken = default);

    /// <summary>Sends an event to one agent.</summary>
    /// <typeparam name="TEvent">The payload type: a type registered with an event type name, never <see cref="AgentEvent"/>.</typeparam>
    /// <param name="target">The agent.</param>
    /// <param name="event">The payload.</param>
    /// <param name="cancellationToken">A token that stops waiting for the runtime to accept the event.</param>
    /// <returns>A task that completes when the runtime has accepted the event.</returns>
    ValueTask SendAsync<TEvent>(AgentId target, TEvent @event, CancellationToken cancellationToken = default)
        where TEvent : notnull;

    /// <summary>Asks an agent: a direct request that its <see cref="IHandleRequest{TRequest, TResponse}"/> answers.</summary>
    /// <typeparam name="TRequest">The request's type.</typeparam>
    /// <typeparam name="TResponse">The response's type.</typeparam>
    /// <param name="target">The agent.</param>
    /// <param name="request">The request.</param>
    /// <param name="cancellationToken">A token that cancels the request.</param>
    /// <returns>The response.</returns>
    ValueTask<TResponse> AskAsync<TRequest, TResponse>(AgentId target, TRequest request, CancellationToken cancellationToken = default)
        where TRequest : notnull;
}
