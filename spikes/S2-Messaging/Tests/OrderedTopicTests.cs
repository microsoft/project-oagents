using System.Collections.Concurrent;
using Orleans.Durable.Messaging;
using Spikes.Messaging.Hosting;
using Spikes.Messaging.Measurement;

namespace Spikes.Messaging.Tests;

/// <summary>Ordered topics (ADR-0015): sequence numbers per publisher and subscriber, and a journaled reorder buffer.</summary>
public sealed class OrderedTopicTests
{
    private static ITestOutputHelper Output => TestContext.Current.TestOutputHelper!;

    [Fact(Timeout = 60_000)]
    public async Task TheReorderBufferAppliesEventsInSequenceWhenRetriesReorderDeliveries()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await MessagingCluster.StartAsync(
            new ClusterSetup { Messaging = options => options.RetryInitialInterval = TimeSpan.FromMilliseconds(50) }, cancellationToken);
        var unordered = new TopicHarness(cluster, Transport.Durable, publishers: 2, subscribers: 3);
        var ordered = new TopicHarness(cluster, Transport.Durable, publishers: 2, subscribers: 3);
        await unordered.StartAsync();
        await ordered.StartAsync();

        // Every seventh delivery fails once, as a lost call would, so its retry arrives after later messages.
        var failed = new ConcurrentDictionary<MessageId, byte>();
        cluster.Events.FailDelivery = message => SequenceOf(message.Envelope.MessageId) % 7 == 0 && failed.TryAdd(message.Envelope.MessageId, 0);
        const int Events = 100;
        await Task.WhenAll(unordered.PublishAsync(unordered.Plan(Events)), ordered.PublishAsync(ordered.Plan(Events) with { Ordered = true }));
        await unordered.WaitUntilAppliedAsync([.. unordered.EventIds(Events)], TimeSpan.FromSeconds(30), cancellationToken);
        var orderedSnapshots = await ordered.WaitUntilAppliedAsync([.. ordered.EventIds(Events)], TimeSpan.FromSeconds(30), cancellationToken);

        var (unorderedArrivals, unorderedApplications) = Observations(cluster, unordered);
        var (orderedArrivals, orderedApplications) = Observations(cluster, ordered);
        Assert.True(RunReport.OutOfOrderShare(unorderedApplications) > 0, "The injected faults should reorder deliveries.");
        Assert.True(RunReport.OutOfOrderShare(orderedArrivals) > 0, "The ordered topic's deliveries should arrive out of order too.");
        Assert.Equal(0, RunReport.OutOfOrderShare(orderedApplications));
        Assert.All(
            orderedApplications.GroupBy(observation => (observation.Subscriber, observation.Publisher)),
            pair => Assert.Equal(Enumerable.Range(1, Events).Select(sequence => (long)sequence), pair.Select(observation => observation.Sequence)));
        Assert.All(orderedSnapshots.Values, snapshot => Assert.Equal(0, snapshot.Held));

        var unorderedLatency = Percentiles.Of(unorderedApplications.Select(observation => observation.LatencyMilliseconds));
        var orderedLatency = Percentiles.Of(orderedApplications.Select(observation => observation.LatencyMilliseconds));
        Output.WriteLine(
            $"{failed.Count} deliveries failed once. Unordered: {RunReport.OutOfOrderShare(unorderedArrivals):P1} arrived and applied out of order, " +
            $"latency p50 {unorderedLatency.P50:F1} ms, p99 {unorderedLatency.P99:F1} ms. Ordered: {RunReport.OutOfOrderShare(orderedArrivals):P1} arrived out of order, " +
            $"none applied out of order, latency p50 {orderedLatency.P50:F1} ms, p99 {orderedLatency.P99:F1} ms.");
    }

    private static long SequenceOf(MessageId messageId) => long.Parse(messageId.ToString().Split('/')[1], System.Globalization.CultureInfo.InvariantCulture);

    private static (Observation[] Arrivals, Observation[] Applications) Observations(MessagingCluster cluster, TopicHarness topic) =>
        ([.. cluster.Probe.Deliveries.Where(observation => topic.Subscribers.Contains(observation.Subscriber))],
         [.. cluster.Probe.Applications.Where(observation => topic.Subscribers.Contains(observation.Subscriber))]);
}
