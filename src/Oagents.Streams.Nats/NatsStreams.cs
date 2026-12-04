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

    private readonly NatsConnection _connection;

    public NatsStreams(IOptions<NatsStreamOptions> options, IOptions<OagentsOptions> oagents)
    {
        Options = options.Value;
        Names = NatsStreamNames.For(oagents.Value.ClusterName);
        _connection = new NatsConnection(NatsOpts.Default with { Url = Options.Url, Name = $"oagents-{oagents.Value.ClusterName}" });
        JetStream = new NatsJSContext(_connection);
    }

    public NatsStreamOptions Options { get; }

    public NatsStreamNames Names { get; }

    public NatsJSContext JetStream { get; }

    /// <summary>
    /// Publishes to a stream, and returns once the stream has the message. A message that the stream already has, published
    /// again with its id within the stream's duplicate window, counts as published.
    /// </summary>
    /// <exception cref="NatsJSApiException">The stream refused the message, such as one larger than it allows.</exception>
    /// <exception cref="NatsJSException">No stream has the subject, and this process doesn't provision it, or NATS didn't answer.</exception>
    public async ValueTask PublishAsync(string stream, string subject, ReadOnlyMemory<byte> payload, NatsHeaders headers, string id, CancellationToken cancellationToken)
    {
        PubAckResponse ack;
        try
        {
            ack = await PublishOnceAsync().ConfigureAwait(false);
        }
        catch (NatsJSPublishNoResponseException) when (Options.Provision)
        {
            // No stream has the subject yet: whichever silo or client publishes first creates the cluster's streams.
            await EnsureStreamsAsync(cancellationToken).ConfigureAwait(false);
            ack = await PublishOnceAsync().ConfigureAwait(false);
        }

        // A duplicate is a success, which NATS.Net's own checks count as a failure.
        if (ack.Error is { } error)
        {
            throw new NatsJSApiException(error);
        }

        // Each attempt has headers of its own: NATS.Net adds to them, and makes them read-only once it has sent them.
        ValueTask<PubAckResponse> PublishOnceAsync()
        {
            var attempt = new NatsHeaders();
            foreach (var (name, value) in headers)
            {
                attempt[name] = value;
            }

            return JetStream.PublishAsync(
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
    /// <exception cref="InvalidOperationException">The quarantine is missing, and the silos don't provision it.</exception>
    public async ValueTask<INatsJSConsumer> GetConsumerAsync(CancellationToken cancellationToken)
    {
        if (Options.Provision)
        {
            await EnsureStreamsAsync(cancellationToken).ConfigureAwait(false);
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
                throw new InvalidOperationException(
                    $"Stream '{Names.Stream}' has no quarantine stream, '{Names.QuarantineStream}', with subjects '{Names.QuarantineSubjects}', and NatsStreamOptions.Provision is off: create it, as with NACK, or turn Provision on.",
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

    public ValueTask DisposeAsync() => _connection.DisposeAsync();

    // Limits retention, so the stream keeps its events for readers other than the dispatch consumer, such as other languages.
    private StreamConfig Stream(string name, string subjects) => new(name, [subjects])
    {
        Retention = StreamConfigRetention.Limits,
        Storage = StreamConfigStorage.File,
        MaxAge = Options.MaxAge,
        DuplicateWindow = Options.DuplicateWindow,
        NumReplicas = Options.Replicas,
    };

    private async ValueTask EnsureStreamsAsync(CancellationToken cancellationToken)
    {
        await EnsureStreamAsync(Stream(Names.Stream, Names.Subjects), cancellationToken).ConfigureAwait(false);
        await EnsureStreamAsync(Stream(Names.QuarantineStream, Names.QuarantineSubjects), cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask EnsureStreamAsync(StreamConfig config, CancellationToken cancellationToken)
    {
        try
        {
            await JetStream.GetStreamAsync(config.Name!, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (NatsJSApiException exception) when (exception.Error.Code == 404)
        {
            try
            {
                await JetStream.CreateStreamAsync(config, cancellationToken).ConfigureAwait(false);
            }
            catch (NatsJSApiException created) when (created.Error.Code == 400)
            {
                // Another silo created it meanwhile.
                if (!await ExistsAsync(config.Name!).ConfigureAwait(false))
                {
                    throw;
                }
            }
        }

        async ValueTask<bool> ExistsAsync(string name)
        {
            try
            {
                await JetStream.GetStreamAsync(name, cancellationToken: cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (NatsJSApiException exception) when (exception.Error.Code == 404)
            {
                return false;
            }
        }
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
