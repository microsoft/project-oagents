using System.Diagnostics;
using Spikes.Messaging.Hosting;
using Spikes.Messaging.Measurement;

namespace Spikes.Messaging.Tests;

/// <summary>
/// Topic fan-out over the Orleans NATS JetStream stream provider with explicit subscriptions, on a three-silo cluster.
/// Needs a NATS server with JetStream (<c>docker run -p 4222:4222 nats -js</c>, or <c>OAGENTS_NATS_URL</c>); skipped otherwise.
/// </summary>
public sealed class StreamFanOutTests
{
    private static ITestOutputHelper Output => TestContext.Current.TestOutputHelper!;

    [Fact(Timeout = 60_000)]
    public async Task EverySubscriberReceivesEveryEventInPublishOrder()
    {
        await SkipUnlessNatsAsync();
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await MessagingCluster.StartAsync(new ClusterSetup { Nats = new() }, cancellationToken);
        var topic = new TopicHarness(cluster, Transport.Stream, publishers: 3, subscribers: 4);
        await topic.StartAsync();

        await topic.PublishAsync(topic.Plan(50));
        await topic.WaitUntilAppliedAsync([.. topic.EventIds(50)], TimeSpan.FromSeconds(30), cancellationToken);

        // One topic is one stream, which one pulling agent delivers to each subscriber in order.
        Assert.Equal(0, RunReport.OutOfOrderShare(cluster.Probe.Deliveries));
        Output.WriteLine($"{cluster.Probe.Delivered} deliveries, {cluster.Probe.Redeliveries} redeliveries.");
    }

    [Fact(Timeout = 60_000)]
    public async Task AFailingHandlerBlocksItsSubscriptionUntilTheEventIsSkippedWithoutADeadLetter()
    {
        await SkipUnlessNatsAsync();
        var cancellationToken = TestContext.Current.CancellationToken;
        var maxDeliveryTime = TimeSpan.FromSeconds(2);
        await using var cluster = await MessagingCluster.StartAsync(new ClusterSetup { Nats = new() { MaxEventDeliveryTime = maxDeliveryTime } }, cancellationToken);
        var topic = new TopicHarness(cluster, Transport.Stream, publishers: 1, subscribers: 1);
        await topic.StartAsync();
        var (subscriber, poison) = (topic.Subscribers[0], $"{topic.Publishers[0]}/3");

        await topic.PublishAsync(topic.Plan(10) with { Throw = [3] });
        var snapshot = (await topic.WaitUntilAppliedAsync([.. topic.EventIds(10).Where(id => id != poison)], TimeSpan.FromSeconds(30), cancellationToken))[subscriber];

        Assert.DoesNotContain(poison, snapshot.Applied.Keys);
        var attempts = cluster.Probe.AttemptsOf(subscriber, poison);
        Assert.True(attempts >= 2, $"The poison event ran {attempts} times.");

        // The subscription delivers in order, so the next event waits until the provider gives up on the poison one.
        var next = cluster.Probe.Applications.Single(observation => observation.Sequence == 4);
        Assert.True(next.LatencyMilliseconds >= maxDeliveryTime.TotalMilliseconds, $"The next event waited {next.LatencyMilliseconds:F0} ms.");
        Output.WriteLine(
            $"Poison event: {attempts} handler runs, then skipped with no dead letter; the next event waited {next.LatencyMilliseconds:F0} ms " +
            $"(MaxEventDeliveryTime {maxDeliveryTime.TotalSeconds} s; Orleans' default is one minute).");
    }

    [Fact(Timeout = 60_000)]
    public async Task APublishWhichJetStreamRejectsSucceedsAndTheEventIsLost()
    {
        await SkipUnlessNatsAsync();
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await MessagingCluster.StartAsync(new ClusterSetup { Nats = new() }, cancellationToken);
        var topic = new TopicHarness(cluster, Transport.Stream, publishers: 1, subscribers: 1);
        await topic.StartAsync();
        await topic.PublishAsync(topic.Plan(1));
        await cluster.Probe.WaitForDeliveriesAsync(1, TimeSpan.FromSeconds(30), cancellationToken);

        // JetStream now rejects the next event as too large; the provider only logs the failed acknowledgement.
        await NatsServer.LimitMessageSizeAsync(cluster.Settings.StreamProvider, 64);
        await topic.PublishAsync(topic.Plan(1));
        await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);

        Assert.Equal(1, cluster.Probe.Delivered);
    }

    [Fact(Timeout = 180_000)]
    public async Task ASiloCrashLosesNoEventButRedeliversAfterTheAckWait()
    {
        await SkipUnlessNatsAsync();
        var cancellationToken = TestContext.Current.CancellationToken;

        // One partition: one pulling agent delivers the topic, so the test can kill the silo which runs it.
        await using var cluster = await MessagingCluster.StartAsync(new ClusterSetup { Nats = new() { Partitions = 1 } }, cancellationToken);
        cluster.Settings.HandlerDelay = TimeSpan.FromMilliseconds(3);
        var topic = new TopicHarness(cluster, Transport.Stream, publishers: 3, subscribers: 6);
        await topic.StartAsync(deduplicate: true);
        const int Events = 100;
        var expected = topic.Publishers.Length * topic.Subscribers.Length * Events;

        await topic.PublishAsync(topic.Plan(Events));
        await cluster.Probe.WaitForDeliveriesAsync(expected / 4, TimeSpan.FromSeconds(30), cancellationToken);
        var victim = (await cluster.PullingAgentsAsync()).Single(agents => agents.Value > 0).Key;
        var subscribersOnVictim = topic.Subscribers.Count(key => cluster.HostOf(topic.Subscriber(key)) == victim);
        var deliveredBeforeKill = cluster.Probe.Delivered;
        var killedAt = Stopwatch.GetTimestamp();
        await cluster.Cluster.KillSiloAsync(victim, cancellationToken);

        await cluster.Probe.WaitForDeliveriesAsync(expected, TimeSpan.FromSeconds(150), cancellationToken);
        var recovery = Stopwatch.GetElapsedTime(killedAt);
        var snapshots = await topic.WaitUntilAppliedAsync([.. topic.EventIds(Events)], TimeSpan.FromSeconds(30), cancellationToken);

        Assert.All(snapshots.Values, snapshot => Assert.All(snapshot.Applied.Values, count => Assert.Equal(1, count)));
        Output.WriteLine(
            $"Killed the silo running the topic's pulling agent, and {subscribersOnVictim} of {topic.Subscribers.Length} subscribers, " +
            $"after {deliveredBeforeKill} of {expected} deliveries. Every delivery arrived {recovery.TotalSeconds:F1} s after the kill; " +
            $"{cluster.Probe.Redeliveries} redeliveries, all deduplicated by the subscribers' journals; " +
            $"{RunReport.OutOfOrderShare(cluster.Probe.Deliveries):P1} of first deliveries arrived out of order.");
    }

    private static async Task SkipUnlessNatsAsync()
    {
        var available = await NatsServer.IsAvailableAsync();
        Assert.True(available || !NatsServer.IsRequired, $"OAGENTS_NATS_URL is set, but no NATS server with JetStream answers at {NatsServer.Url}.");
        Assert.SkipUnless(available, $"No NATS server with JetStream at {NatsServer.Url}; run: docker run -p 4222:4222 nats -js");
    }
}
