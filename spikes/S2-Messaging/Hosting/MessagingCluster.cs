using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orleans.Configuration;
using Orleans.Durable.Journaling;
using Orleans.Durable.Journaling.Json;
using Orleans.Durable.Messaging.Configuration;
using Orleans.Hosting;
using Orleans.Providers;
using Orleans.Providers.Streams.Common;
using Orleans.Serialization;
using Orleans.Storage;
using Orleans.Streaming.NATS.Hosting;
using Orleans.Streams;
using Orleans.TestingHost;
using Spikes.Messaging.Durable;

namespace Spikes.Messaging.Hosting;

/// <summary>How the stream provider is set up.</summary>
public sealed record NatsSetup
{
    /// <summary>JetStream subject partitions, and Orleans queues: one pulling agent each.</summary>
    public int Partitions { get; init; } = 8;

    /// <summary>How long a pulling agent retries a failing delivery before it skips the event (Orleans default: one minute).</summary>
    public TimeSpan? MaxEventDeliveryTime { get; init; }

    /// <summary>How often an idle pulling agent polls its queue (Orleans default: 100 ms).</summary>
    public TimeSpan? QueuePollPeriod { get; init; }

    /// <summary>The pulling agent's cache, in messages (Orleans default: 4,096).</summary>
    public int? CacheSize { get; init; }

    /// <summary>Messages per fetch, which the provider also uses as the consumer's MaxAckPending (provider default: 100).</summary>
    public int? BatchSize { get; init; }
}

public sealed record ClusterSetup
{
    public int Silos { get; init; } = 3;

    public Action<DurableMessagingOptions>? Messaging { get; init; }

    /// <summary>Latency added to every journal write, to model a remote journal store.</summary>
    public TimeSpan JournalAppendLatency { get; init; }

    /// <summary>Adds the NATS JetStream stream provider; null leaves streams out.</summary>
    public NatsSetup? Nats { get; init; }
}

/// <summary>
/// An in-process cluster whose silos share one journal store and one grain store, as they would share durable storage,
/// so grains recover on a surviving silo when theirs crashes. Durable Jobs journal their shards in the shared store too.
/// </summary>
public sealed class MessagingCluster : IAsyncDisposable
{
    private MessagingCluster(InProcessTestCluster cluster, DeliveryProbe probe, SpikeSettings settings, bool usesNats)
    {
        Cluster = cluster;
        Probe = probe;
        Settings = settings;
        UsesNats = usesNats;
    }

    public InProcessTestCluster Cluster { get; }

    public IClusterClient Client => Cluster.Client!;

    public DeliveryProbe Probe { get; }

    public SpikeSettings Settings { get; }

    public bool UsesNats { get; }

    public JournalMeter Journal { get; } = new();

    public MessagingEventLog Events { get; } = new();

    public static async Task<MessagingCluster> StartAsync(ClusterSetup setup, CancellationToken cancellationToken)
    {
        var probe = new DeliveryProbe();
        var settings = new SpikeSettings { StreamProvider = $"s2{Guid.NewGuid():N}"[..14] };
        var journals = new VolatileJournalStorageProvider();
        var storage = setup.JournalAppendLatency > TimeSpan.Zero ? new LatencyJournalStorageProvider(journals, setup.JournalAppendLatency) : null;
        var grainStore = new SharedGrainStore();
        var clusterId = $"s2-{Guid.NewGuid():N}";
        var builder = new InProcessTestClusterBuilder((short)setup.Silos);
        builder.ConfigureClient(client => client
            .Configure<ClusterOptions>(options => (options.ClusterId, options.ServiceId) = (clusterId, clusterId)));
        builder.ConfigureSilo((_, silo) =>
        {
            silo.Configure<ClusterOptions>(options => (options.ClusterId, options.ServiceId) = (clusterId, clusterId));
            silo.AddJournaling();
            silo.UseInMemoryDurableJobs();
            silo.AddMessaging(options => setup.Messaging?.Invoke(options));
            silo.Services.AddMessageType<TopicEvent>(Subjects.TopicEvent);
            silo.Services.Configure<JsonJournalOptions>(options => options.AddTypeInfoResolver(SpikeJsonContext.Default));
            silo.Services.RemoveAll<IJournalStorageProvider>();
            silo.Services.RemoveAll<IJournalStorageCatalog>();
            if (storage is null)
            {
                silo.Services.AddSingleton<IJournalStorageProvider>(journals);
                silo.Services.AddSingleton<IJournalStorageCatalog>(journals);
            }
            else
            {
                silo.Services.AddSingleton<IJournalStorageProvider>(storage);
                silo.Services.AddSingleton<IJournalStorageCatalog>(storage);
            }

            silo.Services.AddSingleton(probe);
            silo.Services.AddSingleton(settings);
            silo.Services.AddKeyedSingleton<IGrainStorage>(
                "PubSubStore", (services, _) => new SharedGrainStorage(grainStore, services.GetRequiredService<Serializer>()));
            if (setup.Nats is { } nats)
            {
                silo.AddNatsStreams(settings.StreamProvider, (SiloNatsStreamConfigurator configurator) =>
                {
                    configurator.ConfigureNats(optionsBuilder => optionsBuilder.Configure(natsOptions =>
                    {
                        natsOptions.StreamName = settings.StreamProvider;
                        natsOptions.PartitionCount = nats.Partitions;
                        natsOptions.NatsClientOptions = NatsServer.ClientOptions;
                        natsOptions.BatchSize = nats.BatchSize ?? natsOptions.BatchSize;
                    }));
                    configurator.ConfigurePartitioning(nats.Partitions);
                    if (nats.CacheSize is { } cacheSize)
                    {
                        configurator.ConfigureCache(cacheSize);
                    }

                    configurator.ConfigurePullingAgent(optionsBuilder => optionsBuilder.Configure(agent =>
                    {
                        agent.MaxEventDeliveryTime = nats.MaxEventDeliveryTime ?? agent.MaxEventDeliveryTime;
                        agent.GetQueueMsgsTimerPeriod = nats.QueuePollPeriod ?? agent.GetQueueMsgsTimerPeriod;
                    }));
                });
            }
        });

        var cluster = builder.Build();
        await cluster.DeployAsync(cancellationToken);
        return new MessagingCluster(cluster, probe, settings, setup.Nats is not null);
    }

    /// <summary>The silo which hosts <paramref name="grain"/>'s activation, if it has one.</summary>
    public InProcessSiloHandle? HostOf(IAddressable grain) =>
        Cluster.TryGetGrainContext(grain.GetGrainId(), out var context)
            ? Cluster.Silos.SingleOrDefault(silo => silo.SiloAddress.Equals(context.Address.SiloAddress))
            : null;

    /// <summary>How many pulling agents of the stream provider each silo runs.</summary>
    public async Task<Dictionary<InProcessSiloHandle, int>> PullingAgentsAsync()
    {
        var agents = new Dictionary<InProcessSiloHandle, int>();
        foreach (var silo in Cluster.Silos)
        {
            var provider = (IControllable)silo.ServiceProvider.GetRequiredKeyedService<IStreamProvider>(Settings.StreamProvider);
            agents[silo] = (int)(await provider.ExecuteCommand((int)PersistentStreamProviderCommand.GetNumberRunningAgents, null!))!;
        }

        return agents;
    }

    public async ValueTask DisposeAsync()
    {
        Events.Dispose();
        Journal.Dispose();
        await Cluster.DisposeAsync();
        if (UsesNats)
        {
            await NatsServer.DeleteStreamAsync(Settings.StreamProvider);
        }
    }
}
