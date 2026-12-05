using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.Logging.Abstractions;

namespace Oagents.Aspire.Hosting.Tests;

public sealed class OagentsClusterTests
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ASiloGetsOrleansSettingsTheJournalsAndNatsAndStartsOnceTheyreReady()
    {
        var builder = Builder();
        var redis = builder.AddRedis("redis");
        var nats = builder.AddNats("nats");
        var oagents = builder.AddOagents("oagents").WithClustering(redis).WithJournals(redis).WithNats(nats);

        var silo = builder.AddExecutable("silo", "dotnet", ".").WithReference(oagents);

        var environment = await EnvironmentOfAsync(silo.Resource);
        Assert.Equal("oagents", environment["Oagents__ClusterName"]);
        Assert.Equal("Redis", environment["Orleans__Clustering__ProviderType"]);
        Assert.Equal("redis", environment["Orleans__Clustering__ServiceKey"]);
        Assert.Equal("Redis", environment["Orleans__Journaling__Default__ProviderType"]);
        Assert.Equal("redis", environment["Orleans__Journaling__Default__ServiceKey"]);
        Assert.Equal("{redis.connectionString}", environment["ConnectionStrings__redis"]);
        Assert.Equal("{nats.connectionString}", environment["ConnectionStrings__nats"]);
        Assert.Contains("Orleans__ClusterId", environment.Keys);
        Assert.Contains("Orleans__ServiceId", environment.Keys);
        Assert.Contains("Orleans__Endpoints__SiloPort", environment.Keys);
        Assert.Contains("Orleans__Endpoints__GatewayPort", environment.Keys);

        // Redis, for both the membership and the journals, is waited for once.
        Assert.Equal(["nats", "redis"], WaitsOf(silo.Resource));
    }

    [Fact]
    public async Task AClientGetsTheMembershipAndNatsButNeitherJournalsNorEndpoints()
    {
        var builder = Builder();
        var redis = builder.AddRedis("redis");
        var journals = builder.AddRedis("journals");
        var nats = builder.AddNats("nats");
        var oagents = builder.AddOagents("oagents").WithClustering(redis).WithJournals(journals).WithNats(nats);

        var client = builder.AddExecutable("api", "dotnet", ".").WithReference(oagents.AsClient());

        var environment = await EnvironmentOfAsync(client.Resource);
        Assert.Equal("oagents", environment["Oagents__ClusterName"]);
        Assert.Equal("Redis", environment["Orleans__Clustering__ProviderType"]);
        Assert.Equal("{nats.connectionString}", environment["ConnectionStrings__nats"]);
        Assert.DoesNotContain(environment.Keys, key => key.StartsWith("Orleans__Journaling", StringComparison.Ordinal) || key.StartsWith("Orleans__Endpoints", StringComparison.Ordinal));
        Assert.DoesNotContain("ConnectionStrings__journals", environment.Keys);
        Assert.Equal(["nats", "redis"], WaitsOf(client.Resource));
    }

    [Fact]
    public async Task TheJournalsProviderIsTheOneAspiresOrleansIntegrationSeesAndWithoutJournalsTheSiloConfiguresItsOwn()
    {
        var builder = Builder();
        var redis = builder.AddRedis("redis");

        // A store that stands in for another, as Garnet does for Redis, says which provider it is, for the journals as for the membership.
        var standIn = builder.AddRedis("standin").WithOrleansProviderType("Garnet");
        var given = builder.AddOagents("given").WithClustering(redis).WithJournals(standIn);
        var none = builder.AddOagents("none").WithClustering(redis);

        var silo = builder.AddExecutable("silo", "dotnet", ".").WithReference(given);
        var other = builder.AddExecutable("other", "dotnet", ".").WithReference(none);

        var environment = await EnvironmentOfAsync(silo.Resource);
        Assert.Equal("Redis", environment["Orleans__Clustering__ProviderType"]);
        Assert.Equal("Garnet", environment["Orleans__Journaling__Default__ProviderType"]);
        Assert.Equal("standin", environment["Orleans__Journaling__Default__ServiceKey"]);
        Assert.Equal("{standin.connectionString}", environment["ConnectionStrings__standin"]);
        Assert.Equal(["redis", "standin"], WaitsOf(silo.Resource));
        Assert.DoesNotContain(await EnvironmentOfAsync(other.Resource), variable => variable.Key.StartsWith("Orleans__Journaling", StringComparison.Ordinal));
    }

    [Fact]
    public void AClusterNeedsAMembershipStoreAndANameThatItsServicesCanTakeAsTheirClusters()
    {
        var builder = Builder();
        var oagents = builder.AddOagents("oagents").WithJournals(builder.AddRedis("redis"));

        var silo = Assert.Throws<InvalidOperationException>(() => builder.AddExecutable("silo", "dotnet", ".").WithReference(oagents));
        Assert.Contains("WithClustering", silo.Message, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => builder.AddExecutable("api", "dotnet", ".").WithReference(oagents.AsClient()));

        // The runtime's cluster name is a DNS subdomain, which an Aspire resource's name, such as one with capitals, may not be.
        Assert.Throws<ArgumentException>(() => builder.AddOagents("Oagents"));
    }

    // An AppHost's model, which these tests inspect without running it.
    private static IDistributedApplicationBuilder Builder() =>
        DistributedApplication.CreateBuilder(new DistributedApplicationOptions { AssemblyName = typeof(OagentsClusterTests).Assembly.FullName, DisableDashboard = true });

    // The environment that a resource gets, as the AppHost publishes it: each value as an expression of what it refers to.
    private static async Task<IReadOnlyDictionary<string, string>> EnvironmentOfAsync(IResource resource)
    {
        var context = new DistributedApplicationExecutionContext(DistributedApplicationOperation.Publish);
        var configuration = await ExecutionConfigurationBuilder.Create(resource).WithEnvironmentVariablesConfig().BuildAsync(context, NullLogger.Instance, CancellationToken);
        return configuration.EnvironmentVariables.ToDictionary(variable => variable.Key, variable => variable.Value, StringComparer.Ordinal);
    }

    private static IReadOnlyList<string> WaitsOf(IResource resource) =>
        [.. resource.Annotations.OfType<WaitAnnotation>().Select(wait => wait.Resource.Name).Order(StringComparer.Ordinal)];
}
