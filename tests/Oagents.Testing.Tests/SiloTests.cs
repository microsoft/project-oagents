using Microsoft.Extensions.DependencyInjection;
using Oagents.Runtime;
using static Oagents.Testing.Tests.Kit;

namespace Oagents.Testing.Tests;

/// <summary>The cluster takes down the silo where an agent is active, and starts silos, configured as the others.</summary>
public sealed class SiloTests
{
    private static readonly AgentId Ponger = new("ponger", "p-1");

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    // On fake time too, without the test advancing the clock: Orleans' grain directory and placement, which wait out a silo
    // that went away, run on real time.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAgentWhoseSiloIsKilledRecoversOnAnother(bool fakeTime)
    {
        await using var cluster = await Cluster(fakeTime).WithSilos(2).StartAsync(CancellationToken);
        await cluster.Agents.SendAsync(Ponger, new Pinged("before"), CancellationToken);
        await cluster.Deliveries.WaitForAsync(IsPong, cancellationToken: CancellationToken);

        var host = SiloOf(cluster, Ponger);
        await cluster.KillSiloHostingAsync(Ponger, CancellationToken);
        Assert.NotEqual(host, Assert.Single(cluster.Cluster.Silos).SiloAddress);

        // The agent comes back on the other silo, with the count that the shared journal store kept.
        await cluster.Agents.SendAsync(Ponger, new Pinged("after"), CancellationToken);
        var pong = await cluster.Deliveries.WaitForAsync(delivery => IsPong(delivery) && PongOf(delivery).Note == "after", TimeSpan.FromSeconds(60), CancellationToken);
        Assert.Equal(new Ponged("after", 2, 1), PongOf(pong));
        Assert.NotEqual(host, SiloOf(cluster, Ponger));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAgentWhoseSiloStopsMovesToASiloStartedLater(bool fakeTime)
    {
        var builder = Cluster(fakeTime);
        await using var cluster = await builder.StartAsync(CancellationToken);
        await cluster.Agents.SendAsync(Ponger, new Pinged("before"), CancellationToken);
        await cluster.Deliveries.WaitForAsync(IsPong, cancellationToken: CancellationToken);

        // A silo started later is configured as the cluster's first was, whatever the builder says since.
        builder.ConfigureSilo(_ => throw new InvalidOperationException("The builder's later configuration reached a started cluster."));
        var started = await cluster.StartSiloAsync();
        await cluster.StopSiloHostingAsync(Ponger, CancellationToken);
        Assert.Equal(started.SiloAddress, Assert.Single(cluster.Cluster.Silos).SiloAddress);

        await cluster.Agents.SendAsync(Ponger, new Pinged("after"), CancellationToken);
        var pong = await cluster.Deliveries.WaitForAsync(delivery => IsPong(delivery) && PongOf(delivery).Note == "after", TimeSpan.FromSeconds(60), CancellationToken);
        Assert.Equal(new Ponged("after", 2, 1), PongOf(pong));
    }

    [Fact]
    public async Task TakingDownTheSiloOfAnAgentThatIsntActiveFails()
    {
        await using var cluster = await Cluster().StartAsync(CancellationToken);

        var killing = await Assert.ThrowsAsync<InvalidOperationException>(() => cluster.KillSiloHostingAsync(Ponger, CancellationToken));
        Assert.Equal("Agent 'ponger/p-1' isn't active on any silo: send it an event, and wait for it to arrive.", killing.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => cluster.StopSiloHostingAsync(Ponger, CancellationToken));
        Assert.Single(cluster.Cluster.Silos);
    }

    private static OagentsTestClusterBuilder Cluster(bool fakeTime = false) => fakeTime ? Kit.Cluster().UseFakeTime() : Kit.Cluster();

    private static SiloAddress SiloOf(OagentsTestCluster cluster, AgentId agent)
    {
        var grain = cluster.Client.ServiceProvider.GetRequiredService<IAgentIdResolver>().GetGrainId(agent);
        Assert.True(cluster.Cluster.TryGetGrainContext(grain, out var activation));
        return activation.Address.SiloAddress!;
    }
}
