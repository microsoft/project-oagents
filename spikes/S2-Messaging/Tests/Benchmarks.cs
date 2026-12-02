using System.Diagnostics;
using System.Runtime.InteropServices;
using Orleans.Durable.Messaging.Configuration;
using Spikes.Messaging.Hosting;
using Spikes.Messaging.Measurement;

namespace Spikes.Messaging.Tests;

/// <summary>
/// The benchmark matrix behind FINDINGS.md. Opt in with <c>OAGENTS_S2_BENCH=1</c>; the stream rows need NATS. Set
/// <c>OAGENTS_S2_BENCH_OUT</c> to a file path to write the tables as Markdown too.
/// </summary>
public sealed class Benchmarks
{
    private const int Warmup = 10;

    private static readonly Dictionary<string, Scenario> Scenarios = new Scenario[]
    {
        new("burst, 1 subscriber", Transport.Durable, 3, 1, 1000),
        new("burst, 10 subscribers", Transport.Durable, 3, 10, 1000),
        new("burst, 10 subscribers, 5 ms journal writes", Transport.Durable, 3, 10, 1000) { JournalLatency = TimeSpan.FromMilliseconds(5) },
        new("burst, 10 subscribers, ordered", Transport.Durable, 3, 10, 1000) { Ordered = true },
        new("100 events/s per publisher, 10 subscribers", Transport.Durable, 3, 10, 300) { Interval = TimeSpan.FromMilliseconds(10) },
        new("overload: 5 ms handler, MaxCapacity 5,000", Transport.Durable, 3, 1, 200)
        {
            HandlerDelay = TimeSpan.FromMilliseconds(5),
            Messaging = options => options.MaxCapacity = 5000,
        },
        new("overload: 5 ms handler, MaxCapacity 100", Transport.Durable, 3, 1, 200)
        {
            HandlerDelay = TimeSpan.FromMilliseconds(5),
            Messaging = options => options.MaxCapacity = 100,
        },
        new("burst, 1 subscriber", Transport.Stream, 3, 1, 300),
        new("burst, 10 subscribers", Transport.Stream, 3, 10, 300),
        new("burst, 10 subscribers, BatchSize 1,000", Transport.Stream, 3, 10, 300) { Nats = new() { BatchSize = 1000 } },
        new("burst, 10 subscribers, BatchSize 1,000, journaled deduplication", Transport.Stream, 3, 10, 300)
        {
            Deduplicate = true,
            Nats = new() { BatchSize = 1000 },
        },
        new("100 events/s per publisher, 10 subscribers", Transport.Stream, 3, 10, 300) { Interval = TimeSpan.FromMilliseconds(10) },
        new("100 events/s per publisher, 10 subscribers, BatchSize 1,000, 10 ms polling", Transport.Stream, 3, 10, 300)
        {
            Interval = TimeSpan.FromMilliseconds(10),
            Nats = new() { BatchSize = 1000, QueuePollPeriod = TimeSpan.FromMilliseconds(10) },
        },
    }.ToDictionary(scenario => scenario.Key);

    public static TheoryData<string> FanOutScenarios => [.. Scenarios.Keys];

    public static TheoryData<Transport, bool> Neighbourhoods => new()
    {
        { Transport.Durable, false },
        { Transport.Durable, true },
        { Transport.Stream, false },
        { Transport.Stream, true },
    };

    private static ITestOutputHelper Output => TestContext.Current.TestOutputHelper!;

    [Theory(Timeout = 900_000)]
    [MemberData(nameof(FanOutScenarios))]
    public async Task FanOut(string scenario)
    {
        var selected = Scenarios[scenario];
        await SkipUnlessEnabledAsync(selected.Transport);
        await RecordAsync(await RunAsync(selected, TestContext.Current.CancellationToken));
    }

    /// <summary>A fast subscriber's latency, alone or while a slow subscriber of another topic shares the cluster (on streams, the queue).</summary>
    [Theory(Timeout = 900_000)]
    [MemberData(nameof(Neighbourhoods))]
    public async Task NoisyNeighbour(Transport transport, bool slowNeighbour)
    {
        await SkipUnlessEnabledAsync(transport);
        await RecordAsync(await NoisyNeighbourAsync(transport, slowNeighbour, TestContext.Current.CancellationToken));
    }

    private static async Task SkipUnlessEnabledAsync(Transport transport)
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("OAGENTS_S2_BENCH") == "1", "Benchmarks run with OAGENTS_S2_BENCH=1.");
        Assert.SkipWhen(transport == Transport.Stream && !await NatsServer.IsAvailableAsync(), $"No NATS server with JetStream at {NatsServer.Url}.");
    }

    /// <summary>Prints the row, and appends it to the Markdown file in <c>OAGENTS_S2_BENCH_OUT</c>, with the environment and header first.</summary>
    private static async Task RecordAsync(RunReport report)
    {
        Output.WriteLine(RunReport.Header);
        Output.WriteLine(report.ToRow());
        if (Environment.GetEnvironmentVariable("OAGENTS_S2_BENCH_OUT") is not { Length: > 0 } path)
        {
            return;
        }

        if (!File.Exists(path))
        {
            var environment =
                $"{RuntimeInformation.OSDescription}, {RuntimeInformation.ProcessArchitecture}, {Environment.ProcessorCount} cores, {RuntimeInformation.FrameworkDescription}; " +
                $"Task.Delay(5 ms) takes {await MeasureDelayAsync(TimeSpan.FromMilliseconds(5), CancellationToken.None):F1} ms.";
            await File.WriteAllTextAsync(path, $"{environment}\n\n{RunReport.Header}\n");
        }

        await File.AppendAllTextAsync(path, report.ToRow() + "\n");
    }

    private static async Task<RunReport> RunAsync(Scenario scenario, CancellationToken cancellationToken)
    {
        await using var cluster = await MessagingCluster.StartAsync(
            new ClusterSetup
            {
                JournalAppendLatency = scenario.JournalLatency,
                Messaging = scenario.Messaging,
                Nats = scenario.Transport == Transport.Stream ? scenario.Nats ?? new() : null,
            },
            cancellationToken);
        var topic = new TopicHarness(cluster, scenario.Transport, scenario.Publishers, scenario.Subscribers);
        await topic.StartAsync(scenario.Deduplicate);
        await WarmUpAsync(cluster, topic, scenario.Ordered, cancellationToken);

        cluster.Settings.HandlerDelay = scenario.HandlerDelay;
        await topic.PublishAsync(topic.Plan(scenario.Events) with { Ordered = scenario.Ordered, Interval = scenario.Interval });
        await cluster.Probe.WaitForApplicationsAsync(scenario.Publishers * scenario.Subscribers * scenario.Events, TimeSpan.FromMinutes(5), cancellationToken);
        await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
        return RunReport.Create(scenario.Transport.ToString().ToLowerInvariant(), scenario.Name, scenario.Publishers * scenario.Events, cluster);
    }

    /// <remarks>
    /// On streams both topics share one queue, whose cache (256 messages here, 4,096 by default) the slow subscriber fills.
    /// <c>BatchSize</c> 1,000 keeps the acknowledgement stall (UPSTREAM.md, issue 4) out of the comparison.
    /// </remarks>
    private static async Task<RunReport> NoisyNeighbourAsync(Transport transport, bool slowNeighbour, CancellationToken cancellationToken)
    {
        await using var cluster = await MessagingCluster.StartAsync(
            new ClusterSetup { Nats = transport == Transport.Stream ? new() { Partitions = 1, CacheSize = 256, BatchSize = 1000 } : null }, cancellationToken);
        var slow = new TopicHarness(cluster, transport, publishers: 1, subscribers: 1);
        var fast = new TopicHarness(cluster, transport, publishers: 1, subscribers: 1);
        await slow.StartAsync();
        await fast.StartAsync();
        await WarmUpAsync(cluster, slow, ordered: false, cancellationToken);
        await WarmUpAsync(cluster, fast, ordered: false, cancellationToken);

        const int Events = 300;
        cluster.Settings.HandlerDelay = slowNeighbour ? TimeSpan.FromMilliseconds(20) : TimeSpan.Zero;
        cluster.Settings.SlowSubscribers = [slow.Subscribers[0]];
        await Task.WhenAll(slow.PublishAsync(slow.Plan(Events)), fast.PublishAsync(fast.Plan(Events)));
        await Poll.UntilAsync(
            () => Task.FromResult(cluster.Probe.Applications.Count(observation => observation.Subscriber == fast.Subscribers[0]) >= Events),
            TimeSpan.FromMinutes(5),
            cancellationToken,
            TimeSpan.FromMilliseconds(20));
        return RunReport.Create(
            transport.ToString().ToLowerInvariant(),
            slowNeighbour ? "fast subscriber beside a slow one (20 ms per event)" : "fast subscriber beside an equally fast one",
            Events,
            cluster,
            subscriber => subscriber == fast.Subscribers[0]);
    }

    /// <summary>Activations, subscriptions and connections happen outside the measurement.</summary>
    private static async Task WarmUpAsync(MessagingCluster cluster, TopicHarness topic, bool ordered, CancellationToken cancellationToken)
    {
        var applied = cluster.Probe.AppliedCount;
        await topic.PublishAsync(topic.Plan(Warmup) with { Ordered = ordered });
        await cluster.Probe.WaitForApplicationsAsync(applied + (topic.Publishers.Length * topic.Subscribers.Length * Warmup), TimeSpan.FromSeconds(60), cancellationToken);
        await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
        cluster.Probe.Reset();
        cluster.Journal.Reset();
        cluster.Events.Reset();
    }

    private static async Task<double> MeasureDelayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        const int Samples = 100;
        var started = Stopwatch.GetTimestamp();
        for (var i = 0; i < Samples; i++)
        {
            await Task.Delay(delay, cancellationToken);
        }

        return Stopwatch.GetElapsedTime(started).TotalMilliseconds / Samples;
    }

    private sealed record Scenario(string Name, Transport Transport, int Publishers, int Subscribers, int Events)
    {
        public string Key => $"{Transport.ToString().ToLowerInvariant()}: {Name}";

        public TimeSpan JournalLatency { get; init; }

        public bool Ordered { get; init; }

        public bool Deduplicate { get; init; }

        public TimeSpan Interval { get; init; }

        public TimeSpan HandlerDelay { get; init; }

        public Action<DurableMessagingOptions>? Messaging { get; init; }

        public NatsSetup? Nats { get; init; }
    }
}
