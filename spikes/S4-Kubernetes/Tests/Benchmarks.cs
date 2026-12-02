using System.Globalization;
using System.Runtime.InteropServices;
using Spikes.Kubernetes.Tests.Infrastructure;

namespace Spikes.Kubernetes.Tests;

/// <summary>
/// Spike S2's durable fan-out rows, measured again on the kind cluster with Redis as the journal store. Opt in with
/// <c>OAGENTS_S4_BENCH=1</c> as well as <c>OAGENTS_S4_KIND=1</c>; <c>OAGENTS_S4_OUT</c> collects the rows as Markdown.
/// </summary>
public sealed class Benchmarks
{
    private const string Appends = "sum(orleans_journaling_storage_operations_total{operation=\"append\"})";
    private const string AppendedBytes = "sum(orleans_journaling_storage_bytes_total{operation=\"append\"})";

    private static readonly Dictionary<string, Row> Rows = new Row[]
    {
        new("burst, 1 subscriber", new FanOutLoad(Publishers: 3, Subscribers: 1, IntervalMilliseconds: 0, BatchSize: 1_000), 1_000),
        new("burst, 10 subscribers", new FanOutLoad(Publishers: 3, Subscribers: 10, IntervalMilliseconds: 0, BatchSize: 1_000), 1_000),
        new("100 events/s per publisher, 10 subscribers", new FanOutLoad(Publishers: 3, Subscribers: 10, IntervalMilliseconds: 10, BatchSize: 300), 300),
    }.ToDictionary(row => row.Name);

    public static TheoryData<string> Matrix => [.. Rows.Keys];

    private static KindCluster Cluster => KindCluster.Instance;

    [Theory(Timeout = 900_000)]
    [MemberData(nameof(Matrix))]
    public async Task DurableFanOutOnRedis(string scenario)
    {
        KindCluster.SkipUnlessEnabled();
        Assert.SkipUnless(Environment.GetEnvironmentVariable("OAGENTS_S4_BENCH") == "1", "Benchmarks run with OAGENTS_S4_BENCH=1.");
        var cancellationToken = TestContext.Current.CancellationToken;
        var row = Rows[scenario];
        await Cluster.ResetAsync(3, cancellationToken);
        var run = new FanOutRun(Cluster, row.Load);

        // Ten events per publisher activate the grains first, as spike S2's warm-up did.
        const int Warmup = 10;
        await run.PublishAsync(Warmup, cancellationToken);
        await run.WaitUntilAppliedAsync(TimeSpan.FromMinutes(2), cancellationToken);
        await run.ResetMeasurementsAsync(cancellationToken);
        var (appends, bytes) = await JournalTotalsAsync(cancellationToken);

        await run.PublishAsync(Warmup + row.Events, cancellationToken);
        var outcome = await run.WaitUntilAppliedAsync(TimeSpan.FromMinutes(5), cancellationToken);
        outcome.AssertExactlyOnce();
        var (appendsAfter, bytesAfter) = await JournalTotalsAsync(cancellationToken);

        var events = (double)row.Events * row.Load.Publishers;
        var latencies = outcome.Latencies.Order().ToArray();
        var stats = outcome.Reports.Select(report => report.Stats!).ToArray();
        var seconds = TimeSpan.FromTicks(stats.Max(stat => stat.LastAppliedAt) - stats.Min(stat => stat.FirstPublishedAt)).TotalSeconds;
        var text = string.Create(CultureInfo.InvariantCulture,
            $"| {row.Name} | {latencies.Length:N0} | {latencies.Length / seconds:N0} | {Rank(latencies, 0.50):F1} | {Rank(latencies, 0.95):F1} | " +
            $"{Rank(latencies, 0.99):F1} | {latencies[^1]:F1} | {(appendsAfter - appends) / events:F2} | {(bytesAfter - bytes) / 1024 / events:F2} |");
        Results.Record($"Benchmark: {row.Name}",
            $"{RuntimeInformation.OSDescription}, {Environment.ProcessorCount} cores; 3 silos on kind, journals in Redis.\n\n" +
            "| Scenario | Deliveries | Deliveries/s | p50 ms | p95 ms | p99 ms | max ms | Journal appends/event | Journal KB/event |\n" +
            "|---|--:|--:|--:|--:|--:|--:|--:|--:|\n" + text);
    }

    /// <summary>The cluster's journal appends and appended bytes so far, once the latest exports have reached Prometheus.</summary>
    private static async Task<(double Appends, double Bytes)> JournalTotalsAsync(CancellationToken cancellationToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(15), cancellationToken);
        return (await Cluster.QueryAsync(Appends, cancellationToken), await Cluster.QueryAsync(AppendedBytes, cancellationToken));
    }

    private static double Rank(double[] sorted, double p) => sorted[Math.Max(0, (int)Math.Ceiling(p * sorted.Length) - 1)];

    private sealed record Row(string Name, FanOutLoad Load, int Events);
}
