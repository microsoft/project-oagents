using System.Text.Encodings.Web;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orleans.Configuration;
using Orleans.Durable.Journaling;
using Orleans.Durable.Journaling.Json;
using Orleans.Hosting;
using Orleans.TestingHost;
using Spikes.Declarative.Agents;
using Spikes.Declarative.Definitions;
using Spikes.Declarative.Registry;
using Spikes.Streaming.Hosting;

namespace Spikes.Declarative.Hosting;

public sealed record DeclarativeSetup
{
    public int Silos { get; init; } = 2;

    /// <summary>The journal's JSON contracts: by default the grains' types and the state manager's own.</summary>
    public IJsonTypeInfoResolver JournalTypes { get; init; } = DeclarativeJournalContext.Default;

    /// <summary>Journals non-ASCII characters as UTF-8, rather than as the \uXXXX escapes that the default encoder writes.</summary>
    public bool RelaxedJournalEscaping { get; init; }
}

/// <summary>
/// An in-process cluster whose silos share one journal store, as they would share durable storage, so registries and
/// sessions recover on the surviving silos when a silo crashes. The model is scripted and shared by every silo.
/// </summary>
public sealed class DeclarativeCluster : IAsyncDisposable
{
    private DeclarativeCluster(InProcessTestCluster cluster, ScriptedChatClient model)
    {
        Cluster = cluster;
        Model = model;
    }

    public InProcessTestCluster Cluster { get; }

    public IClusterClient Client => Cluster.Client!;

    public ScriptedChatClient Model { get; }

    public JournalMeter Journal { get; } = new();

    public static Task<DeclarativeCluster> StartAsync(int silos, CancellationToken cancellationToken) =>
        StartAsync(new DeclarativeSetup { Silos = silos }, cancellationToken);

    public static async Task<DeclarativeCluster> StartAsync(DeclarativeSetup setup, CancellationToken cancellationToken)
    {
        var journals = new VolatileJournalStorageProvider();
        var model = new ScriptedChatClient();
        var clusterId = $"s5-{Guid.NewGuid():N}";
        var builder = new InProcessTestClusterBuilder((short)setup.Silos);
        builder.ConfigureClient(client => client.Configure<ClusterOptions>(options => (options.ClusterId, options.ServiceId) = (clusterId, clusterId)));
        builder.ConfigureSilo((_, silo) =>
        {
            silo.Configure<ClusterOptions>(options => (options.ClusterId, options.ServiceId) = (clusterId, clusterId));
            silo.AddJournaling();
            silo.Services.Configure<JsonJournalOptions>(options =>
            {
                options.AddTypeInfoResolver(setup.JournalTypes);
                if (setup.RelaxedJournalEscaping)
                {
                    options.SerializerOptions.Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping;
                }
            });
            silo.Services.RemoveAll<IJournalStorageProvider>();
            silo.Services.RemoveAll<IJournalStorageCatalog>();
            silo.Services.AddSingleton<IJournalStorageProvider>(journals);
            silo.Services.AddSingleton<IJournalStorageCatalog>(journals);
            silo.Services.TryAddSingleton(TimeProvider.System);
            silo.Services.AddSingleton<RuntimeCatalog>();
            silo.Services.AddSingleton<DefinitionValidator>();
            silo.Services.AddSingleton<AgentFactory>();
            silo.Services.AddSingleton<DeclarativeMeter>();
            silo.Services.AddSingleton<IChatClient>(model);
        });

        var cluster = builder.Build();
        await cluster.DeployAsync(cancellationToken);
        return new DeclarativeCluster(cluster, model);
    }

    public Task<Registration> RegisterAsync(string text, string sourceName, bool activate = true) =>
        Client.Definitions().RegisterAsync(text, sourceName, activate);

    public Task<Registration> RegisterExampleAsync(string fileName, bool activate = true) =>
        RegisterAsync(Examples.Read(fileName), fileName, activate);

    public IDefinitionRegistryGrain Registry(string name) => Client.Agent(name);

    public IDeclarativeAgentGrain Agent(string type, string key) => Client.GetGrain<IDeclarativeAgentGrain>(AgentKey.Create(type, key).ToString());

    /// <summary>The silo which hosts <paramref name="grain"/>'s activation, if it has one.</summary>
    public InProcessSiloHandle? HostOf(IAddressable grain) =>
        Cluster.TryGetGrainContext(grain.GetGrainId(), out var context)
            ? Cluster.Silos.SingleOrDefault(silo => silo.SiloAddress.Equals(context.Address.SiloAddress))
            : null;

    /// <summary>Kills the silo which hosts <paramref name="grain"/>, without any shutdown, and waits for membership to notice.</summary>
    public async Task<InProcessSiloHandle> KillHostOfAsync(IAddressable grain, CancellationToken cancellationToken)
    {
        var host = HostOf(grain) ?? throw new InvalidOperationException($"{grain.GetGrainId()} has no activation.");
        await Cluster.KillSiloAsync(host, cancellationToken);
        await Cluster.WaitForLivenessToStabilizeAsync(didKill: true);
        return host;
    }

    /// <summary>How many times each silo built an agent from a definition.</summary>
    public int AgentBuilds => Cluster.Silos.Sum(silo => silo.ServiceProvider.GetRequiredService<AgentFactory>().Builds);

    public async ValueTask DisposeAsync()
    {
        Journal.Dispose();
        await Cluster.DisposeAsync();
    }
}

/// <summary>The example definitions, copied next to the tests.</summary>
public static class Examples
{
    public const string TranslatorV1 = "translator-v1.yaml";
    public const string TranslatorV2 = "translator-v2.yaml";

    public static string Read(string fileName) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "examples", fileName));
}
