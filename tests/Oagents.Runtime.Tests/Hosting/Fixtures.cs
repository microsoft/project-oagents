using Orleans.Configuration;

namespace Oagents.Runtime.Tests.Hosting;

/// <summary>A cluster whose ordered topics' gaps time out after 2 seconds, and whose outboxes retry from 100 ms.</summary>
public sealed class OrderedClusterFixture : IAsyncLifetime
{
    public static readonly TimeSpan GapTimeout = TimeSpan.FromSeconds(2);

    public AgentCluster Cluster { get; private set; } = null!;

    public async ValueTask InitializeAsync() => Cluster = await AgentCluster.StartAsync(
        TestContext.Current.CancellationToken,
        messaging: options => options.RetryInitialInterval = TimeSpan.FromMilliseconds(100),
        oagents: options => options.Ordering = new OrderingPolicy { GapTimeout = GapTimeout });

    public async ValueTask DisposeAsync() => await Cluster.DisposeAsync();
}

/// <summary>One cluster for a test class, whose tests use agents of their own.</summary>
public sealed class AgentClusterFixture : IAsyncLifetime
{
    public AgentCluster Cluster { get; private set; } = null!;

    public async ValueTask InitializeAsync() => Cluster = await AgentCluster.StartAsync(TestContext.Current.CancellationToken);

    public async ValueTask DisposeAsync() => await Cluster.DisposeAsync();
}

/// <summary>A cluster whose silos expect a call's answer within 3 seconds, so that their agents' requests give up within 2.7.</summary>
public sealed class ShortResponseTimeoutClusterFixture : IAsyncLifetime
{
    public static readonly TimeSpan ResponseTimeout = TimeSpan.FromSeconds(3);

    public AgentCluster Cluster { get; private set; } = null!;

    public async ValueTask InitializeAsync() => Cluster = await AgentCluster.StartAsync(
        TestContext.Current.CancellationToken,
        configureSilo: silo => silo.Configure<SiloMessagingOptions>(options => options.ResponseTimeout = ResponseTimeout));

    public async ValueTask DisposeAsync() => await Cluster.DisposeAsync();
}
