using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Orleans.Durable.Messaging.Configuration;
using static Oagents.Testing.Tests.Kit;

namespace Oagents.Testing.Tests;

/// <summary>The builder configures Oagents in every process, and each silo and the client after the test cluster does.</summary>
public sealed class BuilderTests
{
    private static readonly AgentId Ponger = new("ponger", "p-1");

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ConfiguresEachProcessAfterTheTestClusterDoes()
    {
        var silosHadOagents = false;
        var clientHadOagents = false;
        await using var cluster = await Cluster()
            .ConfigureOagents(options => options.ClusterName = "kit")
            .ConfigureSilo(silo =>
            {
                silosHadOagents = silo.Services.Any(service => service.ServiceType == typeof(IAgentClient));
                silo.Services.Configure<DurableMessagingOptions>(options => options.MaxCapacity = 7);
            })
            .ConfigureClient(client => clientHadOagents = client.Services.Any(service => service.ServiceType == typeof(IAgentClient)))
            .StartAsync(CancellationToken);

        Assert.True(silosHadOagents);
        Assert.True(clientHadOagents);

        // Oagents sets an inbox's capacity, and the silo's own configuration changes it.
        Assert.Equal(7, cluster.Cluster.Silos[0].ServiceProvider.GetRequiredService<IOptions<DurableMessagingOptions>>().Value.MaxCapacity);

        // The silos and the client alike are in the cluster that Oagents' configuration names.
        await cluster.Agents.SendAsync(Ponger, new Pinged("hello"), CancellationToken);
        var pong = await cluster.Deliveries.WaitForAsync(IsPong, cancellationToken: CancellationToken);
        Assert.Equal("oagents://kit/ponger/p-1", pong.Event.Source);
        Assert.Equal("oagents://kit/client", cluster.Deliveries.All[0].Event.Source);
    }

    [Fact]
    public void RefusesAClusterWithoutSilosAndConfigurationThatIsntThere()
    {
        var builder = new OagentsTestClusterBuilder();

        Assert.Throws<ArgumentOutOfRangeException>(() => builder.WithSilos(0));
        Assert.Throws<ArgumentNullException>(() => builder.ConfigureOagents(null!));
        Assert.Throws<ArgumentNullException>(() => builder.ConfigureSilo(null!));
        Assert.Throws<ArgumentNullException>(() => builder.ConfigureClient(null!));
    }
}
