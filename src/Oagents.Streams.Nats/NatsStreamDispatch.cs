using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using NATS.Client.Core;
using NATS.Client.JetStream;
using Oagents.Runtime;
using Orleans.Durable.Messaging;

namespace Oagents.Streams.Nats;

/// <summary>
/// Hands the stream's events to the dispatchers, in each silo: the silos share the dispatch consumer, and a silo acknowledges an
/// event once a dispatcher's inbox has it, which then sends it to the topic's subscribers through its outbox. So a subscriber
/// that's slow, or away, holds nothing up in the stream; and an event that a silo took and didn't hand over, as when the silo
/// went away, comes again once the stream's AckWait is up, which the dispatcher's inbox recognizes, should it have it already.
/// </summary>
/// <remarks>
/// <para>
/// A message that the cluster can't take goes to the quarantine stream, with why; then the silo acknowledges it, and goes on:
/// one that isn't an event in CloudEvents' protobuf or structured JSON format, one whose subject isn't its type's, an ordered
/// topic's event, which only the cluster's agents publish, in order, and one that the dispatcher's inbox refuses for good.
/// </para>
/// <para>
/// A message comes again only while it can still be dispatched, since each one that comes again holds one of the consumer's
/// pending places until it's acknowledged: so one that the quarantine can't keep, even bare, is terminated, not turned back.
/// </para>
/// </remarks>
internal sealed partial class NatsStreamDispatch(
    NatsStreams streams,
    IGrainFactory grains,
    IAgentIdResolver resolver,
    AgentRuntime runtime,
    ILogger<NatsStreamDispatch> logger) : BackgroundService
{
    /// <summary>The header that says why a message is in the quarantine.</summary>
    public const string ReasonHeader = "Oagents-Quarantine-Reason";

    /// <summary>The header that has a quarantined message's subject in the stream.</summary>
    public const string SubjectHeader = "Oagents-Quarantine-Subject";

    /// <summary>The quarantine's subject for messages that aren't events that Oagents reads.</summary>
    public const string Unreadable = "unreadable";

    /// <summary>The quarantine's subject for events that the cluster doesn't take from the stream.</summary>
    public const string Refused = "refused";

    /// <summary>The quarantine's subject for events that the dispatcher's inbox refused for good.</summary>
    public const string DeadLettered = "dead-lettered";

    private static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan SlowestRetry = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DrainWait = TimeSpan.FromSeconds(10);

    // A reason can quote the value that made an event invalid, which can be long.
    private const int LongestReason = 1_024;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var concurrency = streams.Options.Concurrency;

        // Not disposed: a dispatch that outlives the service, having stopped waiting for it, still releases its slot.
        var slots = new SemaphoreSlim(concurrency);
        var retry = FirstRetry;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var consumer = await streams.GetConsumerAsync(stoppingToken).ConfigureAwait(false);
                var options = new NatsJSConsumeOpts { MaxMsgs = concurrency * 2 };
                await foreach (var message in consumer.ConsumeAsync<ReadOnlyMemory<byte>>(opts: options, cancellationToken: stoppingToken).ConfigureAwait(false))
                {
                    retry = FirstRetry;
                    await slots.WaitAsync(stoppingToken).ConfigureAwait(false);
                    _ = DispatchAsync(message, slots, stoppingToken);
                }

                // The consumer ended, as it does once NATS has answered for a while that it's unavailable.
                ConsumeEnded(logger, streams.Names.Stream, retry);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                // As when NATS is away, or the stream or its consumer is: the silo binds to the consumer again, and goes on.
                ConsumeFailed(logger, exception, streams.Names.Stream, retry);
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

        // The dispatches in hand finish, or their events come again to another silo once their AckWait is up.
        var draining = Stopwatch.StartNew();
        for (var slot = 0; slot < concurrency; slot++)
        {
            var remaining = DrainWait - draining.Elapsed;
            if (remaining <= TimeSpan.Zero || !await slots.WaitAsync(remaining, CancellationToken.None).ConfigureAwait(false))
            {
                break;
            }
        }
    }

    private async Task DispatchAsync(INatsJSMsg<ReadOnlyMemory<byte>> message, SemaphoreSlim slots, CancellationToken cancellationToken)
    {
        try
        {
            if (message.Error is { } unread)
            {
                // NATS.Net keeps neither the headers nor the data of a message whose headers it can't parse: the stream has the data.
                var data = await streams.GetDataAsync(message.Metadata?.Sequence.Stream ?? 0, cancellationToken).ConfigureAwait(false);
                await SetAsideAsync(message, data, original: null, Unreadable, $"its headers can't be read: {unread.Message}", cancellationToken).ConfigureAwait(false);
                return;
            }

            if (!TryRead(message, out var @event, out var kind, out var reason))
            {
                await SetAsideAsync(message, kind, reason, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (runtime.IsOrdered(@event.Type))
            {
                await SetAsideAsync(message, Refused, $"'{@event.Type}' is an ordered topic, whose events only the cluster's agents publish, in order", cancellationToken).ConfigureAwait(false);
                return;
            }

            var dispatcher = StreamAgents.DispatcherOf(@event);
            var inbox = grains.GetGrain<IMessagingExtension>(resolver.GetGrainId(dispatcher));
            DeliveryResult result;
            try
            {
                // The silo's own time, as any sender's: the stream's could be hours old, after an outage, which an inbox would refuse.
                var delivery = new InboxMessage { Envelope = EventEnvelopes.ToEnvelope(@event, dispatcher), SentAt = runtime.Time.GetUtcNow() };
                result = await inbox.DeliverAsync(delivery, cancellationToken).ConfigureAwait(false);
            }
            catch (ArgumentException exception)
            {
                // An event that no inbox admits now never will be.
                await SetAsideAsync(message, Refused, $"no inbox admits it: {exception.Message}", cancellationToken).ConfigureAwait(false);
                return;
            }

            switch (result)
            {
                case DeliveryResult.Accepted or DeliveryResult.Duplicate:
                    await message.AckAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
                    break;
                case DeliveryResult.DeadLettered deadLettered:
                    await SetAsideAsync(message, DeadLettered, $"the dispatcher's inbox dead-lettered it: {deadLettered.Reason}", cancellationToken).ConfigureAwait(false);
                    break;
                case DeliveryResult.Expired or DeliveryResult.HandlerNotFound:
                    await SetAsideAsync(message, DeadLettered, $"the dispatcher's inbox answered {result.GetType().Name}", cancellationToken).ConfigureAwait(false);
                    break;
                default:
                    // A full inbox: the event comes again after a while.
                    await message.NakAsync(delay: DelayOf(message), cancellationToken: cancellationToken).ConfigureAwait(false);
                    break;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The silo stops: the event comes again to another silo once its AckWait is up.
        }
        catch (Exception exception)
        {
            DispatchFailed(logger, exception, message.Subject, message.Metadata?.Sequence.Stream ?? 0);
            await NakAsync(message, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            slots.Release();
        }
    }

    private bool TryRead(
        INatsJSMsg<ReadOnlyMemory<byte>> message,
        [NotNullWhen(true)] out AgentEvent? @event,
        [NotNullWhen(false)] out string? kind,
        [NotNullWhen(false)] out string? reason)
    {
        @event = null;
        kind = Unreadable;

        // Structured JSON unless the message says otherwise, as external producers write it; media types ignore case and parameters.
        var contentType = message.Headers?.TryGetValue(NatsStreams.ContentTypeHeader, out var values) is true ? values.ToString() : null;
        var mediaType = contentType?.Split(';', 2)[0].Trim() is { Length: > 0 } named ? named : AgentEventJsonFormat.MediaType;
        try
        {
            if (mediaType.Equals(AgentEventProtobufFormat.MediaType, StringComparison.OrdinalIgnoreCase))
            {
                @event = AgentEventProtobufFormat.Deserialize(message.Data.Span);
            }
            else if (mediaType.Equals(AgentEventJsonFormat.MediaType, StringComparison.OrdinalIgnoreCase))
            {
                @event = AgentEventJsonFormat.Deserialize(message.Data.Span);
            }
            else
            {
                reason = $"its content type is '{contentType}': an event is in CloudEvents' structured JSON format, '{AgentEventJsonFormat.MediaType}', or protobuf format, '{AgentEventProtobufFormat.MediaType}'";
                return false;
            }
        }
        catch (Exception exception)
        {
            // Reading is the same each time, so a message that fails to read fails again, whatever the exception.
            reason = $"it isn't an event that Oagents reads: {exception.Message}";
            return false;
        }

        if (message.Subject != streams.Names.SubjectOf(@event.Type))
        {
            kind = Refused;
            reason = $"its subject isn't its type's, '{streams.Names.SubjectOf(@event.Type)}'";
            @event = null;
            return false;
        }

        kind = null;
        reason = null;
        return true;
    }

    // The quarantine keeps the message as it was, with why, under its id in the stream, so a message set aside again is kept once;
    // then the stream goes on without it. One that the quarantine refuses for good, as one larger than it takes, it keeps bare,
    // with why alone; and one it refuses even so is terminated, which NATS announces, and a stream with Limits retention keeps.
    private Task SetAsideAsync(INatsJSMsg<ReadOnlyMemory<byte>> message, string kind, string reason, CancellationToken cancellationToken) =>
        SetAsideAsync(message, message.Data, message.Headers, kind, reason, cancellationToken);

    private async Task SetAsideAsync(
        INatsJSMsg<ReadOnlyMemory<byte>> message,
        ReadOnlyMemory<byte> data,
        NatsHeaders? original,
        string kind,
        string reason,
        CancellationToken cancellationToken)
    {
        var sequence = message.Metadata?.Sequence.Stream ?? 0;
        reason = Printable(reason);
        var refusal = await QuarantineAsync(message.Subject, data, original, kind, reason, sequence, cancellationToken).ConfigureAwait(false);
        if (refusal is not null && original is not null)
        {
            refusal = await QuarantineAsync(message.Subject, data, original: null, kind, reason, sequence, cancellationToken).ConfigureAwait(false);
        }

        if (refusal is null)
        {
            Quarantined(logger, message.Subject, sequence, kind, reason);
            await message.AckAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        else
        {
            Terminated(logger, refusal, message.Subject, sequence, kind, reason);
            await message.AckTerminateAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    // Returns why the quarantine refuses the copy for good, or null once it has it; a failure that can pass, as while NATS is
    // away or busy, throws, so the message comes again. Without its original headers, the copy is bare.
    private async Task<Exception?> QuarantineAsync(
        string subject,
        ReadOnlyMemory<byte> data,
        NatsHeaders? original,
        string kind,
        string reason,
        ulong sequence,
        CancellationToken cancellationToken)
    {
        var headers = new NatsHeaders();
        foreach (var (name, values) in original ?? [])
        {
            // NATS acts on its own headers, such as an expected sequence, which the quarantine would check again; and NATS.Net
            // reads headers that it won't write.
            if (!name.StartsWith("Nats-", StringComparison.OrdinalIgnoreCase) && IsWritable(name, values))
            {
                headers[name] = values;
            }
        }

        headers[ReasonHeader] = reason;
        headers[SubjectHeader] = subject;
        try
        {
            await streams.PublishAsync(
                streams.Names.QuarantineStream,
                streams.Names.QuarantinePrefix + kind,
                data,
                headers,
                $"{streams.Names.Stream}:{sequence}",
                cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (Exception exception) when (IsRefusedForGood(exception))
        {
            return exception;
        }
    }

    /// <summary>
    /// Whether a publish failed for good, as it would again: the message is larger than NATS takes, or JetStream refused it for
    /// what it is, or for the stream's settings. Other refusals pass, even a 400, such as an account out of storage, which frees
    /// up as messages age; so do a busy stream (429) and a duplicate still in process (409).
    /// </summary>
    internal static bool IsRefusedForGood(Exception exception) => exception is NatsPayloadTooLargeException or NatsJSApiException
    {
        Error.ErrCode:
            10054 // The message is larger than the stream takes.
            or 10097 // Its headers are larger than JetStream takes.
            or 10060 // Another stream has the subject.
            or 10109, // The stream is sealed.
    };

    // As NATS.Net writes headers: a name of printable ASCII without a colon or a space, and values without line breaks.
    private static bool IsWritable(string name, StringValues values) =>
        name.Length > 0
        && name.All(static character => character is > ' ' and not ':' and < '\u007f')
        && values.All(static value => value is null || value.AsSpan().IndexOfAny('\r', '\n') < 0);

    // A header's value is one line: control characters, such as the line breaks of an invalid value that a reason quotes, are
    // escaped, and a long value is cut.
    private static string Printable(string value)
    {
        var printable = new StringBuilder(Math.Min(value.Length, LongestReason) + 3);
        foreach (var character in value)
        {
            if (printable.Length >= LongestReason)
            {
                printable.Append("...");
                break;
            }

            if (char.IsControl(character))
            {
                printable.Append(CultureInfo.InvariantCulture, $"\\u{(int)character:X4}");
            }
            else
            {
                printable.Append(character);
            }
        }

        return printable.ToString();
    }

    private static async Task NakAsync(INatsJSMsg<ReadOnlyMemory<byte>> message, CancellationToken cancellationToken)
    {
        try
        {
            await message.NakAsync(delay: DelayOf(message), cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is NatsException or OperationCanceledException)
        {
            // The event comes again once its AckWait is up.
        }
    }

    // 1, 2, 4… seconds after each delivery, to at most half a minute.
    private static TimeSpan DelayOf(INatsJSMsg<ReadOnlyMemory<byte>> message)
    {
        var deliveries = (int)Math.Clamp(message.Metadata?.NumDelivered ?? 1, 1, 6);
        return TimeSpan.FromTicks(Math.Min(FirstRetry.Ticks << (deliveries - 1), SlowestRetry.Ticks));
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Consuming stream '{Stream}' failed; consuming again in {Retry}.")]
    private static partial void ConsumeFailed(ILogger logger, Exception exception, string stream, TimeSpan retry);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Consuming stream '{Stream}' ended; consuming again in {Retry}.")]
    private static partial void ConsumeEnded(ILogger logger, string stream, TimeSpan retry);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Dispatching message {Sequence} on '{Subject}' failed; it comes again later.")]
    private static partial void DispatchFailed(ILogger logger, Exception exception, string subject, ulong sequence);

    [LoggerMessage(Level = LogLevel.Error, Message = "Message {Sequence} on '{Subject}' is quarantined as {Kind}: {Reason}.")]
    private static partial void Quarantined(ILogger logger, string subject, ulong sequence, string kind, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "Message {Sequence} on '{Subject}' is terminated, since the quarantine refuses even a bare copy of it, as {Kind}: {Reason}.")]
    private static partial void Terminated(ILogger logger, Exception exception, string subject, ulong sequence, string kind, string reason);
}
