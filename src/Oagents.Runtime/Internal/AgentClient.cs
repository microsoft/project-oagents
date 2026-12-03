using Orleans.Durable.Messaging;

namespace Oagents.Runtime;

/// <summary>
/// Publishes and sends events from outside the agents. It delivers each event to each receiving agent's inbox, and returns
/// once every inbox has accepted it durably; a retry delivers the same messages again, which the inboxes deduplicate.
/// </summary>
internal sealed class AgentClient(IGrainFactory grains, AgentRuntime runtime) : IAgentClient
{
    // Backpressure retries start at a second, as an outbox's do (spike S2), and slow down to every half minute.
    private static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan SlowestRetry = TimeSpan.FromSeconds(30);

    public ValueTask PublishAsync(AgentEvent @event, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(@event);
        var subject = @event.Subject ?? throw new ArgumentException(
            $"Event '{@event.Id}' has no subject: a published event's subject is its topic source.", nameof(@event));
        var receivers = runtime.Subscriptions.Resolve(@event.Type, subject).ToArray();
        return receivers.Length switch
        {
            0 => ValueTask.CompletedTask,
            1 => DeliverAsync(receivers[0], @event, cancellationToken),
            _ => new ValueTask(Task.WhenAll(receivers.Select(receiver => DeliverAsync(receiver, @event, cancellationToken).AsTask()))),
        };
    }

    public ValueTask PublishAsync<TEvent>(TEvent @event, string subject, CancellationToken cancellationToken = default)
        where TEvent : notnull
    {
        ArgumentException.ThrowIfNullOrEmpty(subject);
        return PublishAsync(runtime.CreateEvent(@event, runtime.ClientSource, subject), cancellationToken);
    }

    public ValueTask SendAsync(AgentId target, AgentEvent @event, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(@event);
        return DeliverAsync(target, @event, cancellationToken);
    }

    public ValueTask SendAsync<TEvent>(AgentId target, TEvent @event, CancellationToken cancellationToken = default)
        where TEvent : notnull => SendAsync(target, runtime.CreateEvent(@event, runtime.ClientSource, subject: null), cancellationToken);

    public ValueTask<TResponse> AskAsync<TRequest, TResponse>(AgentId target, TRequest request, CancellationToken cancellationToken = default)
        where TRequest : notnull =>
        throw new NotSupportedException("Agents don't answer requests yet: asking arrives with direct calls between agents.");

    private async ValueTask DeliverAsync(AgentId receiver, AgentEvent @event, CancellationToken cancellationToken)
    {
        var inbox = grains.GetGrain<IMessagingExtension>(runtime.Resolver.GetGrainId(receiver));

        // Every attempt delivers the same message, with the same identity and sending time, so the inbox accepts it once.
        var message = new InboxMessage { Envelope = EventEnvelopes.ToEnvelope(@event, receiver), SentAt = runtime.Time.GetUtcNow() };
        var delay = FirstRetry;
        while (true)
        {
            var result = await inbox.DeliverAsync(message, cancellationToken);
            switch (result)
            {
                case DeliveryResult.Accepted or DeliveryResult.Duplicate:
                    return;
                case DeliveryResult.Backpressured:
                    await Task.Delay(delay, runtime.Time, cancellationToken);
                    delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, SlowestRetry.Ticks));
                    break;
                case DeliveryResult.DeadLettered deadLettered:
                    throw new InvalidOperationException($"Agent '{receiver}' rejected event '{@event.Id}': {deadLettered.Reason}");
                case DeliveryResult.HandlerNotFound:
                    throw new InvalidOperationException($"Agent '{receiver}' has no handler for events: its class must derive from Agent.");
                default:
                    throw new InvalidOperationException($"Agent '{receiver}' didn't accept event '{@event.Id}': its inbox answered {result}.");
            }
        }
    }
}
