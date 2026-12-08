using Microsoft.Extensions.DependencyInjection;
using Oagents.Hosting;
using Oagents.Runtime.Tests.Agents;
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

/// <summary>
/// A cluster whose silos and client have the tests' policies and their scripted interceptor; and whose silos, but not the
/// client, keep agents' events within their tenants too, so that what they receive is checked there.
/// </summary>
public sealed class PolicyClusterFixture : IAsyncLifetime
{
    /// <summary>A receipt goes for 1,000 at most: the rule reads the receipt's data, typed by its schema.</summary>
    public static readonly AgentPolicy ReceiptsUpTo1000 = new("receipts-up-to-1000", AgentOperations.Publish | AgentOperations.Send, "data.Amount <= 1000")
    {
        EventTypes = [PolicyTypes.Receipted],
        Message = "A receipt over 1,000 needs an approval.",
    };

    /// <summary>Only clerks ask vaults for their logs.</summary>
    public static readonly AgentPolicy VaultsAskedByClerks = new(
        "vaults-asked-by-clerks", AgentOperations.Ask, "receiver.type != 'vault' || (has(sender.type) && sender.type == 'clerk')")
    {
        EventTypes = [PolicyTypes.GetLog],
    };

    /// <summary>Vaults subscribe as their class declares, and not at run time.</summary>
    public static readonly AgentPolicy VaultsSubscribeInCode = new("vaults-subscribe-in-code", AgentOperations.Subscribe, "subscription.agenttype != 'vault'")
    {
        Message = "Vaults' subscriptions are declared in code.",
    };

    public InterceptorScript Script { get; } = new();

    public AgentCluster Cluster { get; private set; } = null!;

    public async ValueTask InitializeAsync() => Cluster = await AgentCluster.StartAsync(
        TestContext.Current.CancellationToken,
        oagents: options => options
            .AddPolicy(ReceiptsUpTo1000)
            .AddPolicy(VaultsAskedByClerks)
            .AddPolicy(VaultsSubscribeInCode)
            .SetRetryPolicy("clerk", new RetryPolicy { MaxAttempts = 3, MaxDelay = TimeSpan.FromSeconds(1) }),
        configureSilo: silo =>
        {
            silo.Services.AddSingleton(Script);
            silo.Services.AddSingleton<IAgentInterceptor, ScriptedInterceptor>();
            silo.Services.Configure<OagentsOptions>(options => options.AddPolicy(AgentPolicy.TenantIsolation));
        },
        test: builder => builder.ConfigureClient(client =>
        {
            client.Services.AddSingleton(Script);
            client.Services.AddSingleton<IAgentInterceptor, ScriptedInterceptor>();
        }));

    public async ValueTask DisposeAsync() => await Cluster.DisposeAsync();
}
