using System.Diagnostics;
using System.Globalization;
using Spikes.Messaging.Hosting;

namespace Spikes.Messaging.Measurement;

/// <summary>Latency percentiles in milliseconds, by the nearest-rank method.</summary>
public sealed record Percentiles(double P50, double P95, double P99, double Max)
{
    public static Percentiles Of(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        return sorted.Length == 0
            ? new(0, 0, 0, 0)
            : new(Rank(sorted, 0.50), Rank(sorted, 0.95), Rank(sorted, 0.99), sorted[^1]);

        static double Rank(double[] sorted, double p) => sorted[Math.Max(0, (int)Math.Ceiling(p * sorted.Length) - 1)];
    }
}

/// <summary>What one fan-out run measured.</summary>
public sealed record RunReport(
    string Transport,
    string Scenario,
    int Events,
    int Deliveries,
    double Seconds,
    Percentiles Latency,
    double ArrivedOutOfOrder,
    double AppliedOutOfOrder,
    int Redeliveries,
    long JournalAppends,
    long JournalBytes,
    int BackpressureRetries)
{
    public const string Header =
        "| Transport | Scenario | Deliveries | Deliveries/s | p50 ms | p95 ms | p99 ms | max ms | Arrived out of order | Applied out of order | Redeliveries | Journal appends/event | Journal KB/event | Backpressure retries |\n" +
        "|---|---|--:|--:|--:|--:|--:|--:|--:|--:|--:|--:|--:|--:|";

    public double DeliveriesPerSecond => Seconds > 0 ? Deliveries / Seconds : 0;

    /// <summary>
    /// Measures a run from first publish to last application, optionally for some subscribers only. Latency runs from
    /// publishing an event to applying it.
    /// </summary>
    public static RunReport Create(string transport, string scenario, int events, MessagingCluster cluster, Func<string, bool>? subscribers = null)
    {
        var deliveries = cluster.Probe.Deliveries.Where(observation => subscribers?.Invoke(observation.Subscriber) ?? true).ToArray();
        var applications = cluster.Probe.Applications.Where(observation => subscribers?.Invoke(observation.Subscriber) ?? true).ToArray();
        var seconds = applications.Length == 0
            ? 0
            : Stopwatch.GetElapsedTime(deliveries.Min(observation => observation.PublishedAt), applications.Max(observation => observation.ObservedAt)).TotalSeconds;
        return new(
            transport,
            scenario,
            events,
            deliveries.Length,
            seconds,
            Percentiles.Of(applications.Select(observation => observation.LatencyMilliseconds)),
            OutOfOrderShare(deliveries),
            OutOfOrderShare(applications),
            cluster.Probe.Redeliveries,
            cluster.Journal.Appends,
            cluster.Journal.Bytes,
            cluster.Events.BackpressureRetries);
    }

    /// <summary>The share of observations, per subscriber and publisher, whose sequence number is below one observed before.</summary>
    public static double OutOfOrderShare(IReadOnlyCollection<Observation> observations)
    {
        if (observations.Count == 0)
        {
            return 0;
        }

        var late = 0;
        foreach (var pair in observations.GroupBy(observation => (observation.Subscriber, observation.Publisher)))
        {
            var highest = long.MinValue;
            foreach (var observation in pair)
            {
                if (observation.Sequence < highest)
                {
                    late++;
                }

                highest = Math.Max(highest, observation.Sequence);
            }
        }

        return (double)late / observations.Count;
    }

    public string ToRow() => string.Create(
        CultureInfo.InvariantCulture,
        $"| {Transport} | {Scenario} | {Deliveries:N0} | {DeliveriesPerSecond:N0} | {Latency.P50:F1} | {Latency.P95:F1} | {Latency.P99:F1} | {Latency.Max:F1} | " +
        $"{ArrivedOutOfOrder:P1} | {AppliedOutOfOrder:P1} | {Redeliveries:N0} | {(double)JournalAppends / Events:F2} | {JournalBytes / 1024.0 / Events:F2} | {BackpressureRetries:N0} |");
}
