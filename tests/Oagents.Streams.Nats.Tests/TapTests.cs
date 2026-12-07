using System.Buffers.Text;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using Oagents.Testing;
using static Oagents.Streams.Nats.Tests.Kit;

namespace Oagents.Streams.Nats.Tests;

/// <summary>
/// The journal tap has every event that an agent's turn commits, at least once, in structured JSON that any language reads:
/// handed over through the agent's outbox, with the rest of the turn, so a turn that fails taps nothing.
/// </summary>
public sealed class TapTests
{
    private const string TalliedType = "com.contoso.streams.tallied.v1";

    private const string RemindedType = "com.contoso.streams.reminded.v1";

    // The journal tap's publishers, which take each event that an agent's turn commits, as receivers do.
    private const string TapAgentType = "oagents.streams.tap";

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task EveryEventThatAnAgentsTurnCommitsIsTapped()
    {
        await NatsServer.SkipUnlessAvailableAsync();
        await using var streams = new TestStreams();
        await using var cluster = await TapCluster(streams).StartAsync(CancellationToken);

        // The sensor publishes three readings, and each of their two subscribers sends its sink a tally: nine events. The
        // client's request isn't an agent's, so it isn't tapped.
        await cluster.Agents.SendAsync(new AgentId("sensor", "s-1"), new Sampled(0, 3), CancellationToken);
        var tapped = await streams.TappedAsync(9, CancellationToken);

        Assert.Equal(9, tapped.Count);
        var events = tapped.Select(message => AgentEventJsonFormat.Deserialize(message.Data)).ToList();
        Assert.Equal(3, events.Count(@event => @event.Type == MeasuredType));
        Assert.Equal(6, events.Count(@event => @event.Type == TalliedType));
        Assert.Equal(9, events.Select(@event => (@event.Source, @event.Id)).Distinct().Count());
        Assert.All(tapped, message => Assert.Equal(AgentEventJsonFormat.MediaType, (string?)message.Headers!["Content-Type"]));
        Assert.All(tapped.Zip(events), pair => Assert.Equal(streams.Names.TapSubjectOf(pair.Second.Type), pair.First.Subject));

        // Each is the event that its receivers got, under the digest of its source and id.
        var delivered = cluster.Deliveries.All.Where(delivery => delivery.Receiver.Type != TapAgentType).Select(delivery => delivery.Event).ToList();
        Assert.All(events, @event => Assert.Contains(@event, delivered));
        Assert.All(tapped.Zip(events), pair => Assert.Equal(EventKeyOf(pair.Second), (string?)pair.First.Headers!["Nats-Msg-Id"]));

        // Whichever silo publishes first creates the tap's stream, which keeps its events for its own time.
        var created = (await streams.JetStream.GetStreamAsync(streams.Names.TapStream, cancellationToken: CancellationToken)).Info.Config;
        Assert.Equal(streams.Names.TapSubjects, Assert.Single(created.Subjects!));
        Assert.Equal(StreamConfigRetention.Limits, created.Retention);
        Assert.Equal(TimeSpan.FromDays(30), created.MaxAge);
    }

    [Fact]
    public async Task ATurnThatFailsTapsNothing()
    {
        await NatsServer.SkipUnlessAvailableAsync();
        await using var streams = new TestStreams();
        await using var cluster = await TapCluster(streams).StartAsync(CancellationToken);

        // The first attempt publishes two readings, then fails; the second publishes two others, which commit.
        await cluster.Agents.SendAsync(new AgentId("sensor", "s-2"), new Sampled(0, 2, FailFirst: true), CancellationToken);
        var tallies = await Eventually.ReadAsync(() => Task.FromResult(TalliesOf(cluster, "tally", "s-2")), found => found.Count >= 2, TimeSpan.FromSeconds(30), CancellationToken);
        var tapped = await streams.TappedAsync(6, CancellationToken);

        var readings = tapped.Select(message => AgentEventJsonFormat.Deserialize(message.Data)).Where(@event => @event.Type == MeasuredType).ToList();
        Assert.Equal(tallies.Select(tally => tally.EventId).Order(), readings.Select(@event => @event.Id).Order());
        Assert.Equal(6, tapped.Count);
    }

    [Fact]
    public async Task TheTapCatchesUpOnceItsStreamTakesEvents()
    {
        await NatsServer.SkipUnlessAvailableAsync();
        await using var streams = new TestStreams();
        await using var cluster = await TapCluster(streams, configure: options => options.Provision = false).StartAsync(CancellationToken);

        // Without the tap's stream, the subscribers still get the readings: the outboxes hand them to the tap again later.
        var sensor = new AgentId("sensor", "s-3");
        await cluster.Agents.SendAsync(sensor, new Sampled(0, 2), CancellationToken);
        await Eventually.ReadAsync(() => Task.FromResult(TalliesOf(cluster, "audit", "s-3")), found => found.Count >= 2, TimeSpan.FromSeconds(30), CancellationToken);
        await Task.Delay(TimeSpan.FromSeconds(2), CancellationToken);
        Assert.False(await streams.ExistsAsync(streams.Names.TapStream, CancellationToken));

        await streams.JetStream.CreateStreamAsync(new StreamConfig(streams.Names.TapStream, [streams.Names.TapSubjects]), CancellationToken);

        var tapped = await streams.TappedAsync(6, CancellationToken);
        Assert.Equal(6, tapped.Count);
        Assert.Empty(await cluster.DeadLetters.GetAsync(sensor, CancellationToken));
    }

    [Fact]
    public async Task EventsThatJsonCantCarryAreTappedAsTheyWereCommitted()
    {
        await NatsServer.SkipUnlessAvailableAsync();
        await using var streams = new TestStreams();

        // A tap that takes 2 KB at most, which Oagents doesn't change, since it exists.
        await streams.JetStream.CreateStreamAsync(new StreamConfig(streams.Names.TapStream, [streams.Names.TapSubjects]) { MaxMsgSize = 2_048 }, CancellationToken);
        await using var cluster = await TapCluster(streams).StartAsync(CancellationToken);
        var emitter = new AgentId("emitter", "e-1");

        // Data nested deeper than JSON reads back; a type that can't be a subject's token; binary data that fits in 2 KB,
        // headers included, as protobuf, but not as JSON's base64; and binary data that fits in neither.
        await cluster.Agents.SendAsync(emitter, new EmitRequested("com.contoso.streams.nested.v1", Depth: 70), CancellationToken);
        await cluster.Agents.SendAsync(emitter, new EmitRequested("contoso reading taken"), CancellationToken);
        await cluster.Agents.SendAsync(emitter, new EmitRequested("com.contoso.streams.binary.v1", BinarySize: 1_500), CancellationToken);
        await cluster.Agents.SendAsync(emitter, new EmitRequested("com.contoso.streams.binary.v1", BinarySize: 3_000), CancellationToken);
        var tapped = await streams.TappedAsync(4, CancellationToken);

        var nested = Assert.Single(tapped, message => message.Subject == streams.Names.TapSubjectOf("com.contoso.streams.nested.v1"));
        Assert.Equal(AgentEventProtobufFormat.MediaType, (string?)nested.Headers!["Content-Type"]);
        Assert.Equal(70, AgentEventProtobufFormat.Deserialize(nested.Data).Data!.Value.Span.IndexOf((byte)']'));

        var spaced = Assert.Single(tapped, message => message.Subject == streams.Names.TapPrefix + NatsJournalTap.OtherTypes);
        Assert.Equal("contoso reading taken", AgentEventJsonFormat.Deserialize(spaced.Data).Type);

        var binary = tapped.Where(message => message.Subject == streams.Names.TapSubjectOf("com.contoso.streams.binary.v1")).ToList();
        var compact = Assert.Single(binary, message => !message.Headers!.ContainsKey(NatsJournalTap.DataOmittedHeader));
        Assert.Equal(AgentEventProtobufFormat.MediaType, (string?)compact.Headers!["Content-Type"]);
        Assert.Equal(1_500, AgentEventProtobufFormat.Deserialize(compact.Data).Data!.Value.Length);
        var bare = Assert.Single(binary, message => message.Headers!.ContainsKey(NatsJournalTap.DataOmittedHeader));
        Assert.Equal("3000", (string?)bare.Headers![NatsJournalTap.DataOmittedHeader]);
        var attributes = AgentEventJsonFormat.Deserialize(bare.Data);
        Assert.Null(attributes.Data);
        Assert.Equal("application/octet-stream", attributes.DataContentType);
        Assert.Empty(await cluster.DeadLetters.GetAsync(emitter, CancellationToken));
    }

    [Fact]
    public async Task StreamTopicsAndRemindersAreTappedButNotTheDispatchersCopies()
    {
        await NatsServer.SkipUnlessAvailableAsync();
        await using var streams = new TestStreams();
        await using var cluster = await TapCluster(streams, streamReadings: true).StartAsync(CancellationToken);

        // Two readings through the stream, which a dispatcher sends to two subscribers each, four tallies, and a reminder that
        // the sensor schedules for itself in an hour, which the tap gets when its turn commits.
        await cluster.Agents.SendAsync(new AgentId("sensor", "s-5"), new Sampled(0, 2, RemindIn: TimeSpan.FromHours(1)), CancellationToken);
        await Eventually.ReadAsync(() => Task.FromResult(TalliesOf(cluster, "audit", "s-5")), found => found.Count >= 2, TimeSpan.FromSeconds(30), CancellationToken);
        var tapped = await streams.TappedAsync(7, CancellationToken);

        var types = tapped.Select(message => AgentEventJsonFormat.Deserialize(message.Data).Type).ToList();
        Assert.Equal(7, types.Count);
        Assert.Equal(2, types.Count(type => type == MeasuredType));
        Assert.Equal(4, types.Count(type => type == TalliedType));
        Assert.Equal(1, types.Count(type => type == RemindedType));
        Assert.Equal(2, await streams.CountAsync(streams.Names.Stream, CancellationToken));

        // The publisher's turn hands each reading to the tap; the dispatcher's copies of it don't go there again.
        Assert.Equal(2, cluster.Deliveries.All.Count(delivery => delivery.Receiver.Type == TapAgentType && delivery.Event.Type == MeasuredType));
    }

    [Fact]
    public async Task AScheduledOccurrenceIsTappedAsTheAgentsOwnEventsAre()
    {
        await NatsServer.SkipUnlessAvailableAsync();
        await using var streams = new TestStreams();
        await using var cluster = await TapCluster(streams).StartAsync(CancellationToken);

        // A sensor sets a schedule a second away, which the runtime sends it an event for as it triggers: from the sensor,
        // caused by the request that set it.
        var request = AgentEvent.Create("sample-check", "com.contoso.streams.sampled.v1", "https://tests.contoso.com", new Sampled(0, 0, CheckIn: TimeSpan.FromSeconds(1)), StreamsJsonContext.Default.Sampled);
        await cluster.Agents.SendAsync(new AgentId("sensor", "s-9"), request, CancellationToken);
        var occurrence = AgentEventJsonFormat.Deserialize(Assert.Single(await streams.TappedAsync(1, CancellationToken)).Data);

        Assert.Equal((ScheduleTriggered.TypeName, "sample-check"), (occurrence.Type, occurrence.CausationId));
        Assert.EndsWith("/sensor/s-9", occurrence.Source, StringComparison.Ordinal);
        Assert.Equal("check", occurrence.GetData(OagentsEventsJsonContext.Default.ScheduleTriggered)?.Name);
    }

    [Fact]
    public async Task EveryEventIsTappedThoughASiloGoesAway()
    {
        await NatsServer.SkipUnlessAvailableAsync();
        await using var streams = new TestStreams();
        await using var cluster = await TapCluster(streams).WithSilos(2).StartAsync(CancellationToken);
        const int Sensors = 4;
        const int Readings = 25;

        for (var sensor = 0; sensor < Sensors; sensor++)
        {
            await cluster.Agents.SendAsync(new AgentId("sensor", $"s-{sensor}"), new Sampled(0, Readings), CancellationToken);
        }

        // Once the first tally arrives, the silo of its sender goes away, with the deliveries, turns and publishes in hand.
        var first = await cluster.Deliveries.WaitForAsync(delivery => delivery.Receiver.Type == "sink", TimeSpan.FromSeconds(30), CancellationToken);
        var subscriber = first.Receiver.Key.Split('-', 2);
        await cluster.KillSiloHostingAsync(new AgentId(subscriber[0], subscriber[1]), CancellationToken);

        // Each reading and each of its two tallies, once in the tap: publishing again keeps an event once.
        const int Expected = Sensors * Readings * 3;
        var tapped = await streams.TappedAsync(Expected, CancellationToken);
        Assert.Equal(Expected, tapped.Count);
        Assert.Equal(Expected, tapped.Select(message => AgentEventJsonFormat.Deserialize(message.Data)).Select(@event => (@event.Source, @event.Id)).Distinct().Count());
    }

    [Fact]
    public async Task WhileNatsIsAwayPublishesFailAtOnceAndTheTapCatchesUp()
    {
        await NatsServer.SkipUnlessAvailableAsync();
        await using var proxy = new NatsProxy(NatsServer.Url);
        await using var streams = new TestStreams();
        await using var cluster = await TapCluster(streams, streamReadings: true, configure: options => options.Url = proxy.Url).StartAsync(CancellationToken);
        await streams.WaitUntilProvisionedAsync(CancellationToken);
        await cluster.Agents.PublishAsync(Reading("s-8", 1), CancellationToken);

        // NATS goes away: once the client knows, its publish fails at once, rather than wait for NATS, as an outbox's would
        // with each retry. One that NATS doesn't answer fails after the publish timeout, and can reach the stream later.
        proxy.Down();
        var client = cluster.Client.ServiceProvider.GetRequiredService<NatsStreams>();
        await Eventually.ReadAsync(() => Task.FromResult(client.ConnectionState), state => state == NatsConnectionState.Reconnecting, TimeSpan.FromSeconds(10), CancellationToken);
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
        patience.CancelAfter(TimeSpan.FromSeconds(20));
        var waited = Stopwatch.StartNew();
        var failure = await Assert.ThrowsAnyAsync<Exception>(() => cluster.Agents.PublishAsync(Reading("s-8", 2), patience.Token).AsTask());
        Assert.False(failure is OperationCanceledException, $"The publish waited for NATS: {failure}");
        Assert.InRange(waited.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(2));

        // A sensor's turn commits meanwhile, and its outbox hands its readings to the stream, and them and its subscribers'
        // tallies to the tap, once NATS is back.
        await cluster.Agents.SendAsync(new AgentId("sensor", "s-9"), new Sampled(0, 2), CancellationToken);
        await Task.Delay(TimeSpan.FromSeconds(3), CancellationToken);
        proxy.Up();

        var tallies = await Eventually.ReadAsync(() => Task.FromResult(TalliesOf(cluster, "audit", "s-9")), found => found.Count >= 2, TimeSpan.FromSeconds(90), CancellationToken);
        Assert.Equal(2, tallies.Count);

        // The first reading's two tallies, and the sensor's two readings and their four tallies: the client's readings aren't tapped.
        var tapped = await streams.TappedAsync(8, CancellationToken);
        Assert.Equal(8, tapped.Count);
    }

    [Fact]
    public async Task APublishThatNatsDoesntAnswerFailsAfterItsTimeout()
    {
        await NatsServer.SkipUnlessAvailableAsync();
        await using var proxy = new NatsProxy(NatsServer.Url);
        await using var streams = new TestStreams();
        var timeout = TimeSpan.FromSeconds(2);
        await using var cluster = await TapCluster(streams, streamReadings: true, configure: options => (options.Url, options.PublishTimeout) = (proxy.Url, timeout)).StartAsync(CancellationToken);
        await streams.WaitUntilProvisionedAsync(CancellationToken);
        await cluster.Agents.PublishAsync(Reading("s-10", 1), CancellationToken);

        // NATS doesn't answer, though the connection stays: the publish fails after its timeout, shorter than NATS.Net's own
        // for requests, rather than wait for NATS.
        proxy.Stall();
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
        patience.CancelAfter(TimeSpan.FromSeconds(30));
        var waited = Stopwatch.StartNew();
        var late = Reading("s-10", 2);
        await Assert.ThrowsAsync<TimeoutException>(() => cluster.Agents.PublishAsync(late, patience.Token).AsTask());
        Assert.InRange(waited.Elapsed, timeout - TimerSlack, timeout + TimeSpan.FromSeconds(2));

        // What NATS takes once it answers, it keeps: publishing the event again, as a caller that retries does, keeps it once.
        proxy.Flow();
        await cluster.Agents.PublishAsync(late, CancellationToken);
        Assert.Equal(new Tallied(late.Id, 1), await WaitForTallyAsync(cluster, "tally", "s-10", late.Id, CancellationToken));
        Assert.Equal(2, await streams.CountAsync(streams.Names.Stream, CancellationToken));
    }

    [Fact]
    public async Task ANonDotNetReaderReplaysTheTap()
    {
        await NatsServer.SkipUnlessAvailableAsync();
        await using var streams = new TestStreams();
        await using var cluster = await TapCluster(streams).StartAsync(CancellationToken);
        await cluster.Agents.SendAsync(new AgentId("sensor", "s-7"), new Sampled(40, 2), CancellationToken);
        await cluster.Agents.SendAsync(new AgentId("emitter", "e-7"), new EmitRequested("com.contoso.streams.nested.v1", Depth: 70), CancellationToken);
        var tapped = await streams.TappedAsync(7, CancellationToken);

        // Python reads the tap with nothing but its standard library: NATS's protocol, JetStream's API, a JSON parser, and
        // a few lines for the protobuf of the event that JSON can't carry.
        var lines = await ReadTapInPythonAsync(streams.Names.TapStream);

        Assert.Equal(tapped.Count, lines.Count);
        foreach (var (message, line) in tapped.Zip(lines))
        {
            var protobuf = (string?)message.Headers!["Content-Type"] == AgentEventProtobufFormat.MediaType;
            var @event = protobuf ? AgentEventProtobufFormat.Deserialize(message.Data) : AgentEventJsonFormat.Deserialize(message.Data);
            Assert.Equal(@event.Id, line.GetProperty("id").GetString());
            Assert.Equal(@event.Source, line.GetProperty("source").GetString());
            Assert.Equal(@event.Type, line.GetProperty("type").GetString());
            Assert.Equal(message.Subject, line.GetProperty("subject").GetString());
            Assert.Equal(protobuf ? "protobuf" : "json", line.GetProperty("format").GetString());
        }

        Assert.Equal("protobuf", Assert.Single(lines, line => line.GetProperty("type").GetString() == "com.contoso.streams.nested.v1").GetProperty("format").GetString());

        Assert.Equal([40, 41], lines.Where(line => line.GetProperty("type").GetString() == MeasuredType).Select(line => line.GetProperty("data").GetProperty("Reading").GetInt32()).Order());
    }

    // The tap's message id, as the guide says: the first 16 bytes of the SHA-256 of the event's source, a NUL and its id.
    private static string EventKeyOf(AgentEvent @event) =>
        Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes($"{@event.Source}\0{@event.Id}")).AsSpan(0, 16));

    private static async Task<IReadOnlyList<JsonElement>> ReadTapInPythonAsync(string stream)
    {
        var start = new ProcessStartInfo("python3", [Path.Combine(AppContext.BaseDirectory, "read_tap.py"), NatsServer.Url, stream])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        Process python;
        try
        {
            python = Process.Start(start)!;
        }
        catch (System.ComponentModel.Win32Exception) when (Environment.GetEnvironmentVariable("CI") is null)
        {
            Assert.Skip("No python3 to read the tap with.");
            throw;
        }

        using (python)
        {
            var output = await python.StandardOutput.ReadToEndAsync(CancellationToken);
            var errors = await python.StandardError.ReadToEndAsync(CancellationToken);
            await python.WaitForExitAsync(CancellationToken);
            Assert.True(python.ExitCode == 0, $"read_tap.py failed: {errors}");
            return [.. output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => JsonDocument.Parse(line).RootElement.Clone())];
        }
    }
}
