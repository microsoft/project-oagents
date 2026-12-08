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
        return PublishEventAsync(@event, created: false, cancellationToken);
    }

    public ValueTask PublishAsync<TEvent>(TEvent @event, string subject, CancellationToken cancellationToken = default)
        where TEvent : notnull
    {
        ArgumentException.ThrowIfNullOrEmpty(subject);
        var envelope = runtime.CreateEvent(@event, runtime.ClientSource, subject);
        CheckNotRequest(envelope);
        return PublishEventAsync(envelope, created: true, cancellationToken);
    }

    public ValueTask SendAsync(AgentId target, AgentEvent @event, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(@event);
        CheckNotRequest(@event);
        return SendEventAsync(target, @event, created: false, cancellationToken);
    }

    public ValueTask SendAsync<TEvent>(AgentId target, TEvent @event, CancellationToken cancellationToken = default)
        where TEvent : notnull
    {
        var envelope = runtime.CreateEvent(@event, runtime.ClientSource, subject: null);
        CheckNotRequest(envelope);
        return SendEventAsync(target, envelope, created: true, cancellationToken);
    }

    public async ValueTask<TResponse> AskAsync<TRequest, TResponse>(AgentId target, TRequest request, CancellationToken cancellationToken = default)
        where TRequest : notnull
    {
        ArgumentNullException.ThrowIfNull(request);
        var requestType = runtime.Requests.Get<TRequest, TResponse>();
        var asked = runtime.CreateEvent(request, runtime.ClientSource, subject: null);
        using var span = OagentsActivities.StartAsk(asked, asker: null, target);
        try
        {
            asked = runtime.Interception.Asking(OagentsActivities.Stamp(asked, span), sender: null, target, cause: null, runtime.Interception.Logger);
            var response = await Asks.AskAsync(grains, runtime, target, asked, requestType, cancellationToken);
            OagentsActivities.Asked(span, exception: null);
            return response;
        }
        catch (Exception exception)
        {
            OagentsActivities.Asked(span, exception);
            throw;
        }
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

    // In async methods, so that their spans are current only for what they call. An event that the runtime created from a
    // payload carries the span that publishes or sends it, or else the caller's, as its creation context.
    private async ValueTask PublishEventAsync(AgentEvent @event, bool created, CancellationToken cancellationToken)
    {
        using var span = OagentsActivities.StartProducer(OagentsActivities.Publish, @event, sender: null, receiver: null, created);
        try
        {
            if (created)
            {
                @event = OagentsActivities.Stamp(@event, span);
            }

            if (runtime.Interception.Outgoing(AgentOperations.Publish, @event, sender: null, receiver: null, cause: null, runtime.Interception.Logger) is not { } intercepted)
            {
                OagentsActivities.Ended(span, "dropped");
                return;
            }

            @event = intercepted;
            if (runtime.IsEphemeral(@event.Type))
            {
                await PublishEphemeralAsync(@event, cancellationToken);
            }
            else if (runtime.IsStream(@event.Type))
            {
                await (runtime.Stream ?? throw new InvalidOperationException(
                    $"Event type '{@event.Type}' is a stream topic, but this process has no stream transport to publish it: add one, such as with AddNatsStreams."))
                    .PublishAsync(@event, cancellationToken);
            }
            else
            {
                var receivers = runtime.Routing.Current.Resolve(@event.Type, @event.Subject, @event.TenantId);
                if (receivers.Count == 1)
                {
                    await DeliverAsync(receivers[0], @event, cancellationToken);
                }
                else if (receivers.Count > 1)
                {
                    var delivered = @event;
                    await Task.WhenAll(receivers.Select(receiver => DeliverAsync(receiver, delivered, cancellationToken).AsTask()));
                }
            }
        }
        catch (Exception exception)
        {
            OagentsActivities.Failed(span, exception);
            throw;
        }

        runtime.Instruments.Published(agentType: null, @event.Type, OagentsActivities.Publish);
    }

    private async ValueTask SendEventAsync(AgentId target, AgentEvent @event, bool created, CancellationToken cancellationToken)
    {
        using var span = OagentsActivities.StartProducer(OagentsActivities.Send, @event, sender: null, target, created);
        try
        {
            if (created)
            {
                @event = OagentsActivities.Stamp(@event, span);
            }

            if (runtime.Interception.Outgoing(AgentOperations.Send, @event, sender: null, target, cause: null, runtime.Interception.Logger) is not { } intercepted)
            {
                OagentsActivities.Ended(span, "dropped");
                return;
            }

            @event = intercepted;
            await DeliverAsync(target, @event, cancellationToken);
        }
        catch (Exception exception)
        {
            OagentsActivities.Failed(span, exception);
            throw;
        }

        runtime.Instruments.Published(agentType: null, @event.Type, OagentsActivities.Send);
    }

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
