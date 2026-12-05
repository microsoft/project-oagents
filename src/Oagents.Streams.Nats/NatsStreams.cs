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

    private readonly NatsConnection _connection;

    // A publish's requests, which PublishAsync's own timeout bounds.
    private readonly NatsJSContext _publishing;

    public NatsStreams(IOptions<NatsStreamOptions> options, IOptions<OagentsOptions> oagents)
    {
        Options = options.Value;
        Names = NatsStreamNames.For(oagents.Value.ClusterName);
        _connection = new NatsConnection(NatsOpts.Default with { Url = Options.Url, Name = $"oagents-{oagents.Value.ClusterName}" });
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
        // NATS.Net would hold a publish until it reconnects, and each retry of the caller's, as an outbox's, would add another,
        // with its message: one that fails at once leaves the caller to try again later.
        if (ConnectionState is NatsConnectionState.Reconnecting or NatsConnectionState.Failed)
        {
            throw new NatsException($"NATS at {Options.Url} is away: the connection to it is lost, for now.");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Options.PublishTimeout);
        PubAckResponse ack;
        try
        {
            while (true)
            {
                try
                {
                    ack = await AttemptAsync(timeout.Token).ConfigureAwait(false);
                    break;
                }
                catch (NatsTimeoutException) when (!timeout.IsCancellationRequested)
                {
                    // NATS.Net waits for room to write a request, as while NATS doesn't read what the process writes, for a
                    // timeout of its own, then gives up, having written nothing: the publish tries again, until its own timeout.
                }
            }
        }
        catch (Exception exception) when ((exception is OperationCanceledException or NatsTimeoutException) && timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"NATS at {Options.Url} didn't take a message for '{subject}' within {Options.PublishTimeout}: it may have it later, and publishing it again keeps it once.");
        }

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

        // Each attempt has headers of its own: NATS.Net adds to them, and makes them read-only once it has sent them.
        ValueTask<PubAckResponse> PublishOnceAsync(CancellationToken cancellationToken)
        {
            var attempt = new NatsHeaders();
            foreach (var (name, value) in headers)
            {
                attempt[name] = value;
            }

            return _publishing.PublishAsync(
                subject,
                payload,
                opts: new NatsJSPubOpts { MsgId = id, ExpectedStream = stream },
                headers: attempt,
                cancellationToken: cancellationToken);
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

    // NATS.Net closes the socket, then unsubscribes, which fails while it still holds what NATS didn't read, as after a stall:
    // the connection is closed either way, and failing would keep the process's other services from stopping.
    public async ValueTask DisposeAsync()
    {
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
