using Orleans.Durable.Messaging;

namespace Oagents.Runtime;

/// <summary>
/// Publishes and sends events from outside the agents. It delivers each event to each receiving agent's inbox, and returns
/// once every inbox has accepted it durably. Each delivery retries with the same message, which the inbox accepts once:
/// while the inbox is full, until the caller cancels, and a few times when the call fails, as while the agent's silo goes
/// away or the agent restarts; so does a caller that retries with the same event. An event of a stream topic goes to the
/// stream instead, and its publish returns once the stream has it; and one of an ephemeral topic to the ephemeral transport,
/// whose publish returns once the transport has taken it. Watches are the ephemeral transport's. Asks call the agent once,
/// and aren't retried. The process's interceptors and policies decide on each event and request first.
/// </summary>
internal sealed class AgentClient(IGrainFactory grains, AgentRuntime runtime) : IAgentClient
{
    // Backpressure retries start at a second, as an outbox's do (spike S2), and slow down to every half minute.
    private static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan SlowestRetry = TimeSpan.FromSeconds(30);

    // A call that fails is retried for half a minute: 1, 2, 4, 8 and 16 seconds apart.
    private const int MaxFailedCalls = 5;

    public ValueTask PublishAsync(AgentEvent @event, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(@event);
        CheckNotRequest(@event);
        if (runtime.Interception.Outgoing(AgentOperations.Publish, @event, sender: null, receiver: null, cause: null, runtime.Interception.Logger) is not { } intercepted)
        {
            return ValueTask.CompletedTask;
        }

        @event = intercepted;
        if (runtime.IsEphemeral(@event.Type))
        {
            return PublishEphemeralAsync(@event, cancellationToken);
        }

        if (runtime.IsStream(@event.Type))
        {
            return (runtime.Stream ?? throw new InvalidOperationException(
                $"Event type '{@event.Type}' is a stream topic, but this process has no stream transport to publish it: add one, such as with AddNatsStreams."))
                .PublishAsync(@event, cancellationToken);
        }

        var receivers = runtime.Routing.Current.Resolve(@event.Type, @event.Subject, @event.TenantId);
        return receivers.Count switch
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
        CheckNotRequest(@event);
        return runtime.Interception.Outgoing(AgentOperations.Send, @event, sender: null, target, cause: null, runtime.Interception.Logger) is { } intercepted
            ? DeliverAsync(target, intercepted, cancellationToken)
            : ValueTask.CompletedTask;
    }

    public ValueTask SendAsync<TEvent>(AgentId target, TEvent @event, CancellationToken cancellationToken = default)
        where TEvent : notnull => SendAsync(target, runtime.CreateEvent(@event, runtime.ClientSource, subject: null), cancellationToken);

    public async ValueTask<TResponse> AskAsync<TRequest, TResponse>(AgentId target, TRequest request, CancellationToken cancellationToken = default)
        where TRequest : notnull
    {
        ArgumentNullException.ThrowIfNull(request);
        var requestType = runtime.Requests.Get<TRequest, TResponse>();
        var asked = runtime.Interception.Asking(runtime.CreateEvent(request, runtime.ClientSource, subject: null), sender: null, target, cause: null, runtime.Interception.Logger);
        return await Asks.AskAsync(grains, runtime, target, asked, requestType, cancellationToken);
    }

    public ValueTask<IEventWatch> WatchAsync(string eventType, CancellationToken cancellationToken = default)
    {
        if (EventTypeName.IsValid(eventType))
        {
            if (!runtime.IsEphemeral(eventType))
            {
                throw new ArgumentException(
                    $"'{eventType}' isn't an ephemeral topic, whose events a process can watch: declare it with AddEphemeralTopic, in this process as in the silos.",
                    nameof(eventType));
            }
        }
        else if (!EventTypeName.IsValidPrefix(eventType))
        {
            throw new ArgumentException(
                $"'{eventType}' is neither an event type name, such as 'com.contoso.campaigns.progressed.v1', nor a prefix of them, of whole segments ending with a dot, such as 'com.contoso.campaigns.'.",
                nameof(eventType));
        }

        return Ephemeral.WatchAsync(eventType, cancellationToken);
    }

    private void CheckNotRequest(AgentEvent @event)
    {
        if (runtime.RequestError(@event) is { } error)
        {
            throw new ArgumentException(error, nameof(@event));
        }
    }

    private IEphemeralTransport Ephemeral => runtime.Ephemeral ?? throw new InvalidOperationException(
        "This process has no ephemeral transport, which ephemeral topics' events go through: add one, such as with AddNatsEphemeralTopics.");

    private async ValueTask PublishEphemeralAsync(AgentEvent @event, CancellationToken cancellationToken)
    {
        var transport = Ephemeral;
        if (@event.DeliverAt is not null)
        {
            throw new ArgumentException(
                $"Event '{@event.Id}' from '{@event.Source}' is of an ephemeral topic, '{@event.Type}', whose events go now: it can't have a delivery time.",
                nameof(@event));
        }

        await transport.PublishAsync(transport.Write(@event), cancellationToken);
        runtime.Instruments.EphemeralPublished(@event.Type);
    }

    private async ValueTask DeliverAsync(AgentId receiver, AgentEvent @event, CancellationToken cancellationToken)
    {
        var inbox = grains.GetGrain<IMessagingExtension>(runtime.Resolver.GetGrainId(receiver));

        // Every attempt delivers the same message, with the same identity and sending time, so the inbox accepts it once.
        var message = new InboxMessage { Envelope = EventEnvelopes.ToEnvelope(@event, receiver), SentAt = runtime.Time.GetUtcNow() };
        var delay = FirstRetry;
        var failedCalls = 0;
        while (true)
        {
            DeliveryResult result;
            try
            {
                result = await inbox.DeliverAsync(message, cancellationToken);
            }
            catch (Exception exception) when (exception is not ArgumentException
                && !(exception is OperationCanceledException && cancellationToken.IsCancellationRequested)
                && failedCalls < MaxFailedCalls)
            {
                // The call reached no inbox, or its answer was lost: the same message again is accepted once.
                failedCalls++;
                await Task.Delay(delay, runtime.Time, cancellationToken);
                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, SlowestRetry.Ticks));
                continue;
            }

            switch (result)
            {
                case DeliveryResult.Accepted or DeliveryResult.Duplicate:
                    return;
                case DeliveryResult.Backpressured:
                    runtime.Instruments.Backpressured(receiver.Type);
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
