using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.Extensions.Options;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using Oagents.Hosting;

namespace Oagents.Streams.Nats;

/// <summary>A process's connection to NATS JetStream, through which it publishes, and the silos consume, a cluster's streams.</summary>
internal sealed class NatsStreams : IAsyncDisposable
{
    /// <summary>The header that says how an event is written: CloudEvents' protobuf or structured JSON format.</summary>
    public const string ContentTypeHeader = "Content-Type";

    // JetStream's refusal of a stream that would have some of another stream's subjects.
    private const int SubjectsOverlap = 10065;

    // How long a subscription whose confirmation failed waits for NATS to answer again, before it's disposed anyway.
    private static readonly TimeSpan OrphanPatience = TimeSpan.FromMinutes(5);

    private readonly NatsConnection _connection;

    // NATS' URL as messages give it, without credentials, which a URL can carry, as Aspire's connection strings do.
    private readonly string _url;

    // Ends the work that the connection's disposal outlives, such as disposing a subscription once NATS answers again.
    private readonly CancellationTokenSource _disposing = new();

    // A publish's requests, which PublishAsync's own timeout bounds.
    private readonly NatsJSContext _publishing;

    // What each core subscription hears of the messages that NATS.Net drops for it, which the connection reports for them all:
    // held weakly, as NATS.Net holds subscriptions, so one that's never disposed is still collected.
    private readonly ConditionalWeakTable<object, Action<string>> _dropped = [];

    public NatsStreams(IOptions<NatsStreamOptions> options, IOptions<OagentsOptions> oagents)
    {
        Options = options.Value;
        _url = Redact(Options.Url);
        Names = NatsStreamNames.For(oagents.Value.ClusterName);
        _connection = new NatsConnection(NatsOpts.Default with { Url = Options.Url, Name = $"oagents-{oagents.Value.ClusterName}" });
        _connection.MessageDropped += OnMessageDroppedAsync;
        JetStream = new NatsJSContext(_connection);

        // NATS.Net gives up on a request that gets no answer after a timeout of its own, and reports a publish that it gave up
        // on as it would one to a subject that no stream has: a publish's requests wait longer, for PublishAsync's timeout to
        // come first, whichever it waits on. The other requests keep NATS.Net's, so the dispatch loop tries again soon.
        var requestTimeout = Options.PublishTimeout + TimeSpan.FromSeconds(1);
        _publishing = new NatsJSContext(_connection, new NatsJSOpts(_connection.Opts, requestTimeout: requestTimeout > _connection.Opts.RequestTimeout ? requestTimeout : _connection.Opts.RequestTimeout));
    }

    public NatsStreamOptions Options { get; }

    public NatsStreamNames Names { get; }

    public NatsJSContext JetStream { get; }

    /// <summary>
    /// Reads an event from a message: in CloudEvents' structured JSON format unless its content type says protobuf, as
    /// producers outside the cluster write it. Media types ignore case and parameters.
    /// </summary>
    /// <returns>Whether the message is an event that Oagents reads; if it isn't, <paramref name="reason"/> says why.</returns>
    public static bool TryDecode(
        NatsHeaders? headers,
        ReadOnlySpan<byte> data,
        [NotNullWhen(true)] out AgentEvent? @event,
        [NotNullWhen(false)] out string? reason)
    {
        @event = null;
        var contentType = headers?.TryGetValue(ContentTypeHeader, out var values) is true ? values.ToString() : null;
        var mediaType = contentType?.Split(';', 2)[0].Trim() is { Length: > 0 } named ? named : AgentEventJsonFormat.MediaType;
        try
        {
            if (mediaType.Equals(AgentEventProtobufFormat.MediaType, StringComparison.OrdinalIgnoreCase))
            {
                @event = AgentEventProtobufFormat.Deserialize(data);
            }
            else if (mediaType.Equals(AgentEventJsonFormat.MediaType, StringComparison.OrdinalIgnoreCase))
            {
                @event = AgentEventJsonFormat.Deserialize(data);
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

        reason = null;
        return true;
    }

    /// <summary>Gets the state of the process's connection to NATS.</summary>
    public NatsConnectionState ConnectionState => _connection.ConnectionState;

    /// <summary>
    /// Publishes to a stream, and returns once the stream has the message. A message that the stream already has, published
    /// again with its id within the stream's duplicate window, counts as published.
    /// </summary>
    /// <exception cref="NatsJSApiException">The stream refused the message, such as one larger than it allows.</exception>
    /// <exception cref="NatsJSException">No stream has the subject, and this process doesn't provision it.</exception>
    /// <exception cref="InvalidOperationException">This process provisions the stream, which another stream keeps from being created, having some of its subjects.</exception>
    /// <exception cref="NatsException">NATS is away: the connection to it is lost, for now.</exception>
    /// <exception cref="TimeoutException">NATS didn't take the message within <see cref="NatsStreamOptions.PublishTimeout"/>.</exception>
    public async ValueTask PublishAsync(string stream, string subject, ReadOnlyMemory<byte> payload, NatsHeaders headers, string id, CancellationToken cancellationToken)
    {
        var ack = await BoundAsync(
            AttemptAsync,
            () => $"NATS at {_url} didn't take a message for '{subject}' within {Options.PublishTimeout}: it may have it later, and publishing it again keeps it once.",
            cancellationToken).ConfigureAwait(false);

        // A duplicate is a success, which NATS.Net's own checks count as a failure.
        if (ack.Error is { } error)
        {
            throw new NatsJSApiException(error);
        }

        async ValueTask<PubAckResponse> AttemptAsync(CancellationToken cancellationToken)
        {
            try
            {
                return await PublishOnceAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (NatsJSPublishNoResponseException) when (Options.Provision)
            {
                // No stream has the subject yet: whichever silo or client publishes first creates the cluster's streams.
                if (stream == Names.TapStream)
                {
                    await EnsureStreamAsync(_publishing, TapStream(), cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await EnsureStreamsAsync(_publishing, cancellationToken).ConfigureAwait(false);
                }

                return await PublishOnceAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        ValueTask<PubAckResponse> PublishOnceAsync(CancellationToken cancellationToken) =>
            _publishing.PublishAsync(
                subject,
                payload,
                opts: new NatsJSPubOpts { MsgId = id, ExpectedStream = stream },
                headers: Copy(headers),
                cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Publishes to core NATS, which keeps nothing, and returns once NATS.Net has taken the message to send: not once NATS has it,
    /// nor anyone else.
    /// </summary>
    /// <exception cref="NatsPayloadTooLargeException">The message is larger than NATS takes.</exception>
    /// <exception cref="NatsException">NATS is away: the connection to it is lost, for now.</exception>
    /// <exception cref="TimeoutException">NATS.Net couldn't take the message within <see cref="NatsStreamOptions.PublishTimeout"/>, as while NATS doesn't read what the process writes.</exception>
    public async ValueTask PublishCoreAsync(string subject, ReadOnlyMemory<byte> payload, NatsHeaders headers, CancellationToken cancellationToken) =>
        await BoundAsync(
            async token =>
            {
                await _connection.PublishAsync(subject, payload, Copy(headers), cancellationToken: token).ConfigureAwait(false);
                return true;
            },
            () => $"NATS at {_url} didn't take a message for '{subject}' within {Options.PublishTimeout}, as while it doesn't read what this process writes.",
            cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Subscribes to core NATS's subjects, and, if it's to confirm, returns once NATS has the subscription: so it gets what's
    /// published from then on, best effort, until it's disposed. NATS.Net subscribes again after reconnecting, and a
    /// subscription that reads too slowly loses the newest messages, which <paramref name="dropped"/> hears about.
    /// </summary>
    /// <param name="subject">The subject, which can be a wildcard.</param>
    /// <param name="queueGroup">The queue group, whose members share the messages, or <see langword="null"/> to get every one.</param>
    /// <param name="confirm">
    /// Whether to wait for NATS to have the subscription, as a watch does, for the caller to act once it's subscribed.
    /// </param>
    /// <param name="dropped">Called with the subject of each message that NATS.Net dropped for this subscription, which read too slowly.</param>
    /// <param name="cancellationToken">Stops subscribing.</param>
    /// <exception cref="NatsException">NATS is away: the connection to it is lost, for now.</exception>
    /// <exception cref="TimeoutException">NATS didn't answer within <see cref="NatsStreamOptions.PublishTimeout"/>.</exception>
    public async ValueTask<CoreSubscription> SubscribeAsync(string subject, string? queueGroup, bool confirm, Action<string> dropped, CancellationToken cancellationToken)
    {
        FailIfAway();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Options.PublishTimeout);
        INatsSub<ReadOnlyMemory<byte>>? sub = null;
        try
        {
            // NATS.Net ends a subscription when the token that it's given is cancelled, writing its UNSUB then, once, though NATS
            // may not read it. So the subscription has a token of its own, which is disposed, never cancelled, once the SUB is
            // written: it lives until it's disposed, and only its disposal unsubscribes it. A subscription that NATS.Net gives
            // up on writing, it disposes: subscribing again subscribes once.
            using (var subscribing = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token))
            {
                sub = await RetryAsync(token => _connection.SubscribeCoreAsync<ReadOnlyMemory<byte>>(subject, queueGroup, cancellationToken: token), subscribing.Token).ConfigureAwait(false);
            }

            _dropped.AddOrUpdate(sub, dropped);

            // NATS takes a connection's commands in order, so once it answers a ping, it has the subscription. A ping that
            // NATS.Net gives up on writing, it forgets, so only the ping goes again; and NATS.Net waits for a PONG whatever the
            // token says, which the wait bounds.
            if (confirm)
            {
                await RetryAsync(PingAsync, timeout.Token).ConfigureAwait(false);
            }

            var subscription = sub;
            return new CoreSubscription(subscription, () => _dropped.Remove(subscription));
        }
        catch (Exception exception)
        {
            if (sub is not null)
            {
                _dropped.Remove(sub);
                DisposeOnceAnswered(sub);
            }

            if (Bounded(exception, timeout, cancellationToken, () => $"NATS at {_url} didn't take a subscription to '{subject}' within {Options.PublishTimeout}.") is { } bounded)
            {
                throw bounded;
            }

            throw;
        }
    }

    /// <summary>
    /// Gets the dispatch consumer: creating the streams and the consumer first, when they're missing and the silos provision
    /// them. Ones that exist keep their settings, whatever manages them.
    /// </summary>
    /// <exception cref="NatsJSApiException">The stream or the consumer is missing, and the silos don't provision them.</exception>
    /// <exception cref="InvalidOperationException">
    /// The quarantine is missing, and the silos don't provision it; or a stream that they provision is missing, and another
    /// stream keeps it from being created, having some of its subjects.
    /// </exception>
    public async ValueTask<INatsJSConsumer> GetConsumerAsync(CancellationToken cancellationToken)
    {
        if (Options.Provision)
        {
            await EnsureStreamsAsync(JetStream, cancellationToken).ConfigureAwait(false);
            await EnsureConsumerAsync(cancellationToken).ConfigureAwait(false);
        }

        var consumer = await JetStream.GetConsumerAsync(Names.Stream, NatsStreamNames.Consumer, cancellationToken).ConfigureAwait(false);
        if (!Options.Provision)
        {
            // Without its quarantine, a silo couldn't set aside what the cluster can't take, which would then come again for good.
            try
            {
                await JetStream.GetStreamAsync(Names.QuarantineStream, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (NatsJSApiException exception) when (exception.Error.Code == 404)
            {
                var holder = await OtherStreamWithAsync(Names.QuarantineStream, Names.QuarantineSubjects, cancellationToken).ConfigureAwait(false);
                throw new InvalidOperationException(
                    $"Stream '{Names.Stream}' has no quarantine stream, '{Names.QuarantineStream}', with subjects '{Names.QuarantineSubjects}', and NatsStreamOptions.Provision is off: create it, as with NACK, or turn Provision on."
                    + (holder is null ? string.Empty : $" {Held(Names.QuarantineStream, Names.QuarantineSubjects, holder)}"),
                    exception);
            }
        }

        return consumer;
    }

    /// <summary>Gets the data of the message at a sequence in the cluster's stream, as the stream has it.</summary>
    public async ValueTask<ReadOnlyMemory<byte>> GetDataAsync(ulong sequence, CancellationToken cancellationToken)
    {
        var stream = await JetStream.GetStreamAsync(Names.Stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        var stored = await stream.GetAsync(new StreamMsgGetRequest { Seq = sequence }, cancellationToken).ConfigureAwait(false);
        return stored.Message.Data;
    }

    // NATS.Net waits for room to write a command, as while NATS doesn't read what the process writes, for a timeout of its own,
    // then gives up, having written nothing: the operation tries again, until its own token says to stop.
    private static async ValueTask<T> RetryAsync<T>(Func<CancellationToken, ValueTask<T>> operation, CancellationToken cancellationToken)
    {
        while (true)
        {
            try
            {
                return await operation(cancellationToken).ConfigureAwait(false);
            }
            catch (NatsTimeoutException) when (!cancellationToken.IsCancellationRequested)
            {
            }
        }
    }

    /// <summary>
    /// Gets a URL, or a comma-separated list of them, with each one's credentials, a user and password or a token, as
    /// <c>***</c>.
    /// </summary>
    internal static string Redact(string url) => string.Join(',', url.Split(',').Select(static server =>
    {
        var host = server.IndexOf("://", StringComparison.Ordinal) is var scheme and >= 0 ? scheme + 3 : 0;
        var end = server.IndexOf('/', host) is var path and >= 0 ? path : server.Length;
        var at = server.LastIndexOf('@', end - 1, end - host);
        return at < 0 ? server : string.Concat(server.AsSpan(0, host), "***", server.AsSpan(at));
    }));

    // Fails at once while NATS is away, and otherwise bounds an operation, whichever request it waits on, by PublishTimeout.
    private async ValueTask<T> BoundAsync<T>(Func<CancellationToken, ValueTask<T>> operation, Func<string> timedOut, CancellationToken cancellationToken)
    {
        FailIfAway();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Options.PublishTimeout);
        try
        {
            return await RetryAsync(operation, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (Bounded(exception, timeout, cancellationToken, timedOut) is { } bounded)
        {
            throw bounded;
        }
    }

    // NATS.Net would hold an operation until it reconnects, and each retry of the caller's, as an outbox's, would add another,
    // with its message: one that fails at once leaves the caller to try again later.
    private void FailIfAway()
    {
        if (ConnectionState is NatsConnectionState.Reconnecting or NatsConnectionState.Failed)
        {
            throw new NatsException($"NATS at {_url} is away: the connection to it is lost, for now.");
        }
    }

    // What an operation that PublishTimeout bounds throws instead of its own exception: a TimeoutException once that's up, and a
    // NatsException for a cancellation that neither the caller nor the timeout made, as when the connection is lost meanwhile.
    private Exception? Bounded(Exception exception, CancellationTokenSource timeout, CancellationToken cancellationToken, Func<string> timedOut)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        if ((exception is OperationCanceledException or NatsTimeoutException) && timeout.IsCancellationRequested)
        {
            return new TimeoutException(timedOut(), exception);
        }

        return exception is OperationCanceledException
            ? new NatsException($"The connection to NATS at {_url} was lost meanwhile.", exception)
            : null;
    }

    // NATS.Net's ping waits for its PONG whatever the token says: the wait stops when the token does, and a PONG that comes
    // later, or a cancellation, finds nobody waiting.
    private async ValueTask<TimeSpan> PingAsync(CancellationToken cancellationToken)
    {
        var ping = _connection.PingAsync(cancellationToken).AsTask();
        try
        {
            return await ping.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch when (!ping.IsCompleted)
        {
            _ = ping.ContinueWith(static task => task.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
    }

    // Each attempt has headers of its own: NATS.Net adds to them, and makes them read-only once it has sent them.
    private static NatsHeaders Copy(NatsHeaders headers)
    {
        var copy = new NatsHeaders();
        foreach (var (name, value) in headers)
        {
            copy[name] = value;
        }

        return copy;
    }

    private ValueTask OnMessageDroppedAsync(object? sender, NatsMessageDroppedEventArgs args)
    {
        if (_dropped.TryGetValue(args.Subscription, out var dropped))
        {
            dropped(args.Subject);
        }

        return ValueTask.CompletedTask;
    }

    // NATS may still apply a subscription whose confirmation failed, as when it stopped reading just after the SUB; and NATS.Net
    // writes a subscription's UNSUB once, or not at all while NATS doesn't read. So the subscription is disposed once NATS
    // answers again, or reconnects, which subscribes it again, for NATS to get the UNSUB; and anyway after a while.
    private void DisposeOnceAnswered(INatsSub<ReadOnlyMemory<byte>> subscription) =>
        _ = Task.Run(async () =>
        {
            try
            {
                using var patience = CancellationTokenSource.CreateLinkedTokenSource(_disposing.Token);
                patience.CancelAfter(OrphanPatience);
                await RetryAsync(PingAsync, patience.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // NATS didn't answer in time, or the connection is closing: the subscription goes anyway.
            }

            try
            {
                await subscription.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Unsubscribing writes to NATS, which can fail: the subscription ends anyway.
            }
        });

    // NATS.Net closes the socket, then unsubscribes, which fails while it still holds what NATS didn't read, as after a stall:
    // the connection is closed either way, and failing would keep the process's other services from stopping.
    public async ValueTask DisposeAsync()
    {
        await _disposing.CancelAsync().ConfigureAwait(false);
        try
        {
            await _connection.DisposeAsync().ConfigureAwait(false);
        }
        catch (NatsException)
        {
        }
    }

    // Limits retention, so the stream keeps its events for readers other than the dispatch consumer, such as other languages.
    private StreamConfig Stream(string name, string subjects) => new(name, [subjects])
    {
        Retention = StreamConfigRetention.Limits,
        Storage = StreamConfigStorage.File,
        MaxAge = Options.MaxAge,
        DuplicateWindow = Options.DuplicateWindow,
        NumReplicas = Options.Replicas,
    };

    // The journal tap keeps its events for as long as its readers need them, which can be longer than the stream's.
    private StreamConfig TapStream() => Stream(Names.TapStream, Names.TapSubjects) with { MaxAge = Options.JournalTapMaxAge };

    private async ValueTask EnsureStreamsAsync(NatsJSContext jetStream, CancellationToken cancellationToken)
    {
        await EnsureStreamAsync(jetStream, Stream(Names.Stream, Names.Subjects), cancellationToken).ConfigureAwait(false);
        await EnsureStreamAsync(jetStream, Stream(Names.QuarantineStream, Names.QuarantineSubjects), cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask EnsureStreamAsync(NatsJSContext jetStream, StreamConfig config, CancellationToken cancellationToken)
    {
        try
        {
            await jetStream.GetStreamAsync(config.Name!, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (NatsJSApiException exception) when (exception.Error.Code == 404)
        {
            try
            {
                await jetStream.CreateStreamAsync(config, cancellationToken).ConfigureAwait(false);
            }
            catch (NatsJSApiException created) when (created.Error.Code == 400)
            {
                // Another silo created it meanwhile; or another stream has some of its subjects, which would refuse it for good.
                if (!await ExistsAsync(config.Name!).ConfigureAwait(false))
                {
                    if (created.Error.ErrCode == SubjectsOverlap
                        && config.Subjects!.First() is var subjects
                        && await OtherStreamWithAsync(config.Name!, subjects, cancellationToken).ConfigureAwait(false) is { } holder)
                    {
                        throw new InvalidOperationException(Held(config.Name!, subjects, holder), created);
                    }

                    throw;
                }
            }
        }

        async ValueTask<bool> ExistsAsync(string name)
        {
            try
            {
                await jetStream.GetStreamAsync(name, cancellationToken: cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (NatsJSApiException exception) when (exception.Error.Code == 404)
            {
                return false;
            }
        }
    }

    private static string Held(string stream, string subjects, string holder) =>
        $"Stream '{holder}' has some of the subjects of stream '{stream}', '{subjects}', which JetStream doesn't share between streams, so '{stream}' can't be created: delete '{holder}', or take those subjects from it, once nothing needs what it has.";

    // JetStream finds the streams whose subjects overlap the ones given, whether wider or narrower. The lookup only explains
    // a refusal: one that fails, as for a NATS user that can't list streams, leaves the refusal as it was.
    private async ValueTask<string?> OtherStreamWithAsync(string stream, string subjects, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var name in JetStream.ListStreamNamesAsync(subjects, cancellationToken).ConfigureAwait(false))
            {
                if (name != stream)
                {
                    return name;
                }
            }
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
        }

        return null;
    }

    // Every silo pulls from one durable consumer, which shares the events among them, and delivers an event again only once its
    // silo hasn't acknowledged it for AckWait: no limit on deliveries, since a silo acknowledges an event once a dispatcher has it.
    private async ValueTask EnsureConsumerAsync(CancellationToken cancellationToken)
    {
        var config = new ConsumerConfig(NatsStreamNames.Consumer)
        {
            DurableName = NatsStreamNames.Consumer,
            AckPolicy = ConsumerConfigAckPolicy.Explicit,
            AckWait = Options.AckWait,
            MaxAckPending = Options.MaxAckPending,
            MaxDeliver = -1,
            DeliverPolicy = ConsumerConfigDeliverPolicy.All,
            FilterSubject = Names.Subjects,
        };
        try
        {
            await JetStream.GetConsumerAsync(Names.Stream, NatsStreamNames.Consumer, cancellationToken).ConfigureAwait(false);
        }
        catch (NatsJSApiException exception) when (exception.Error.Code == 404)
        {
            // Should another silo create it meanwhile, this can fail: the silo finds it when it binds again.
            await JetStream.CreateConsumerAsync(Names.Stream, config, cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>A subscription to core NATS's subjects, from <see cref="NatsStreams.SubscribeAsync"/>: dispose it to end it.</summary>
internal sealed class CoreSubscription(INatsSub<ReadOnlyMemory<byte>> subscription, Action unregister) : IAsyncDisposable
{
    private int _disposed;

    /// <summary>Gets the messages, which end when the subscription does.</summary>
    public ChannelReader<NatsMsg<ReadOnlyMemory<byte>>> Messages => subscription.Msgs;

    /// <summary>Gets why the subscription ended, if it ended with an error rather than being disposed.</summary>
    public Exception? Error => subscription is NatsSubBase { EndReason: NatsSubEndReason.Exception, Exception: { } exception } ? exception : null;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        unregister();
        try
        {
            await subscription.DisposeAsync().ConfigureAwait(false);
        }
        catch (NatsException)
        {
            // Unsubscribing writes to NATS, which can fail, as while NATS doesn't read: the subscription ends anyway.
        }
    }
}
