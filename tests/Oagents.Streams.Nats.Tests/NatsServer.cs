using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using Oagents.Hosting;
using Oagents.Testing;

namespace Oagents.Streams.Nats.Tests;

/// <summary>The NATS server with JetStream that the tests use: <c>docker run -p 4222:4222 nats -js</c>.</summary>
internal static class NatsServer
{
    private static readonly Lazy<Task<bool>> Availability = new(ProbeAsync);

    /// <summary>Gets the server's URL, from <c>OAGENTS_NATS_URL</c>.</summary>
    public static string Url { get; } = Environment.GetEnvironmentVariable("OAGENTS_NATS_URL") is { Length: > 0 } url ? url : "nats://localhost:4222";

    /// <summary>Gets whether <c>OAGENTS_NATS_URL</c> names a server, so that the tests fail, rather than skip, when it doesn't answer.</summary>
    public static bool IsRequired { get; } = Environment.GetEnvironmentVariable("OAGENTS_NATS_URL") is { Length: > 0 };

    public static NatsOpts ClientOptions => NatsOpts.Default with { Url = Url };

    /// <summary>Skips the test when no server answers, unless CI requires one.</summary>
    public static async Task SkipUnlessAvailableAsync()
    {
        var available = await Availability.Value;
        Assert.True(available || !IsRequired, $"OAGENTS_NATS_URL is set, but no NATS server with JetStream answers at {Url}.");
        Assert.SkipUnless(available, $"No NATS server with JetStream at {Url}; run: docker run -p 4222:4222 nats -js");
    }

    private static async Task<bool> ProbeAsync()
    {
        try
        {
            await using var connection = new NatsConnection(ClientOptions with { ConnectTimeout = TimeSpan.FromSeconds(2) });
            await connection.ConnectAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
            await new NatsJSContext(connection).GetAccountInfoAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
            return true;
        }
        catch (Exception exception) when (exception is NatsException or TimeoutException)
        {
            return false;
        }
    }
}

/// <summary>
/// A test's cluster name, which no other test's shares, and the cluster's streams in NATS, which it deletes when the test is
/// done: dispose it after the cluster, whose silos would otherwise create them again.
/// </summary>
internal sealed class TestStreams : IAsyncDisposable
{
    private readonly NatsConnection _connection = new(NatsServer.ClientOptions);

    public TestStreams(string suffix = "")
    {
        ClusterName = $"s{Guid.NewGuid():N}{suffix}";
        Names = NatsStreamNames.For(ClusterName);
        JetStream = new NatsJSContext(_connection);
    }

    public string ClusterName { get; }

    public NatsStreamNames Names { get; }

    public NatsJSContext JetStream { get; }

    /// <summary>Gets the largest message that the server takes, headers included, once the streams are connected.</summary>
    public int MaxPayload => _connection.ServerInfo?.MaxPayload ?? throw new InvalidOperationException("The streams aren't connected yet.");

    /// <summary>Connects to the cluster's streams as a silo or a client would, with options of the test's own.</summary>
    public NatsStreams Connect(Action<NatsStreamOptions>? configure = null)
    {
        var options = new NatsStreamOptions { Url = NatsServer.Url };
        configure?.Invoke(options);
        return new NatsStreams(Options.Create(options), Options.Create(new OagentsOptions { ClusterName = ClusterName }));
    }

    /// <summary>Waits until the silos have created the cluster's streams.</summary>
    public Task WaitUntilProvisionedAsync(CancellationToken cancellationToken) =>
        Eventually.ReadAsync(() => ExistsAsync(Names.QuarantineStream, cancellationToken), exists => exists, TimeSpan.FromSeconds(30), cancellationToken);

    /// <summary>Gets how many messages a stream has.</summary>
    public async Task<long> CountAsync(string stream, CancellationToken cancellationToken) =>
        (await JetStream.GetStreamAsync(stream, cancellationToken: cancellationToken)).Info.State.Messages;

    /// <summary>Publishes a message to the stream as a producer outside the cluster would, in whatever format.</summary>
    public Task PublishAsync(string subject, byte[] data, string? contentType, CancellationToken cancellationToken) =>
        PublishAsync(subject, data, contentType, [], cancellationToken);

    /// <summary>Publishes a message to the stream as a producer outside the cluster would, with headers of its own.</summary>
    public async Task PublishAsync(string subject, byte[] data, string? contentType, (string Name, string Value)[] headers, CancellationToken cancellationToken)
    {
        var all = new NatsHeaders();
        if (contentType is not null)
        {
            all["Content-Type"] = contentType;
        }

        foreach (var (name, value) in headers)
        {
            all[name] = value;
        }

        var ack = await JetStream.PublishAsync(subject, data, headers: all.Count == 0 ? null : all, cancellationToken: cancellationToken);
        Assert.Null(ack.Error);
    }

    /// <summary>Publishes a message to core NATS, which keeps nothing, as a producer outside the cluster would, in whatever format.</summary>
    public async Task PublishCoreAsync(string subject, byte[] data, string? contentType, CancellationToken cancellationToken)
    {
        var headers = contentType is null ? null : new NatsHeaders { ["Content-Type"] = contentType };
        await _connection.PublishAsync(subject, data, headers, cancellationToken: cancellationToken);
        await _connection.PingAsync(cancellationToken);
    }

    /// <summary>Subscribes to core NATS's subjects, as a reader in any language would, and returns once NATS has the subscription.</summary>
    public async Task<INatsSub<byte[]>> SubscribeCoreAsync(string subject, CancellationToken cancellationToken)
    {
        var subscription = await _connection.SubscribeCoreAsync<byte[]>(subject, cancellationToken: cancellationToken);
        await _connection.PingAsync(cancellationToken);
        return subscription;
    }

    /// <summary>Sends a request on core NATS, which NATS answers itself, with no responders, when no one subscribes to its subject.</summary>
    public async Task RequestAsync(string subject, CancellationToken cancellationToken) =>
        await _connection.RequestAsync<byte[], byte[]>(subject, [], replyOpts: new NatsSubOpts { Timeout = TimeSpan.FromSeconds(2) }, cancellationToken: cancellationToken);

    /// <summary>Reads so many messages from a subscription, waiting 30 seconds at most.</summary>
    public static async Task<IReadOnlyList<NatsMsg<byte[]>>> ReadAsync(INatsSub<byte[]> subscription, int count, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var messages = new List<NatsMsg<byte[]>>();
        while (messages.Count < count)
        {
            messages.Add(await subscription.Msgs.ReadAsync(timeout.Token));
        }

        return messages;
    }

    /// <summary>
    /// Publishes a message with a header block written by hand, in NATS's protocol, as a producer that doesn't check its headers
    /// would: NATS.Net writes only headers that it can read back.
    /// </summary>
    public static async Task PublishRawAsync(string subject, string headerBlock, byte[] data, CancellationToken cancellationToken)
    {
        var server = new Uri(NatsServer.Url);
        using var client = new TcpClient();
        await client.ConnectAsync(server.Host, server.Port, cancellationToken);
        await using var connection = client.GetStream();
        using var reader = new StreamReader(connection, Encoding.ASCII, leaveOpen: true);
        await reader.ReadLineAsync(cancellationToken);
        var headers = Encoding.ASCII.GetBytes(headerBlock);
        var command = $"CONNECT {{\"verbose\":false,\"pedantic\":false,\"headers\":true,\"protocol\":1}}\r\nHPUB {subject} {headers.Length} {headers.Length + data.Length}\r\n";
        await connection.WriteAsync(Encoding.ASCII.GetBytes(command), cancellationToken);
        await connection.WriteAsync(headers, cancellationToken);
        await connection.WriteAsync(data, cancellationToken);
        await connection.WriteAsync("\r\nPING\r\n"u8.ToArray(), cancellationToken);

        // The server answers the ping once it has read the message, and an error before that.
        for (var line = await reader.ReadLineAsync(cancellationToken); line != "PONG"; line = await reader.ReadLineAsync(cancellationToken))
        {
            Assert.False(line is null || line.StartsWith("-ERR", StringComparison.Ordinal), $"NATS refused the message: {line}");
        }
    }

    /// <summary>Waits until the journal tap's stream has so many events, and reads them, in the stream's order.</summary>
    public async Task<IReadOnlyList<INatsJSMsg<byte[]>>> TappedAsync(int count, CancellationToken cancellationToken)
    {
        await Eventually.ReadAsync(() => CountOrNoneAsync(Names.TapStream, cancellationToken), tapped => tapped >= count, TimeSpan.FromSeconds(60), cancellationToken);
        return await ReadAsync(Names.TapStream, count + 1, cancellationToken);
    }

    /// <summary>Gets how many messages a stream has, or none while it doesn't exist.</summary>
    public async Task<long> CountOrNoneAsync(string stream, CancellationToken cancellationToken) =>
        await ExistsAsync(stream, cancellationToken) ? await CountAsync(stream, cancellationToken) : 0;

    /// <summary>Gets the dispatch consumer's state.</summary>
    public async Task<ConsumerInfo> ConsumerAsync(CancellationToken cancellationToken) =>
        (await JetStream.GetConsumerAsync(Names.Stream, NatsStreamNames.Consumer, cancellationToken)).Info;

    /// <summary>Waits until the silos have handled every message in the stream: none pending, and none awaiting acknowledgement.</summary>
    public Task WaitUntilDrainedAsync(CancellationToken cancellationToken) =>
        Eventually.ReadAsync(() => ConsumerAsync(cancellationToken), info => info.NumAckPending == 0 && info.NumPending == 0, TimeSpan.FromSeconds(30), cancellationToken);

    /// <summary>Watches the messages that the silos terminate, which NATS announces in advisories.</summary>
    public async Task<INatsSub<byte[]>> WatchTerminationsAsync(CancellationToken cancellationToken) =>
        await _connection.SubscribeCoreAsync<byte[]>($"$JS.EVENT.ADVISORY.CONSUMER.MSG_TERMINATED.{Names.Stream}.{NatsStreamNames.Consumer}", cancellationToken: cancellationToken);

    /// <summary>Reads the sequences in the stream of the next messages terminated.</summary>
    public static async Task<IReadOnlyList<ulong>> TerminatedAsync(INatsSub<byte[]> terminations, int count, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var sequences = new List<ulong>();
        await foreach (var advisory in terminations.Msgs.ReadAllAsync(timeout.Token))
        {
            using var json = JsonDocument.Parse(advisory.Data);
            sequences.Add(json.RootElement.GetProperty("stream_seq").GetUInt64());
            if (sequences.Count == count)
            {
                break;
            }
        }

        return sequences;
    }

    /// <summary>Reads a stream's first messages.</summary>
    public async Task<IReadOnlyList<INatsJSMsg<byte[]>>> ReadAsync(string stream, int count, CancellationToken cancellationToken)
    {
        var consumer = await JetStream.CreateOrderedConsumerAsync(stream, cancellationToken: cancellationToken);
        var messages = new List<INatsJSMsg<byte[]>>();
        await foreach (var message in consumer.FetchAsync<byte[]>(new NatsJSFetchOpts { MaxMsgs = count, Expires = TimeSpan.FromSeconds(5) }, cancellationToken: cancellationToken))
        {
            messages.Add(message);
        }

        return messages;
    }

    /// <summary>Sets the largest message that the cluster's stream takes: -1 for no limit but the server's.</summary>
    public Task LimitMessageSizeAsync(int maxBytes, CancellationToken cancellationToken) => LimitMessageSizeAsync(Names.Stream, maxBytes, cancellationToken);

    /// <summary>Sets the largest message, headers included, that one of the cluster's streams takes: -1 for no limit but the server's.</summary>
    public async Task LimitMessageSizeAsync(string stream, int maxBytes, CancellationToken cancellationToken)
    {
        var existing = await JetStream.GetStreamAsync(stream, cancellationToken: cancellationToken);
        await JetStream.UpdateStreamAsync(existing.Info.Config with { MaxMsgSize = maxBytes }, cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        // The cluster's streams, whose names begin with its stream's, and any other that a test made with such a name.
        var streams = new List<string>();
        await foreach (var stream in JetStream.ListStreamNamesAsync())
        {
            if (stream.StartsWith(Names.Stream, StringComparison.Ordinal))
            {
                streams.Add(stream);
            }
        }

        foreach (var stream in streams)
        {
            try
            {
                await JetStream.DeleteStreamAsync(stream);
            }
            catch (NatsJSApiException exception) when (exception.Error.Code == 404)
            {
            }
        }

        await _connection.DisposeAsync();
    }

    /// <summary>Whether a stream exists.</summary>
    public async Task<bool> ExistsAsync(string stream, CancellationToken cancellationToken)
    {
        try
        {
            await JetStream.GetStreamAsync(stream, cancellationToken: cancellationToken);
            return true;
        }
        catch (NatsJSApiException exception) when (exception.Error.Code == 404)
        {
            return false;
        }
    }
}
