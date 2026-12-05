using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using NATS.Client.Core;
using Oagents.Testing;
using static Oagents.Streams.Nats.Tests.Kit;

namespace Oagents.Streams.Nats.Tests;

/// <summary>
/// Ephemeral topics' events go on core NATS, which keeps nothing: an agent's once its turn commits, a client's at once. Every
/// process that watches them gets them, in any language, and each subscriber gets one attempt at delivery.
/// </summary>
public sealed class EphemeralTests
{
    // Where the processes count the ephemeral events they drop, as dashboards read them.
    private const string PublishStage = "publish";
    private const string DispatchStage = "dispatch";
    private const string WatchStage = "watch";

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AnAgentsEphemeralEventsReachWatchersAndSubscribersOnceItsTurnCommits()
    {
        await NatsServer.SkipUnlessAvailableAsync();
        await using var streams = new TestStreams();
        await using var cluster = await EphemeralCluster(streams).StartAsync(CancellationToken);
        await using var watch = await cluster.Agents.WatchAsync(ProgressedType, CancellationToken);
        await using var organization = await cluster.Agents.WatchAsync("com.contoso.", CancellationToken);
        var raw = await streams.SubscribeCoreAsync(streams.Names.EphemeralSubjectOf(ProgressedType), CancellationToken);

        // The runner's first attempt reports its progress and fails: only the second's goes out.
        await cluster.Agents.SendAsync(new AgentId("runner", "r-1"), new ProgressRequested(3, FailFirst: true), CancellationToken);

        var watched = await ReadAsync(watch, 3);
        Assert.Equal([0, 1, 2], watched.Select(@event => @event.GetData(StreamsJsonContext.Default.Progressed)!.Step));
        Assert.All(watched, @event =>
        {
            Assert.Equal(2, @event.GetData(StreamsJsonContext.Default.Progressed)!.Attempt);
            Assert.Equal($"oagents://{streams.ClusterName}/runner/r-1", @event.Source);
            Assert.Equal("r-1", @event.Subject);
        });
        Assert.Equal(watched.Select(@event => @event.Id), (await ReadAsync(organization, 3)).Select(@event => @event.Id));

        // On NATS, each is in CloudEvents' structured JSON format, on its type's subject.
        var messages = await TestStreams.ReadAsync(raw, 3, CancellationToken);
        Assert.All(messages, message =>
        {
            Assert.Equal(streams.Names.EphemeralSubjectOf(ProgressedType), message.Subject);
            Assert.Equal(AgentEventJsonFormat.MediaType, (string?)message.Headers!["Content-Type"]);
        });
        Assert.Equal(watched.Select(@event => @event.Id), messages.Select(message => AgentEventJsonFormat.Deserialize(message.Data).Id));

        // The subscriber, keyed by their subject, handles each once.
        var tallies = await Eventually.ReadAsync(() => Task.FromResult(TalliesOf(cluster, "progress", "r-1")), found => found.Count >= 3, TimeSpan.FromSeconds(30), CancellationToken);
        Assert.Equal(watched.Select(@event => @event.Id).Order(), tallies.Select(tally => tally.EventId).Order());
        Assert.All(tallies, tally => Assert.Equal(1, tally.Count));
        await Task.Delay(TimeSpan.FromMilliseconds(500), CancellationToken);
        Assert.Equal(3, TalliesOf(cluster, "progress", "r-1").Count);
    }

    [Fact]
    public async Task ClientsAndProducersOutsideTheClusterReachSubscribersAndWhatIsntAnEphemeralTopicsEventDoesnt()
    {
        await NatsServer.SkipUnlessAvailableAsync();
        await using var streams = new TestStreams();
        await using var cluster = await EphemeralCluster(streams).StartAsync(CancellationToken);
        using var metrics = new MetricRecorder(cluster);
        await using var watch = await cluster.Agents.WatchAsync("com.contoso.streams.", CancellationToken);

        // A client's, and a producer's outside the cluster, in JSON with and without a content type, and in protobuf.
        var fromClient = Progress("r-2", 0);
        var json = Progress("r-2", 1);
        var untyped = Progress("r-2", 2);
        var protobuf = Progress("r-2", 3);
        await cluster.Agents.PublishAsync(fromClient, CancellationToken);
        var subject = streams.Names.EphemeralSubjectOf(ProgressedType);
        await streams.PublishCoreAsync(subject, AgentEventJsonFormat.Serialize(json), AgentEventJsonFormat.MediaType, CancellationToken);
        await streams.PublishCoreAsync(subject, AgentEventJsonFormat.Serialize(untyped), contentType: null, CancellationToken);
        await streams.PublishCoreAsync(subject, AgentEventProtobufFormat.Serialize(protobuf), AgentEventProtobufFormat.MediaType, CancellationToken);

        // Not taken: what isn't an event, an event on another type's subject, and a durable topic's event on its subject here.
        var noted = AgentEvent.Create(Guid.NewGuid().ToString("N"), NotedType, "urn:contoso:notes", new Noted("durable"), StreamsJsonContext.Default.Noted) with { Subject = "r-2" };
        await streams.PublishCoreAsync(subject, Encoding.UTF8.GetBytes("not an event"), AgentEventJsonFormat.MediaType, CancellationToken);
        await streams.PublishCoreAsync(streams.Names.EphemeralSubjectOf(NotedType), AgentEventJsonFormat.Serialize(Progress("r-2", 9)), AgentEventJsonFormat.MediaType, CancellationToken);
        await streams.PublishCoreAsync(streams.Names.EphemeralSubjectOf(NotedType), AgentEventJsonFormat.Serialize(noted), AgentEventJsonFormat.MediaType, CancellationToken);
        var last = Progress("r-2", 4);
        await cluster.Agents.PublishAsync(last, CancellationToken);

        // Each connection's events reach NATS in order, but the client's and the producer's in any order.
        AgentEvent[] taken = [fromClient, json, untyped, protobuf, last];
        var watched = await ReadAsync(watch, 5);
        Assert.Equal(taken.Select(@event => @event.Id).Order(), watched.Select(@event => @event.Id).Order());
        var tallies = await Eventually.ReadAsync(() => Task.FromResult(TalliesOf(cluster, "progress", "r-2")), found => found.Count >= 5, TimeSpan.FromSeconds(30), CancellationToken);
        Assert.Equal(taken.Select(@event => @event.Id).Order(), tallies.Select(tally => tally.EventId).Order());
        Assert.Empty(TalliesOf(cluster, "tally", "r-2"));

        // Each process counts what it didn't take, where it saw it: the silo, delivering, and the client, watching.
        foreach (var stage in (string[])[DispatchStage, WatchStage])
        {
            await Eventually.ReadAsync(() => Task.FromResult(Dropped(metrics, stage, "refused")), count => count >= 2, TimeSpan.FromSeconds(10), CancellationToken);
            Assert.Equal(2, Dropped(metrics, stage, "refused"));
            Assert.Equal(1, Dropped(metrics, stage, "unreadable"));
        }
    }

    [Fact]
    public async Task AnEventTooLargeAsJsonGoesAsProtobufAndOneTooLargeEvenSoIsRefused()
    {
        await NatsServer.SkipUnlessAvailableAsync();
        await using var streams = new TestStreams();
        await using var cluster = await EphemeralCluster(streams).StartAsync(CancellationToken);
        await using var watch = await cluster.Agents.WatchAsync(ProgressedType, CancellationToken);
        var raw = await streams.SubscribeCoreAsync(streams.Names.EphemeralSubjectOf(ProgressedType), CancellationToken);

        // Binary data that fits in NATS's largest message, but not as JSON's base64.
        var large = Binary(streams.MaxPayload / 4 * 3 + 1_000);
        await cluster.Agents.PublishAsync(large, CancellationToken);
        var message = Assert.Single(await TestStreams.ReadAsync(raw, 1, CancellationToken));
        Assert.Equal(AgentEventProtobufFormat.MediaType, (string?)message.Headers!["Content-Type"]);
        var watched = Assert.Single(await ReadAsync(watch, 1));
        Assert.Equal(large.Data!.Value.Length, watched.Data!.Value.Length);

        await Assert.ThrowsAsync<NatsPayloadTooLargeException>(() => cluster.Agents.PublishAsync(Binary(streams.MaxPayload), CancellationToken).AsTask());

        AgentEvent Binary(int size) => new()
        {
            Id = Guid.NewGuid().ToString("N"),
            Source = "urn:contoso:runs",
            Type = ProgressedType,
            Subject = "r-3",
            DataContentType = "application/octet-stream",
            Data = new byte[size],
        };
    }

    [Fact]
    public async Task WhileNatsIsAwayClientsFailAtOnceAndAgentsTurnsGoOnWithoutTheirEphemeralEvents()
    {
        await NatsServer.SkipUnlessAvailableAsync();
        await using var proxy = new NatsProxy(NatsServer.Url);
        await using var streams = new TestStreams();
        // The URL carries credentials, as Aspire's connection strings do, which NATS takes when it doesn't ask for them.
        var url = proxy.Url.Replace("nats://", "nats://oagents:s3cret@", StringComparison.Ordinal);
        await using var cluster = await EphemeralCluster(streams, options => options.Url = url).StartAsync(CancellationToken);
        using var metrics = new MetricRecorder(cluster);
        await using var watch = await cluster.Agents.WatchAsync(ProgressedType, CancellationToken);
        await using var reader = watch.GetAsyncEnumerator(CancellationToken);
        var runner = new AgentId("runner", "r-4");
        await cluster.Agents.SendAsync(runner, new ProgressRequested(1), CancellationToken);
        Assert.Equal(0, (await NextAsync(reader)).GetData(StreamsJsonContext.Default.Progressed)!.Step);

        // NATS goes away: a client's publish fails at once, naming NATS without the URL's credentials; an agent's turn
        // commits, and its progress is dropped.
        proxy.Down();
        var client = cluster.Client.ServiceProvider.GetRequiredService<NatsStreams>();
        var silo = cluster.Cluster.Silos[0].ServiceProvider.GetRequiredService<NatsStreams>();
        await Eventually.ReadAsync(() => Task.FromResult((client.ConnectionState, silo.ConnectionState)), states => states == (NatsConnectionState.Reconnecting, NatsConnectionState.Reconnecting), TimeSpan.FromSeconds(10), CancellationToken);
        var waited = Stopwatch.StartNew();
        var refused = await Assert.ThrowsAsync<NatsException>(() => cluster.Agents.PublishAsync(Progress("r-4", 1), CancellationToken).AsTask());
        Assert.InRange(waited.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(2));
        Assert.Contains($"NATS at {proxy.Url.Replace("nats://", "nats://***@", StringComparison.Ordinal)} is away", refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("s3cret", refused.Message, StringComparison.Ordinal);

        var away = new ProgressRequested(2);
        await cluster.Agents.SendAsync(runner, away, CancellationToken);
        await Eventually.ReadAsync(() => Task.FromResult(TalliesOf(cluster, "runner", "r-4").Count), count => count == 2, TimeSpan.FromSeconds(10), CancellationToken);
        Assert.Equal(2, await Eventually.ReadAsync(() => Task.FromResult(Dropped(metrics, PublishStage, "unavailable")), count => count >= 2, TimeSpan.FromSeconds(10), CancellationToken));

        // Once NATS is back, the watch, which NATS.Net subscribes again, gets the progress that's reported then.
        proxy.Up();
        await Eventually.ReadAsync(() => Task.FromResult((client.ConnectionState, silo.ConnectionState)), states => states == (NatsConnectionState.Open, NatsConnectionState.Open), TimeSpan.FromSeconds(30), CancellationToken);
        await Task.Delay(TimeSpan.FromSeconds(1), CancellationToken);
        await cluster.Agents.SendAsync(runner, new ProgressRequested(3), CancellationToken);
        var after = new List<int>();
        while (after.Count < 3)
        {
            after.Add((await NextAsync(reader)).GetData(StreamsJsonContext.Default.Progressed)!.Step);
        }

        Assert.Equal([0, 1, 2], after);
    }

    [Fact]
    public async Task AWatchThatReadsTooSlowlyLosesTheNewestAndEndsWhenDisposed()
    {
        await NatsServer.SkipUnlessAvailableAsync();
        await using var streams = new TestStreams();
        await using var cluster = await EphemeralCluster(streams).StartAsync(CancellationToken);
        using var metrics = new MetricRecorder(cluster);
        var watch = await cluster.Agents.WatchAsync(ProgressedType, CancellationToken);

        // Progress without a subject, which no subscriber's key matches: the watch alone gets it, and reads none for now.
        const int Published = 2_000;
        for (var step = 0; step < Published; step++)
        {
            await cluster.Agents.PublishAsync(Progress("r-5", step) with { Subject = null }, CancellationToken);
        }

        // Once every event has come, the watch holds what it didn't drop, from the oldest, in order, and ends when it's disposed.
        // NATS.Net holds so many for it, and makes room for each newcomer by dropping the newest that it holds.
        await Eventually.ReadAsync(() => Task.FromResult(Dropped(metrics, WatchStage, "slow")), count => count > 0, TimeSpan.FromSeconds(10), CancellationToken);
        int dropped;
        do
        {
            dropped = Dropped(metrics, WatchStage, "slow");
            await Task.Delay(TimeSpan.FromMilliseconds(500), CancellationToken);
        }
        while (dropped != Dropped(metrics, WatchStage, "slow"));

        var reader = watch.GetAsyncEnumerator(CancellationToken);
        Assert.Throws<InvalidOperationException>(() => watch.GetAsyncEnumerator(CancellationToken));
        var steps = new List<int>();
        while (steps.Count < Published - dropped)
        {
            steps.Add((await NextAsync(reader)).GetData(StreamsJsonContext.Default.Progressed)!.Step);
        }

        Assert.Equal(0, steps[0]);
        Assert.Equal(steps.Order(), steps);
        Assert.Equal(steps.Count, steps.Distinct().Count());
        await watch.DisposeAsync();
        Assert.False(await reader.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10), CancellationToken));
        await reader.DisposeAsync();
    }

    [Fact]
    public async Task ANonDotNetWatcherReadsEphemeralTopics()
    {
        await NatsServer.SkipUnlessAvailableAsync();
        await using var streams = new TestStreams();
        await using var cluster = await EphemeralCluster(streams).StartAsync(CancellationToken);
        await using var watch = await cluster.Agents.WatchAsync(ProgressedType, CancellationToken);

        // Python watches the cluster's ephemeral topics of an organization, with nothing but its standard library.
        using var python = StartPython("watch_ephemeral.py", NatsServer.Url, streams.Names.EphemeralSubjectsOf("com.contoso."), "3");
        Assert.Equal("ready", await python.StandardOutput.ReadLineAsync(CancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(30), CancellationToken));

        await cluster.Agents.SendAsync(new AgentId("runner", "r-6"), new ProgressRequested(3), CancellationToken);

        var watched = await ReadAsync(watch, 3);
        var lines = new List<JsonElement>();
        while (lines.Count < 3)
        {
            var line = await python.StandardOutput.ReadLineAsync(CancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(30), CancellationToken);
            Assert.True(line is not null, $"watch_ephemeral.py ended: {await python.StandardError.ReadToEndAsync(CancellationToken)}");
            lines.Add(JsonDocument.Parse(line).RootElement.Clone());
        }

        await python.WaitForExitAsync(CancellationToken).WaitAsync(TimeSpan.FromSeconds(30), CancellationToken);
        Assert.Equal(0, python.ExitCode);
        Assert.Equal(watched.Select(@event => @event.Id), lines.Select(line => line.GetProperty("id").GetString()));
        Assert.All(lines, line =>
        {
            Assert.Equal("json", line.GetProperty("format").GetString());
            Assert.Equal(ProgressedType, line.GetProperty("type").GetString());
            Assert.Equal("r-6", line.GetProperty("subject_attribute").GetString());
        });
        Assert.Equal([0, 1, 2], lines.Select(line => line.GetProperty("data").GetProperty("Step").GetInt32()));
    }

    private static int Dropped(MetricRecorder metrics, string stage, string reason) =>
        metrics.Of("oagents.ephemeral.dropped", ("oagents.ephemeral.stage", stage), ("oagents.ephemeral.reason", reason)).Length;

    private static async Task<IReadOnlyList<AgentEvent>> ReadAsync(IEventWatch watch, int count)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var events = new List<AgentEvent>();
        await foreach (var @event in watch.WithCancellation(timeout.Token))
        {
            events.Add(@event);
            if (events.Count == count)
            {
                break;
            }
        }

        return events;
    }

    private static async Task<AgentEvent> NextAsync(IAsyncEnumerator<AgentEvent> reader)
    {
        Assert.True(await reader.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30), CancellationToken));
        return reader.Current;
    }

    private static Process StartPython(string script, params string[] arguments)
    {
        var start = new ProcessStartInfo("python3", [Path.Combine(AppContext.BaseDirectory, script), .. arguments])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        try
        {
            return Process.Start(start)!;
        }
        catch (System.ComponentModel.Win32Exception) when (Environment.GetEnvironmentVariable("CI") is null)
        {
            Assert.Skip("No python3 to watch with.");
            throw;
        }
    }
}
