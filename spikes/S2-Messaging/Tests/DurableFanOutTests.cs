using System.Diagnostics;
using Spikes.Messaging.Hosting;
using Spikes.Messaging.Measurement;

namespace Spikes.Messaging.Tests;

/// <summary>Topic fan-out over durable messaging (publisher outbox → subscriber inboxes) on a three-silo cluster.</summary>
public sealed class DurableFanOutTests
{
    private static ITestOutputHelper Output => TestContext.Current.TestOutputHelper!;

    [Fact(Timeout = 60_000)]
    public async Task EverySubscriberAppliesEveryEventExactlyOnce()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await MessagingCluster.StartAsync(new ClusterSetup(), cancellationToken);
        var topic = new TopicHarness(cluster, Transport.Durable, publishers: 3, subscribers: 4);
        await topic.StartAsync();

        await topic.PublishAsync(topic.Plan(50));
        var snapshots = await topic.WaitUntilAppliedAsync([.. topic.EventIds(50)], TimeSpan.FromSeconds(30), cancellationToken);

        Assert.All(snapshots.Values, snapshot => Assert.All(snapshot.Applied.Values, count => Assert.Equal(1, count)));
        Assert.Equal(0, cluster.Probe.Redeliveries);
        Output.WriteLine($"Subscribers per silo: {string.Join(", ", snapshots.Values.GroupBy(snapshot => snapshot.Silo).Select(silo => silo.Count()))}");
    }

    [Fact(Timeout = 60_000)]
    public async Task ARejectedEventIsDeadLetteredAtOnceWhileTheOthersFlow()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await MessagingCluster.StartAsync(new ClusterSetup(), cancellationToken);
        var topic = new TopicHarness(cluster, Transport.Durable, publishers: 1, subscribers: 2);
        await topic.StartAsync();
        var rejected = $"{topic.Publishers[0]}/5";

        await topic.PublishAsync(topic.Plan(20) with { Reject = [5] });
        await topic.WaitUntilAppliedAsync([.. topic.EventIds(20).Where(id => id != rejected)], TimeSpan.FromSeconds(30), cancellationToken);
        await Poll.UntilAsync(
            async () => (await topic.SnapshotsAsync()).Values.All(snapshot => snapshot.DeadLetters.Length == 1), TimeSpan.FromSeconds(10), cancellationToken);

        foreach (var (subscriber, snapshot) in await topic.SnapshotsAsync())
        {
            Assert.DoesNotContain(rejected, snapshot.Applied.Keys);
            Assert.Contains("rejects", Assert.Single(snapshot.DeadLetters).Reason, StringComparison.Ordinal);
            Assert.Equal(1, cluster.Probe.AttemptsOf(subscriber, rejected));
        }
    }

    [Fact(Timeout = 90_000)]
    public async Task AnEscapingHandlerExceptionDeadLettersEveryMessageDueWithIt()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var retryTimeout = TimeSpan.FromSeconds(3);
        await using var cluster = await MessagingCluster.StartAsync(
            new ClusterSetup
            {
                Messaging = options =>
                {
                    options.RetryInitialInterval = TimeSpan.FromMilliseconds(100);
                    options.InboxRetryTimeout = retryTimeout;
                },
            },
            cancellationToken);
        var topic = new TopicHarness(cluster, Transport.Durable, publishers: 1, subscribers: 1);
        await topic.StartAsync();
        var (subscriber, poison) = (topic.Subscribers[0], $"{topic.Publishers[0]}/3");

        var started = await PublishTenWithAPoisonDueTogetherAsync(cluster, topic, cancellationToken);
        var (snapshot, failedCalls) = await WaitForEveryOutcomeAsync(topic, subscriber, 10, cancellationToken);

        var deadLettered = snapshot.DeadLetters.Select(EventIdOf).ToHashSet();
        Assert.Contains(poison, deadLettered);
        Assert.Empty(deadLettered.Intersect(snapshot.Applied.Keys));

        // Only a message which completed alone, before the poison's first failure, escapes.
        Assert.True(deadLettered.Count >= 9, $"Only {deadLettered.Count} of 10 events were dead-lettered.");
        var neverRan = deadLettered.Count(id => cluster.Probe.AttemptsOf(subscriber, id) == 0);
        var attempts = cluster.Probe.AttemptsOf(subscriber, poison);
        var activations = cluster.Probe.ActivationsOf(subscriber);
        Assert.True(activations >= attempts, $"{attempts} failed attempts cost {activations} activations.");
        Output.WriteLine(
            $"One poison event dead-lettered {deadLettered.Count} of 10 events, {neverRan} of which never ran, after {Stopwatch.GetElapsedTime(started).TotalSeconds:F1} s " +
            $"(InboxRetryTimeout {retryTimeout.TotalSeconds} s). The poison ran {attempts} times and cost {activations} activations; " +
            $"{failedCalls} grain calls to the subscriber failed with its exception.");
    }

    [Fact(Timeout = 60_000)]
    public async Task AContainedHandlerFailureRetriesAndDeadLettersOnlyItsEvent()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await MessagingCluster.StartAsync(new ClusterSetup(), cancellationToken);
        cluster.Settings.ContainHandlerFailures = true;
        var topic = new TopicHarness(cluster, Transport.Durable, publishers: 1, subscribers: 1);
        await topic.StartAsync();
        var (subscriber, poison) = (topic.Subscribers[0], $"{topic.Publishers[0]}/3");

        var started = await PublishTenWithAPoisonDueTogetherAsync(cluster, topic, cancellationToken);
        var (snapshot, failedCalls) = await WaitForEveryOutcomeAsync(topic, subscriber, 10, cancellationToken);

        var letter = Assert.Single(snapshot.DeadLetters);
        Assert.Equal(poison, EventIdOf(letter));
        Assert.Contains($"gave up after {cluster.Settings.MaxAttempts} attempts", letter.Reason, StringComparison.Ordinal);
        Assert.Equal(9, snapshot.Applied.Count);
        Assert.All(snapshot.Applied.Values, count => Assert.Equal(1, count));
        Assert.Equal(cluster.Settings.MaxAttempts, cluster.Probe.AttemptsOf(subscriber, poison));
        Assert.Equal(1, cluster.Probe.ActivationsOf(subscriber));
        Assert.Equal(0, failedCalls);
        Output.WriteLine(
            $"The poison event ran {cluster.Settings.MaxAttempts} times and was dead-lettered alone after {Stopwatch.GetElapsedTime(started).TotalSeconds:F1} s; " +
            "the other nine applied once, in one activation.");
    }

    [Fact(Timeout = 90_000)]
    public async Task AFullInboxBackpressuresTheSenderWhichRetriesUntilEverythingIsApplied()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await MessagingCluster.StartAsync(
            new ClusterSetup
            {
                Messaging = options =>
                {
                    options.MaxCapacity = 10;
                    options.RetryInitialInterval = TimeSpan.FromMilliseconds(50);
                },
            },
            cancellationToken);
        cluster.Settings.HandlerDelay = TimeSpan.FromMilliseconds(5);
        var topic = new TopicHarness(cluster, Transport.Durable, publishers: 1, subscribers: 1);
        await topic.StartAsync();

        await topic.PublishAsync(topic.Plan(60));
        var snapshot = (await topic.WaitUntilAppliedAsync([.. topic.EventIds(60)], TimeSpan.FromSeconds(60), cancellationToken))[topic.Subscribers[0]];

        Assert.All(snapshot.Applied.Values, count => Assert.Equal(1, count));
        Assert.True(cluster.Events.BackpressureRetries > 0, "The inbox should have backpressured the sender.");
        Output.WriteLine(RunReport.Header);
        Output.WriteLine(RunReport.Create("durable", "MaxCapacity 10, 5 ms handler", 60, cluster).ToRow());
    }

    [Fact(Timeout = 120_000)]
    public async Task ASiloCrashLosesNoEventAndAppliesNoneTwice()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await MessagingCluster.StartAsync(
            new ClusterSetup { Messaging = options => options.RetryInitialInterval = TimeSpan.FromMilliseconds(100) }, cancellationToken);
        cluster.Settings.HandlerDelay = TimeSpan.FromMilliseconds(3);
        var topic = new TopicHarness(cluster, Transport.Durable, publishers: 3, subscribers: 6);
        await topic.StartAsync();
        const int Events = 100;
        var expected = topic.Publishers.Length * topic.Subscribers.Length * Events;

        await topic.PublishAsync(topic.Plan(Events));
        await cluster.Probe.WaitForDeliveriesAsync(expected / 4, TimeSpan.FromSeconds(30), cancellationToken);
        // Prefer a silo which hosts a publisher too, so its outbox has to recover as well as the subscribers' inboxes.
        var victim = cluster.Cluster.Silos
            .OrderByDescending(silo => topic.Publishers.Any(key => cluster.HostOf(topic.Publisher(key)) == silo))
            .ThenByDescending(silo => topic.Subscribers.Count(key => cluster.HostOf(topic.Subscriber(key)) == silo))
            .First();
        var subscribersOnVictim = topic.Subscribers.Count(key => cluster.HostOf(topic.Subscriber(key)) == victim);
        var publishersOnVictim = topic.Publishers.Count(key => cluster.HostOf(topic.Publisher(key)) == victim);
        var deliveredBeforeKill = cluster.Probe.Delivered;
        var killedAt = Stopwatch.GetTimestamp();
        await cluster.Cluster.KillSiloAsync(victim, cancellationToken);

        // No grain call reaches the subscribers until every delivery arrived: recovery has to heal itself.
        await cluster.Probe.WaitForDeliveriesAsync(expected, TimeSpan.FromSeconds(60), cancellationToken);
        var recovery = Stopwatch.GetElapsedTime(killedAt);
        var snapshots = await topic.WaitUntilAppliedAsync([.. topic.EventIds(Events)], TimeSpan.FromSeconds(30), cancellationToken);

        Assert.All(snapshots.Values, snapshot => Assert.All(snapshot.Applied.Values, count => Assert.Equal(1, count)));
        Output.WriteLine(
            $"Killed a silo hosting {subscribersOnVictim} of {topic.Subscribers.Length} subscribers and {publishersOnVictim} of {topic.Publishers.Length} publishers " +
            $"after {deliveredBeforeKill} of {expected} deliveries. Every delivery arrived {recovery.TotalSeconds:F1} s after the kill; " +
            $"{cluster.Probe.Redeliveries} handler runs repeated, no effect applied twice.");
    }

    /// <summary>Publishes ten events whose third throws, and lets every delivery reach the inbox before a handler starts.</summary>
    private static async Task<long> PublishTenWithAPoisonDueTogetherAsync(MessagingCluster cluster, TopicHarness topic, CancellationToken cancellationToken)
    {
        var gate = new TaskCompletionSource();
        cluster.Settings.HandlersMayStart = gate.Task;
        await topic.PublishAsync(topic.Plan(10) with { Throw = [3] });
        var receiver = topic.Subscriber(topic.Subscribers[0]).GetGrainId();
        await Poll.UntilAsync(() => Task.FromResult(cluster.Events.ReceivedBy(receiver) >= 10), TimeSpan.FromSeconds(10), cancellationToken);
        gate.SetResult();
        return Stopwatch.GetTimestamp();
    }

    /// <summary>Polls until every event is either applied or dead-lettered, counting calls which fail while the activation does.</summary>
    private static async Task<(SubscriberSnapshot Snapshot, int FailedCalls)> WaitForEveryOutcomeAsync(
        TopicHarness topic, string subscriber, int events, CancellationToken cancellationToken)
    {
        SubscriberSnapshot? snapshot = null;
        var failedCalls = 0;
        await Poll.UntilAsync(
            async () =>
            {
                try
                {
                    snapshot = await topic.SnapshotAsync(subscriber);
                    return snapshot.Applied.Count + snapshot.DeadLetters.Length == events;
                }
                catch (InvalidOperationException exception) when (exception.Message.Contains("ended without an outcome", StringComparison.Ordinal))
                {
                    // A call which reaches the activation while a failed attempt deactivates it fails with the handler's exception.
                    failedCalls++;
                    return false;
                }
            },
            TimeSpan.FromSeconds(60),
            cancellationToken,
            TimeSpan.FromMilliseconds(250));
        return (snapshot!, failedCalls);
    }

    /// <summary>The event a dead-lettered delivery carried: its message ID is publisher/sequence/subscriber[/attempt-n…].</summary>
    private static string EventIdOf(DeadLetter letter) => string.Join('/', letter.MessageId.Split('/')[..2]);
}
