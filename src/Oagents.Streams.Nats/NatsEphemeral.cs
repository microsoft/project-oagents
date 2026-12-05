using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NATS.Client.Core;
using Oagents.Hosting;
using Oagents.Runtime;
using Orleans.Durable.Messaging;

namespace Oagents.Streams.Nats;

/// <summary>
/// Carries ephemeral topics' events on core NATS, which keeps nothing: each on its type's subject, in CloudEvents' structured
/// JSON format, which any language reads, or in protobuf, for an event that JSON can't write, or that's too large as JSON.
/// </summary>
internal sealed class NatsEphemeralTransport(NatsStreams streams, IOptions<OagentsOptions> oagents, OagentsInstruments instruments) : IEphemeralTransport
{
    public EphemeralMessage Write(AgentEvent @event)
    {
        ArgumentNullException.ThrowIfNull(@event);
        try
        {
            return new(@event.Type, AgentEventJsonFormat.Serialize(@event), AgentEventJsonFormat.MediaType);
        }
        catch (JsonException)
        {
            // JSON can't write data that its content type says is JSON, but isn't, or that nests deeper than it reads back.
            return new(@event.Type, AgentEventProtobufFormat.Serialize(@event), AgentEventProtobufFormat.MediaType);
        }
    }

    public async ValueTask PublishAsync(EphemeralMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var subject = streams.Names.EphemeralSubjectOf(message.EventType);
        try
        {
            await streams.PublishCoreAsync(subject, message.Payload, HeadersOf(message.ContentType), cancellationToken).ConfigureAwait(false);
        }
        catch (NatsPayloadTooLargeException) when (message.ContentType == AgentEventJsonFormat.MediaType)
        {
            // JSON writes binary data in base64, a third larger than protobuf does; and what JSON writes, it reads back.
            var protobuf = AgentEventProtobufFormat.Serialize(AgentEventJsonFormat.Deserialize(message.Payload.Span));
            await streams.PublishCoreAsync(subject, protobuf, HeadersOf(AgentEventProtobufFormat.MediaType), cancellationToken).ConfigureAwait(false);
        }
    }

    public async ValueTask<string?> TryPublishAsync(EphemeralMessage message, CancellationToken cancellationToken)
    {
        try
        {
            await PublishAsync(message, cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (NatsPayloadTooLargeException)
        {
            return "too_large";
        }
        catch (Exception exception) when (!(exception is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            // NATS is away, or doesn't take what the process writes, or the connection is closing.
            return "unavailable";
        }
    }

    public async ValueTask<IEventWatch> WatchAsync(string eventType, CancellationToken cancellationToken)
    {
        var options = oagents.Value;
        var subscription = await streams.SubscribeAsync(
            streams.Names.EphemeralSubjectsOf(eventType),
            queueGroup: null,
            confirm: true,
            subject => instruments.EphemeralDropped(OagentsInstruments.WatchStage, "slow", NatsEphemeralMessages.TypeOf(subject, streams.Names, options)),
            cancellationToken).ConfigureAwait(false);
        return new NatsEventWatch(subscription, streams.Names, options, instruments);
    }

    private static NatsHeaders HeadersOf(string contentType) => new() { [NatsStreams.ContentTypeHeader] = contentType };
}

/// <summary>A watch on ephemeral topics' subjects: it yields the events of the topics that the process declares ephemeral.</summary>
internal sealed class NatsEventWatch(CoreSubscription subscription, NatsStreamNames names, OagentsOptions oagents, OagentsInstruments instruments) : IEventWatch
{
    private int _reading;

    public IAsyncEnumerator<AgentEvent> GetAsyncEnumerator(CancellationToken cancellationToken = default) =>
        Interlocked.Exchange(ref _reading, 1) == 0
            ? ReadAsync(cancellationToken).GetAsyncEnumerator(cancellationToken)
            : throw new InvalidOperationException("A watch has one reader, which reads its events once: start a watch for each reader.");

    public ValueTask DisposeAsync() => subscription.DisposeAsync();

    // Reading ends when the subscription does: once the watch is disposed, or the process's connection to NATS is. NATS.Net
    // holds a subscription weakly, so a watch that's never disposed is collected, and unsubscribed; but not while it's read.
    private async IAsyncEnumerable<AgentEvent> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var message in subscription.Messages.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            if (NatsEphemeralMessages.TryRead(message, names, oagents, out var @event, out var reason))
            {
                yield return @event;
            }
            else
            {
                instruments.EphemeralDropped(OagentsInstruments.WatchStage, reason, NatsEphemeralMessages.TypeOf(message.Subject, names, oagents));
            }
        }

        if (subscription.Error is { } error)
        {
            throw new NatsException($"The watch's subscription ended: {error.Message}", error);
        }
    }
}

/// <summary>
/// Delivers ephemeral topics' events to their subscribers, in each silo: the silos share the topics' subjects in a queue
/// group, so each event reaches one, which makes one attempt to deliver it to each subscriber's inbox, as its routing table
/// has them, and tries none again. An inbox that accepts it handles it as any event, retries included.
/// </summary>
/// <remarks>
/// A silo joins the group once it routes with the registry's subscriptions: before then, it would take events from silos
/// that route with them, and deliver them to the subscriptions declared in code only. It takes only the events of topics that
/// it declares ephemeral, on their types' subjects, which a durable or stream topic's events published there aren't.
/// </remarks>
internal sealed partial class NatsEphemeralDispatch(
    NatsStreams streams,
    IGrainFactory grains,
    IAgentIdResolver resolver,
    AgentRuntime runtime,
    IOptions<OagentsOptions> oagents,
    ILogger<NatsEphemeralDispatch> logger) : BackgroundService
{
    private static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan SlowestRetry = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DrainWait = TimeSpan.FromSeconds(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await runtime.Routing.Loaded.WaitAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        var options = oagents.Value;
        var concurrency = streams.Options.Concurrency;

        // Not disposed: a delivery that outlives the service, having stopped waiting for it, still releases its slot, and reads
        // its token. The deliveries in hand when the silo stops have a while to finish before they're abandoned.
        var slots = new SemaphoreSlim(concurrency);
        var abandon = new CancellationTokenSource();
        var retry = FirstRetry;
        while (!stoppingToken.IsCancellationRequested)
        {
            CoreSubscription? subscription = null;
            try
            {
                // Not confirmed: the silo takes whatever comes once it's subscribed, and a SUB that NATS gets without the silo
                // knowing would be a member of the group that takes events for no one.
                subscription = await streams.SubscribeAsync(
                    streams.Names.EphemeralSubjects,
                    NatsStreamNames.Consumer,
                    confirm: false,
                    subject => runtime.Instruments.EphemeralDropped(OagentsInstruments.DispatchStage, "slow", NatsEphemeralMessages.TypeOf(subject, streams.Names, options)),
                    stoppingToken).ConfigureAwait(false);
                retry = FirstRetry;
                await foreach (var message in subscription.Messages.ReadAllAsync(stoppingToken).ConfigureAwait(false))
                {
                    if (!NatsEphemeralMessages.TryRead(message, streams.Names, options, out var @event, out var reason))
                    {
                        runtime.Instruments.EphemeralDropped(OagentsInstruments.DispatchStage, reason, NatsEphemeralMessages.TypeOf(message.Subject, streams.Names, options));
                        continue;
                    }

                    var receivers = runtime.Routing.Current.Resolve(@event.Type, @event.Subject, @event.TenantId);
                    for (var index = 0; index < receivers.Count; index++)
                    {
                        try
                        {
                            await slots.WaitAsync(stoppingToken).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                        {
                            // The silo stops: the event's other subscribers go without it.
                            runtime.Instruments.EphemeralDropped(OagentsInstruments.DispatchStage, "stopped", @event.Type, receivers.Count - index);
                            throw;
                        }

                        _ = DeliverAsync(receivers[index], @event, slots, abandon.Token);
                    }
                }

                // The subscription ended, as when the connection to NATS closed.
                SubscriptionEnded(logger, subscription.Error, streams.Names.EphemeralSubjects, retry);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                // As when NATS is away: the silo subscribes again, and goes on.
                SubscribeFailed(logger, exception, streams.Names.EphemeralSubjects, retry);
            }
            finally
            {
                if (subscription is not null)
                {
                    await subscription.DisposeAsync().ConfigureAwait(false);

                    // What the subscription held when the silo stopped goes nowhere, as in a silo that went away.
                    while (stoppingToken.IsCancellationRequested && subscription.Messages.TryRead(out var left))
                    {
                        runtime.Instruments.EphemeralDropped(OagentsInstruments.DispatchStage, "stopped", NatsEphemeralMessages.TypeOf(left.Subject, streams.Names, options));
                    }
                }
            }

            try
            {
                await Task.Delay(retry, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            retry = TimeSpan.FromTicks(Math.Min(retry.Ticks * 2, SlowestRetry.Ticks));
        }

        // The deliveries in hand finish, or are abandoned, as in a silo that went away.
        var draining = System.Diagnostics.Stopwatch.StartNew();
        for (var slot = 0; slot < concurrency; slot++)
        {
            var remaining = DrainWait - draining.Elapsed;
            if (remaining <= TimeSpan.Zero || !await slots.WaitAsync(remaining, CancellationToken.None).ConfigureAwait(false))
            {
                break;
            }
        }

        await abandon.CancelAsync().ConfigureAwait(false);
    }

    // One attempt: a full inbox, a refusal and a failed call drop the event for that subscriber. A call that failed may have
    // reached the inbox, which then handles the event.
    private async Task DeliverAsync(AgentId receiver, AgentEvent @event, SemaphoreSlim slots, CancellationToken cancellationToken)
    {
        try
        {
            var inbox = grains.GetGrain<IMessagingExtension>(resolver.GetGrainId(receiver));

            // The silo's own time, as any sender's.
            var delivery = new InboxMessage { Envelope = EventEnvelopes.ToEnvelope(@event, receiver), SentAt = runtime.Time.GetUtcNow() };
            var result = await inbox.DeliverAsync(delivery, cancellationToken).ConfigureAwait(false);
            switch (result)
            {
                case DeliveryResult.Accepted or DeliveryResult.Duplicate:
                    break;
                case DeliveryResult.Backpressured:
                    runtime.Instruments.EphemeralDropped(OagentsInstruments.DispatchStage, "backpressured", @event.Type);
                    break;
                default:
                    runtime.Instruments.EphemeralDropped(OagentsInstruments.DispatchStage, "rejected", @event.Type);
                    Rejected(logger, @event.Id, @event.Source, receiver, result.GetType().Name);
                    break;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Abandoned as the silo stopped: it may have arrived.
            runtime.Instruments.EphemeralDropped(OagentsInstruments.DispatchStage, "stopped", @event.Type);
        }
        catch (Exception exception)
        {
            runtime.Instruments.EphemeralDropped(OagentsInstruments.DispatchStage, "failed", @event.Type);
            DeliveryFailed(logger, exception, @event.Id, @event.Source, receiver);
        }
        finally
        {
            slots.Release();
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Subscribing to '{Subjects}' failed; subscribing again in {Retry}.")]
    private static partial void SubscribeFailed(ILogger logger, Exception exception, string subjects, TimeSpan retry);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The subscription to '{Subjects}' ended; subscribing again in {Retry}.")]
    private static partial void SubscriptionEnded(ILogger logger, Exception? exception, string subjects, TimeSpan retry);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Ephemeral event '{EventId}' from '{Source}' didn't reach '{Receiver}', whose inbox answered {Result}.")]
    private static partial void Rejected(ILogger logger, string eventId, string source, AgentId receiver, string result);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Ephemeral event '{EventId}' from '{Source}' may not have reached '{Receiver}': the call failed.")]
    private static partial void DeliveryFailed(ILogger logger, Exception exception, string eventId, string source, AgentId receiver);
}

/// <summary>Reads ephemeral topics' events from core NATS's messages.</summary>
internal static class NatsEphemeralMessages
{
    /// <summary>
    /// Reads an event of an ephemeral topic: one that Oagents reads, on its type's subject, of a type that the process declares
    /// ephemeral. Others, such as a durable topic's event published there, aren't taken.
    /// </summary>
    /// <returns>Whether the message has one; if it hasn't, <paramref name="reason"/> says why, as a metric reports it.</returns>
    public static bool TryRead(
        NatsMsg<ReadOnlyMemory<byte>> message,
        NatsStreamNames names,
        OagentsOptions oagents,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out AgentEvent? @event,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out string? reason)
    {
        if (!NatsStreams.TryDecode(message.Headers, message.Data.Span, out @event, out _))
        {
            reason = "unreadable";
            return false;
        }

        if (message.Subject != names.EphemeralSubjectOf(@event.Type) || !oagents.IsEphemeral(@event.Type))
        {
            @event = null;
            reason = "refused";
            return false;
        }

        reason = null;
        return true;
    }

    /// <summary>The ephemeral topic of a subject, if the process declares it: what else is there could be anything.</summary>
    public static string? TypeOf(string subject, NatsStreamNames names, OagentsOptions oagents) =>
        subject.StartsWith(names.EphemeralPrefix, StringComparison.Ordinal) && subject[names.EphemeralPrefix.Length..] is var type && oagents.IsEphemeral(type)
            ? type
            : null;
}
