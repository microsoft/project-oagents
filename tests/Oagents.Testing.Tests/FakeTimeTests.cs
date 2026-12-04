using Microsoft.Extensions.DependencyInjection;
using Orleans.Durable.Jobs;
using Orleans.Durable.Journaling;
using static Oagents.Testing.Tests.Kit;

namespace Oagents.Testing.Tests;

/// <summary>A cluster with fake time runs the agents' time, and what waits for it, on a clock that only the test advances.</summary>
public sealed class FakeTimeTests
{
    private static readonly AgentId Ponger = new("ponger", "p-1");

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AgentsAndTheClientStampTheirEventsWithTheFakeClock()
    {
        await using var cluster = await Cluster().UseFakeTime().StartAsync(CancellationToken);
        await cluster.AdvanceTimeAsync(TimeSpan.FromDays(1), CancellationToken);
        var now = cluster.Time.GetUtcNow();

        await cluster.Agents.SendAsync(Ponger, new Pinged("now"), CancellationToken);
        var pong = await cluster.Deliveries.WaitForAsync(IsPong, cancellationToken: CancellationToken);

        Assert.Equal(now, pong.Event.Time);
        Assert.Equal(now, Assert.Single(cluster.Deliveries.All, delivery => delivery.Receiver == Ponger).Event.Time);
    }

    [Fact]
    public async Task AScheduledEventArrivesOnceTheFakeClockReachesItsTime()
    {
        await using var cluster = await Cluster().UseFakeTime().StartAsync(CancellationToken);
        var start = cluster.Time.GetUtcNow();

        // The ponger schedules its answer for an hour later.
        await cluster.Agents.SendAsync(Ponger, new Pinged("later", Later: TimeSpan.FromHours(1)), CancellationToken);
        Assert.True(await Eventually.ReadAsync(
            () => Task.FromResult(cluster.Journals.Of(Ponger).Entries.Any(entry => entry.State == "pings")), counted => counted, cancellationToken: CancellationToken));

        await cluster.AdvanceTimeAsync(TimeSpan.FromMinutes(59), CancellationToken);
        await Assert.ThrowsAsync<TimeoutException>(() => cluster.Deliveries.WaitForAsync(IsPong, TimeSpan.FromSeconds(1), CancellationToken));

        await cluster.AdvanceTimeAsync(TimeSpan.FromMinutes(1), CancellationToken);
        var pong = await cluster.Deliveries.WaitForAsync(IsPong, cancellationToken: CancellationToken);
        Assert.Equal(new Ponged("later", 1, 1), PongOf(pong));
        Assert.Equal(start + TimeSpan.FromHours(1), pong.Event.Time);
    }

    [Fact]
    public async Task ARetryWaitsForTheFakeClock()
    {
        await using var cluster = await Cluster()
            .UseFakeTime()
            .ConfigureOagents(options => options.SetRetryPolicy("ponger", new RetryPolicy { MaxAttempts = 2, FirstDelay = TimeSpan.FromMinutes(10) }))
            .StartAsync(CancellationToken);
        using var metrics = new MetricRecorder(cluster);

        // The first attempt fails, and the runtime retries it after the policy's delay, plus up to a quarter more.
        await cluster.Agents.SendAsync(Ponger, new Pinged("flaky", FailFirst: true), CancellationToken);
        Assert.Equal(1, await Eventually.ReadAsync(
            () => Task.FromResult(metrics.Of("oagents.events.handled", ("oagents.outcome", "retried")).Length), retried => retried == 1, cancellationToken: CancellationToken));

        await cluster.AdvanceTimeAsync(TimeSpan.FromMinutes(9), CancellationToken);
        await Assert.ThrowsAsync<TimeoutException>(() => cluster.Deliveries.WaitForAsync(IsPong, TimeSpan.FromSeconds(1), CancellationToken));

        await cluster.AdvanceTimeAsync(TimeSpan.FromMinutes(4), CancellationToken);
        Assert.Equal(new Ponged("flaky", 1, 2), PongOf(await cluster.Deliveries.WaitForAsync(IsPong, cancellationToken: CancellationToken)));
    }

    [Fact]
    public async Task AnAgentRestartedAfterAFailureRunsItsEventAgainOnceTheFakeClockAdvances()
    {
        await using var cluster = await Cluster()
            .UseFakeTime()
            .ConfigureOagents(options => options.SetRetryPolicy("ponger", new RetryPolicy { MaxAttempts = 2, FirstDelay = TimeSpan.FromMinutes(10) }))
            .StartAsync(CancellationToken);
        using var metrics = new MetricRecorder(cluster);
        int Retried() => metrics.Of("oagents.events.handled", ("oagents.outcome", "retried")).Length;

        // The first attempt fails after counting the ping, so the runtime discards the count by failing the agent's activation.
        await cluster.Agents.SendAsync(Ponger, new Pinged("restarted", FailFirst: true, CountFirst: true), CancellationToken);
        Assert.NotEmpty(await Eventually.ReadAsync(
            () => Task.FromResult(metrics.Of("oagents.handler.duration")), durations => durations.Length > 0, cancellationToken: CancellationToken));

        // Its inbox runs the event again on durable time, after its pump's next wake-up and the delay of a retry: not before the
        // clock advances, and then the runtime contains the failure, and retries the event as its policy says.
        Assert.Equal(0, await Eventually.ReadAsync(() => Task.FromResult(Retried()), retried => retried > 0, TimeSpan.FromSeconds(2), CancellationToken));
        for (var advanced = 0; Retried() == 0; advanced++)
        {
            Assert.True(advanced < 10, "The failed event didn't run again within ten seconds of durable time.");
            await cluster.AdvanceTimeAsync(TimeSpan.FromSeconds(1), CancellationToken);
            await Eventually.ReadAsync(() => Task.FromResult(Retried()), retried => retried > 0, TimeSpan.FromSeconds(1), CancellationToken);
        }

        await cluster.AdvanceTimeAsync(TimeSpan.FromMinutes(13), CancellationToken);
        Assert.Equal(new Ponged("restarted", 1, 2), PongOf(await cluster.Deliveries.WaitForAsync(IsPong, cancellationToken: CancellationToken)));
    }

    [Fact]
    public async Task TheClientWaitsInRealTimeBetweenItsAttemptsToDeliverAnEvent()
    {
        await using var cluster = await Cluster().UseFakeTime().StartAsync(CancellationToken);
        cluster.Journals.Of(Ponger).FailNextWrite();

        // The ponger's inbox can't accept the ping at first, and the client delivers it again a second later, in real time.
        await cluster.Agents.SendAsync(Ponger, new Pinged("again"), CancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(30), CancellationToken);
        Assert.Equal(new Ponged("again", 1, 1), PongOf(await cluster.Deliveries.WaitForAsync(IsPong, cancellationToken: CancellationToken)));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => cluster.AdvanceTimeAsync(TimeSpan.FromSeconds(-1), CancellationToken));
    }

    [Fact]
    public async Task OrleansOwnWorkStaysOnRealTime()
    {
        await using var cluster = await Cluster().UseFakeTime().StartAsync(CancellationToken);
        await cluster.AdvanceTimeAsync(TimeSpan.FromDays(1), CancellationToken);
        var silo = cluster.Cluster.Silos[0].ServiceProvider;
        var client = cluster.Client.ServiceProvider;

        // Durable time, which the agents' clock is, is the fake clock's.
        Assert.Same(cluster.Time, silo.GetRequiredKeyedService<TimeProvider>(DurableJobTimeProviderNames.DurableJobs));
        Assert.Equal(cluster.Time.GetUtcNow(), client.GetRequiredKeyedService<TimeProvider>(DurableJobTimeProviderNames.DurableJobs).GetUtcNow());

        // Orleans' own work isn't, in the silos and the client: what takes the default clock, such as the grain directory and
        // placement, and every other area's.
        Assert.Same(TimeProvider.System, silo.GetRequiredService<TimeProvider>());
        Assert.Same(TimeProvider.System, client.GetRequiredService<TimeProvider>());
        string[] areas =
        [
            TimeProviderNames.Grains, TimeProviderNames.Membership, TimeProviderNames.Messaging, TimeProviderNames.SystemTimers,
            TimeProviderNames.ActivationManagement, TimeProviderNames.GrainDirectory, JournalingTimeProviderNames.Journaling,
        ];
        foreach (var area in areas)
        {
            Assert.Same(TimeProvider.System, silo.GetRequiredKeyedService<TimeProvider>(area));
            Assert.Same(TimeProvider.System, client.GetRequiredKeyedService<TimeProvider>(area));
        }
    }

    [Fact]
    public async Task AClusterOnRealTimeHasNoFakeClock()
    {
        await using var cluster = await Cluster().StartAsync(CancellationToken);

        Assert.Throws<InvalidOperationException>(() => cluster.Time);
        await Assert.ThrowsAsync<InvalidOperationException>(() => cluster.AdvanceTimeAsync(TimeSpan.FromSeconds(1), CancellationToken));
    }
}
