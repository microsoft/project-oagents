using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Oagents.Runtime.Tests.Agents;
using Oagents.Runtime.Tests.Hosting;
using Oagents.Testing;
using Orleans.Durable.Journaling;
using Orleans.Runtime.Diagnostics;

namespace Oagents.Runtime.Tests;

/// <summary>The subscription registry, and the routing table that every process copies from it.</summary>
public sealed class SubscriptionTests
{
    // A process's poll holds the registry's deactivation for two seconds at most, so the registry moves within twice that.
    private static readonly TimeSpan RegistryMoves = TimeSpan.FromSeconds(4);

    private static readonly GrainId RegistryId = GrainId.Create("oagents.subscription-registry", SubscriptionRegistryGrain.Key);

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ASubscriptionMadeAtRunTimeRoutesEveryProcesssEventsUntilItsRemoved()
    {
        await using var cluster = await AgentCluster.StartAsync(CancellationToken, silos: 2);
        var subscriptions = Subscriptions(cluster);
        var fanIn = Subscription.ForAgent(EventTypes.InvoiceIssued, new AgentId("audit", "fan-in"));
        await subscriptions.SubscribeAsync(fanIn, CancellationToken);
        await subscriptions.SubscribeAsync(fanIn, CancellationToken);
        Assert.Equal([fanIn], await subscriptions.GetAsync(CancellationToken));
        await EveryProcessReadsTheLatestAsync(cluster);

        // An agent publishes on its silo, and the client on its own: each routes with its copy, which has both the
        // subscription declared in code and the new one.
        await cluster.Agents.SendAsync(new AgentId("billing", "acme"), new OrderPlaced("o-1", "acme", 1m), CancellationToken);
        await cluster.Agents.PublishAsync(new InvoiceIssued("o-2", 2m), "globex", CancellationToken);
        Assert.Equal(2, (await Eventually.ReadAsync(() => Audit(cluster, "fan-in").GetSeenAsync(), seen => seen.Length == 2, cancellationToken: CancellationToken)).Length);
        Assert.Single(await Eventually.ReadAsync(() => Ledger(cluster, "acme").GetEntriesAsync(), entries => entries.Length > 0, cancellationToken: CancellationToken));

        await subscriptions.UnsubscribeAsync(fanIn, CancellationToken);
        await subscriptions.UnsubscribeAsync(fanIn, CancellationToken);
        Assert.Empty(await subscriptions.GetAsync(CancellationToken));
        await EveryProcessReadsTheLatestAsync(cluster);

        await cluster.Agents.SendAsync(new AgentId("billing", "acme"), new OrderPlaced("o-3", "acme", 3m), CancellationToken);
        await cluster.Agents.PublishAsync(new InvoiceIssued("o-4", 4m), "globex", CancellationToken);
        Assert.Equal(2, (await Eventually.ReadAsync(() => Ledger(cluster, "acme").GetEntriesAsync(), entries => entries.Length == 2, cancellationToken: CancellationToken)).Length);
        Assert.Equal(2, (await Eventually.ReadAsync(() => Ledger(cluster, "globex").GetEntriesAsync(), entries => entries.Length == 2, cancellationToken: CancellationToken)).Length);
        Assert.Equal(2, (await Audit(cluster, "fan-in").GetSeenAsync()).Length);
    }

    [Fact]
    public async Task EveryProcessRoutesWithAChangeWithinMoments()
    {
        await using var cluster = await AgentCluster.StartAsync(CancellationToken, silos: 3);
        var subscriptions = Subscriptions(cluster);
        await EveryProcessReadsTheLatestAsync(cluster);

        // From the call that changes the registry until the last of four processes routes with the change.
        var latencies = new List<TimeSpan>();
        for (var i = 0; i < 40; i++)
        {
            var subscription = Subscription.ForAgent(EventTypes.Reminded, new AgentId("audit", $"p-{i % 20}"));
            var started = Stopwatch.GetTimestamp();
            await (i < 20 ? subscriptions.SubscribeAsync(subscription, CancellationToken) : subscriptions.UnsubscribeAsync(subscription, CancellationToken));
            await EveryProcessReadsTheLatestAsync(cluster);
            latencies.Add(Stopwatch.GetElapsedTime(started));
        }

        latencies.Sort();
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"20 subscriptions and 20 removals reached all four processes in {Milliseconds(latencies[latencies.Count / 2])} ms at the median, {Milliseconds(latencies[^3])} ms at the 95th percentile, and {Milliseconds(latencies[^1])} ms at most.");
        Assert.True(latencies[^1] < TimeSpan.FromSeconds(2), $"A change took {Milliseconds(latencies[^1])} ms to reach every process.");
        Assert.Empty(await subscriptions.GetAsync(CancellationToken));
    }

    [Fact]
    public async Task PublishingCallsNoRegistryGrain()
    {
        await using var cluster = await AgentCluster.StartAsync(CancellationToken, silos: 2);
        await EveryProcessReadsTheLatestAsync(cluster);
        var flowing = Stopwatch.GetTimestamp();
        var before = new Dictionary<string, int>(cluster.Hooks.RegistryCalls);

        // 200 events that the client publishes, and 50 that agents publish on the silos.
        await Task.WhenAll(Enumerable.Range(0, 200).Select(i =>
            cluster.Agents.PublishAsync(new InvoiceIssued($"o-{i}", i), $"c-{i % 10}", CancellationToken).AsTask()));
        await Task.WhenAll(Enumerable.Range(0, 50).Select(i =>
            cluster.Agents.SendAsync(new AgentId("billing", $"c-{i % 10}"), new OrderPlaced($"q-{i}", $"c-{i % 10}", i), CancellationToken).AsTask()));
        for (var c = 0; c < 10; c++)
        {
            var customer = $"c-{c}";
            Assert.Equal(25, (await Eventually.ReadAsync(() => Ledger(cluster, customer).GetEntriesAsync(), entries => entries.Length == 25, cancellationToken: CancellationToken)).Length);
        }

        // Only the processes' long polls reached the registry: each process's once a poll while the events flowed, however many.
        var calls = cluster.Hooks.RegistryCalls.ToDictionary(pair => pair.Key, pair => pair.Value - before.GetValueOrDefault(pair.Key));
        var flowed = Stopwatch.GetElapsedTime(flowing);
        var polls = calls.GetValueOrDefault(nameof(ISubscriptionRegistry.WaitForChangeAsync));
        var most = cluster.RoutingTables.Count * ((int)(flowed / RoutingTables.LongPoll) + 2);
        TestContext.Current.TestOutputHelper?.WriteLine($"250 events flowed in {Milliseconds(flowed)} ms, and {polls} polls reached the registry.");
        Assert.All(calls.Where(pair => pair.Key != nameof(ISubscriptionRegistry.WaitForChangeAsync)), pair => Assert.Equal(0, pair.Value));
        Assert.True(polls <= most, $"{polls} polls reached the registry in {Milliseconds(flowed)} ms, rather than {most} at most.");
    }

    [Fact]
    public async Task ASubscriptionAddedAndRemovedUnderLoadRoutesWhatWasPublishedWhileItHeld()
    {
        await using var cluster = await AgentCluster.StartAsync(CancellationToken, silos: 2);
        var subscriptions = Subscriptions(cluster);
        var fanIn = Subscription.ForAgent(EventTypes.Reminded, new AgentId("audit", "load"));
        await EveryProcessReadsTheLatestAsync(cluster);

        // One publisher, one event after another: each event reads the routing table before the next is numbered.
        var next = 0;
        using var stop = new CancellationTokenSource();
        var publisher = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                var number = Interlocked.Increment(ref next);
                await cluster.Agents.PublishAsync(Reminder(number), CancellationToken);
                await Task.Delay(TimeSpan.FromMilliseconds(2), CancellationToken);
            }
        }, CancellationToken);

        await Task.Delay(TimeSpan.FromMilliseconds(300), CancellationToken);
        var beforeSubscribing = Volatile.Read(ref next);
        await subscriptions.SubscribeAsync(fanIn, CancellationToken);
        var firstHeld = Volatile.Read(ref next) + 1;
        await Task.Delay(TimeSpan.FromMilliseconds(500), CancellationToken);
        var lastHeld = Volatile.Read(ref next) - 1;
        await subscriptions.UnsubscribeAsync(fanIn, CancellationToken);
        var afterUnsubscribing = Volatile.Read(ref next) + 1;
        await Task.Delay(TimeSpan.FromMilliseconds(300), CancellationToken);
        await stop.CancelAsync();
        await publisher;

        var seen = await Eventually.ReadAsync(() => Audit(cluster, "load").GetSeenAsync(), seen => seen.Length >= lastHeld - firstHeld + 1, cancellationToken: CancellationToken);
        await Task.Delay(TimeSpan.FromMilliseconds(500), CancellationToken);
        var numbers = (await Audit(cluster, "load").GetSeenAsync()).Select(entry => int.Parse(entry[(entry.LastIndexOf('-') + 1)..], System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"{Volatile.Read(ref next)} events published; the subscription held from event {firstHeld} to {lastHeld}, and routed {numbers.Length}.");

        Assert.True(lastHeld - firstHeld > 20, $"Only events {firstHeld} to {lastHeld} were published while the subscription held.");
        Assert.Equal(numbers.Length, numbers.Distinct().Count());
        Assert.All(Enumerable.Range(firstHeld, lastHeld - firstHeld + 1), number => Assert.Contains(number, numbers));
        Assert.All(numbers, number => Assert.InRange(number, beforeSubscribing, afterUnsubscribing - 1));
    }

    [Fact]
    public async Task WhenTheRegistrysSiloStopsTheRegistryMovesWithinAPoll()
    {
        await using var cluster = await AgentCluster.StartAsync(CancellationToken, silos: 2);
        var subscriptions = Subscriptions(cluster);

        // A change ends every process's poll, and each polls again at once: from then on, each holds the registry for a poll.
        await subscriptions.SubscribeAsync(Subscription.ForAgent(EventTypes.Reminded, new AgentId("audit", "before")), CancellationToken);
        await EveryProcessWaitsAtTheRegistryAsync(cluster);
        Assert.True(cluster.Cluster.TryGetGrainContext(RegistryId, out var registry));
        var host = cluster.Cluster.Silos.Single(silo => silo.SiloAddress.Equals(registry.Address.SiloAddress));
        var lifecycle = new DeactivationObserver(registry);
        using var observing = GrainLifecycleEvents.AllEvents.Subscribe(lifecycle);

        // Orleans deactivates the registry only once the polls running at it end. The calls that come after its deactivation
        // begins, and so change nothing that would end the polls, wait for it, and then go to its next activation.
        var stopping = Stopwatch.GetTimestamp();
        var stop = cluster.Cluster.StopSiloAsync(host, CancellationToken);
        await lifecycle.Deactivating.Task.WaitAsync(RegistryMoves, CancellationToken);
        var subscribing = Stopwatch.GetTimestamp();
        await Task.WhenAll(Enumerable.Range(0, 3).Select(n => subscriptions.SubscribeAsync(
            Subscription.ForAgent(EventTypes.Reminded, new AgentId("audit", $"during-{n}")), CancellationToken).AsTask()));
        var subscribed = Stopwatch.GetElapsedTime(subscribing);
        await stop;
        var stopped = Stopwatch.GetElapsedTime(stopping);
        var held = Stopwatch.GetElapsedTime(
            await lifecycle.Deactivating.Task, await lifecycle.Deactivated.Task.WaitAsync(RegistryMoves, CancellationToken));
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"The polls held the registry's deactivation for {Milliseconds(held)} ms, and its silo stopped in {Milliseconds(stopped)} ms; " +
            $"the subscriptions made meanwhile took {Milliseconds(subscribed)} ms.");

        // The polls held the deactivation, as this test needs, and for no longer than a poll.
        Assert.True(held > TimeSpan.FromMilliseconds(500), $"Nothing held the registry's deactivation, which took {Milliseconds(held)} ms.");
        Assert.True(held < RegistryMoves, $"The polls held the registry's deactivation for {Milliseconds(held)} ms.");
        Assert.True(stopped < RegistryMoves, $"The registry's silo took {Milliseconds(stopped)} ms to stop.");
        Assert.True(subscribed < RegistryMoves, $"The subscriptions made while the registry moved took {Milliseconds(subscribed)} ms.");
        await EveryProcessReadsTheLatestAsync(cluster);
        Assert.Equal(4, (await subscriptions.GetAsync(CancellationToken)).Count);
        Assert.All(cluster.RoutingTables, tables => Assert.Equal(6, tables.Current.Count));
    }

    [Fact]
    public async Task ASubscriptionTheRegistryCantJournalIsntKept()
    {
        await using var cluster = await AgentCluster.StartAsync(CancellationToken, silos: 2);
        var subscriptions = Subscriptions(cluster);
        var kept = Subscription.ForAgent(EventTypes.Reminded, new AgentId("audit", "kept"));
        var lost = Subscription.ForAgent(EventTypes.Reminded, new AgentId("audit", "lost"));
        await subscriptions.SubscribeAsync(kept, CancellationToken);

        // Each process waits at the registry for the next change, and would hold its deactivation for a full poll.
        await EveryProcessWaitsAtTheRegistryAsync(cluster);
        cluster.Journals.Of(RegistryId).FailNextWrite();
        var error = await Assert.ThrowsAnyAsync<Exception>(() => subscriptions.SubscribeAsync(lost, CancellationToken).AsTask());
        Assert.Contains("The test fails this journal write, as if the journal store were unavailable.", error.ToString(), StringComparison.Ordinal);

        // The registry ends the polls and deactivates at once, and its next activation recovers the journal without the change.
        var recovering = Stopwatch.GetTimestamp();
        Assert.Equal([kept], await subscriptions.GetAsync(CancellationToken));
        var recovered = Stopwatch.GetElapsedTime(recovering);
        TestContext.Current.TestOutputHelper?.WriteLine($"The registry recovered in {Milliseconds(recovered)} ms.");
        Assert.True(recovered < TimeSpan.FromSeconds(1), $"The registry took {Milliseconds(recovered)} ms to recover.");

        await subscriptions.SubscribeAsync(lost, CancellationToken);
        await EveryProcessReadsTheLatestAsync(cluster);
        Assert.All(cluster.RoutingTables, tables => Assert.Equal(4, tables.Current.Count));
    }

    [Fact]
    public async Task AWaitEndsAtTheRegistryWhenItsCallerStopsWaiting()
    {
        await using var cluster = await AgentCluster.StartAsync(CancellationToken);
        var registry = cluster.Client.GetGrain<ISubscriptionRegistry>("default");
        var latest = await registry.GetAsync();

        // Longer than a process's poll, to tell the wait apart, and shorter than the registry's longest.
        var maxWait = RoutingTables.LongPoll + TimeSpan.FromSeconds(2);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
        stop.CancelAfter(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => registry.WaitForChangeAsync(latest.Epoch, latest.Version, maxWait, stop.Token));

        var waits = await Eventually.ReadAsync(
            () => Task.FromResult(cluster.Hooks.RegistryWaits.Where(wait => wait.MaxWait == maxWait).ToArray()), waits => waits.Length > 0, cancellationToken: CancellationToken);
        var took = Assert.Single(waits).Took;
        Assert.True(took < maxWait / 2, $"The registry held the wait for {Milliseconds(took)} ms after its caller stopped waiting.");
    }

    private static ISubscriptions Subscriptions(AgentCluster cluster) => cluster.Client.ServiceProvider.GetRequiredService<ISubscriptions>();

    private static IAuditProbe Audit(AgentCluster cluster, string key) => cluster.Client.GetGrain<IAuditProbe>(key);

    private static ILedgerProbe Ledger(AgentCluster cluster, string key) => cluster.Client.GetGrain<ILedgerProbe>(key);

    private static long Milliseconds(TimeSpan time) => (long)Math.Round(time.TotalMilliseconds);

    private static AgentEvent Reminder(int number) => new()
    {
        Id = $"load-{number}",
        Source = "https://load.contoso.com",
        Type = EventTypes.Reminded,
        DataContentType = AgentEvent.JsonContentType,
        Data = System.Text.Encoding.UTF8.GetBytes($"{{\"Note\":\"{number}\"}}"),
    };

    // Until every process has read the latest version, and waits at the registry for the next: a poll that ends when the
    // registry changes, or after a full poll.
    private static async Task EveryProcessWaitsAtTheRegistryAsync(AgentCluster cluster)
    {
        await EveryProcessReadsTheLatestAsync(cluster);
        var latest = cluster.RoutingTables[^1].Current.Version;
        var deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 10;
        while (cluster.Hooks.RegistryWaitsRunning.GetValueOrDefault(latest) != cluster.RoutingTables.Count)
        {
            Assert.True(Stopwatch.GetTimestamp() < deadline, "Not every process waited at the registry within 10 seconds.");
            await Task.Delay(TimeSpan.FromMilliseconds(1), CancellationToken);
        }
    }

    // Until every process routes with the version the client routes with, the latest this test made.
    private static async Task EveryProcessReadsTheLatestAsync(AgentCluster cluster)
    {
        var tables = cluster.RoutingTables;
        var deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 10;
        while (true)
        {
            var latest = tables[^1].Current;
            if (latest.Version >= 0 && tables.All(table => table.Current.Epoch == latest.Epoch && table.Current.Version >= latest.Version))
            {
                return;
            }

            Assert.True(Stopwatch.GetTimestamp() < deadline, "Not every process read the registry's latest version within 10 seconds.");
            await Task.Delay(TimeSpan.FromMilliseconds(1), CancellationToken);
        }
    }

    /// <summary>When an activation's deactivation begins and ends, from Orleans' lifecycle events, which every cluster in the process raises.</summary>
    private sealed class DeactivationObserver(IGrainContext activation) : IObserver<GrainLifecycleEvents.LifecycleEvent>
    {
        public TaskCompletionSource<long> Deactivating { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<long> Deactivated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void OnNext(GrainLifecycleEvents.LifecycleEvent value)
        {
            if (!ReferenceEquals(value.GrainContext, activation))
            {
                return;
            }

            if (value is GrainLifecycleEvents.Deactivating)
            {
                Deactivating.TrySetResult(Stopwatch.GetTimestamp());
            }
            else if (value is GrainLifecycleEvents.Deactivated)
            {
                Deactivated.TrySetResult(Stopwatch.GetTimestamp());
            }
        }

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }
    }
}
