namespace Oagents;

/// <summary>
/// Publishes events, sends them, asks agents, and watches ephemeral topics, from outside the agents: a gateway, a service or a
/// test.
/// </summary>
/// <remarks>
/// <para>
/// The runtime implements this. Publishing and sending are durable: the task completes once the runtime has accepted the
/// event, and the event is then delivered even if the caller goes away. An event's <see cref="AgentEvent.Id"/>, with its
/// <see cref="AgentEvent.Source"/>, is its identity, so publishing or sending the same event again delivers it once. The
/// events of ephemeral topics are the exception: publishing one hands it to their transport, best effort.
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
    /// <returns>
    /// A task that completes when the runtime has accepted the event; for an ephemeral topic's, when its transport has taken it,
    /// without waiting for anyone to have it.
    /// </returns>
    /// <exception cref="ArgumentException">The event is of a request type, which agents ask.</exception>
    ValueTask PublishAsync(AgentEvent @event, CancellationToken cancellationToken = default);

    /// <summary>Publishes an event on its topic: the payload type's event type, and <paramref name="subject"/>.</summary>
    /// <typeparam name="TEvent">The payload type: a type registered with an event type name, never <see cref="AgentEvent"/>.</typeparam>
    /// <param name="event">The payload.</param>
    /// <param name="subject">The topic source, such as the campaign the event belongs to.</param>
    /// <param name="cancellationToken">A token that stops waiting for the runtime to accept the event.</param>
    /// <returns>A task that completes when the runtime has accepted the event.</returns>
    /// <exception cref="ArgumentException">The payload type is a request type, which agents ask.</exception>
    ValueTask PublishAsync<TEvent>(TEvent @event, string subject, CancellationToken cancellationToken = default)
        where TEvent : notnull;

    /// <summary>Sends an event to one agent.</summary>
    /// <param name="target">The agent.</param>
    /// <param name="event">The event, in its envelope.</param>
    /// <param name="cancellationToken">A token that stops waiting for the runtime to accept the event.</param>
    /// <returns>A task that completes when the runtime has accepted the event.</returns>
    /// <exception cref="ArgumentException">The event is of a request type, which agents ask.</exception>
    ValueTask SendAsync(AgentId target, AgentEvent @event, CancellationToken cancellationToken = default);

    /// <summary>Sends an event to one agent.</summary>
    /// <typeparam name="TEvent">The payload type: a type registered with an event type name, never <see cref="AgentEvent"/>.</typeparam>
    /// <param name="target">The agent.</param>
    /// <param name="event">The payload.</param>
    /// <param name="cancellationToken">A token that stops waiting for the runtime to accept the event.</param>
    /// <returns>A task that completes when the runtime has accepted the event.</returns>
    /// <exception cref="ArgumentException">The payload type is a request type, which agents ask.</exception>
    ValueTask SendAsync<TEvent>(AgentId target, TEvent @event, CancellationToken cancellationToken = default)
        where TEvent : notnull;

    /// <summary>
    /// Asks an agent: a direct request that its <see cref="IHandleRequest{TRequest, TResponse}"/> answers, from the state as
    /// its handled events left it. It isn't journaled, nor retried: it's answered at most once.
    /// </summary>
    /// <typeparam name="TRequest">The request's type: a payload type registered with an event type name, and its response type.</typeparam>
    /// <typeparam name="TResponse">The response's type.</typeparam>
    /// <param name="target">The agent.</param>
    /// <param name="request">The request.</param>
    /// <param name="cancellationToken">A token that cancels the request, which the agent's handler sees.</param>
    /// <returns>The response.</returns>
    /// <exception cref="AgentRequestException">The agent couldn't answer: <see cref="AgentRequestException.Failure"/> says why.</exception>
    /// <exception cref="InvalidOperationException">
    /// <typeparamref name="TRequest"/> isn't a request type with <typeparamref name="TResponse"/> as its response in this
    /// process: the agents' assembly registers the request types they answer, where the process references it, and
    /// <c>OagentsOptions.AddRequestType</c> does elsewhere.
    /// </exception>
    /// <remarks>
    /// <para>
    /// A request isn't ordered with the events sent before it: the agent may not have handled them yet. To read what an event
    /// changed, ask until the answer shows it.
    /// </para>
    /// <para>
    /// The request waits for the agent's turn, while a handler of its events runs, and gives up a little before Orleans'
    /// response timeout, 30 seconds by default, with an <see cref="AgentRequestException"/> whose failure is
    /// <see cref="AgentRequestFailure.Unavailable"/>. A call that gets no answer at all, as when the agent's silo goes away,
    /// throws as Orleans does, such as <see cref="TimeoutException"/>.
    /// </para>
    /// </remarks>
    ValueTask<TResponse> AskAsync<TRequest, TResponse>(AgentId target, TRequest request, CancellationToken cancellationToken = default)
        where TRequest : notnull;

    /// <summary>
    /// Watches ephemeral topics: those of an event type, or of the event types that a prefix begins. Once the task completes,
    /// the watch gets the events that the topics' transport carries from then on, from agents, clients and producers outside
    /// the cluster, best effort.
    /// </summary>
    /// <param name="eventType">
    /// An event type that the process declares ephemeral, or a prefix of event types, of whole segments ending with a dot, such
    /// as <c>com.contoso.campaigns.</c>: the watch gets the events of the ephemeral topics, among those the process declares,
    /// that it begins.
    /// </param>
    /// <param name="cancellationToken">A token that stops setting the watch up.</param>
    /// <returns>The watch, which has every tenant's events: dispose it to end it.</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="eventType"/> is neither an event type nor a prefix, or is an event type that isn't an ephemeral topic.
    /// </exception>
    /// <exception cref="InvalidOperationException">The process has no ephemeral transport.</exception>
    ValueTask<IEventWatch> WatchAsync(string eventType, CancellationToken cancellationToken = default);
}
