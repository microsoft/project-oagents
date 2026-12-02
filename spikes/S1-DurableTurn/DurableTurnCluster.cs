using System.Collections.Concurrent;
using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orleans.Configuration;
using Orleans.Durable.Journaling;
using Orleans.Durable.Tasks;
using Orleans.Durable.Tasks.Diagnostics;
using Orleans.Hosting;
using Orleans.Serialization;
using Orleans.TestingHost;

namespace Spikes.DurableTurn;

/// <summary>
/// A two-silo in-process cluster whose silos share one journal store, as they would share durable storage, so a grain
/// recovers on the surviving silo when its silo crashes.
/// </summary>
public sealed class DurableTurnCluster : IAsyncDisposable
{
    private readonly IDisposable _events;

    private DurableTurnCluster(ScriptedChatClient chatClient, SpikeTools tools, VolatileJournalStorageProvider journals, InProcessTestCluster cluster)
    {
        ChatClient = chatClient;
        Tools = tools;
        Journals = journals;
        Cluster = cluster;
        _events = DurableTaskEvents.AllEvents.Subscribe(new EventRecorder(Events));
    }

    public ScriptedChatClient ChatClient { get; }

    public SpikeTools Tools { get; }

    public InProcessTestCluster Cluster { get; }

    public IClusterClient Client => Cluster.Client!;

    /// <summary>The journal store which every silo uses.</summary>
    public VolatileJournalStorageProvider Journals { get; }

    /// <summary>Durable task transitions, in the order the silos staged them.</summary>
    public ConcurrentQueue<DurableTaskEvents.DurableTaskEvent> Events { get; } = new();

    public static async Task<DurableTurnCluster> StartAsync(ScriptedChatClient chatClient, CancellationToken cancellationToken)
    {
        var tools = new SpikeTools();
        var journals = new VolatileJournalStorageProvider();
        var clusterId = $"s1-{Guid.NewGuid():N}";
        var builder = new InProcessTestClusterBuilder(2);
        builder.ConfigureClient(client => client
            .AddDurableTasks()
            .Configure<ClusterOptions>(options => (options.ClusterId, options.ServiceId) = (clusterId, clusterId)));
        builder.ConfigureSilo((_, silo) =>
        {
            silo.Configure<ClusterOptions>(options => (options.ClusterId, options.ServiceId) = (clusterId, clusterId));
            silo.AddJournaling();
            silo.UseInMemoryDurableJobs();
            silo.AddDurableTasks(options => options.RunnableExecutionWakeupDelay = TimeSpan.FromSeconds(1));
            silo.Services.RemoveAll<IJournalStorageProvider>();
            silo.Services.RemoveAll<IJournalStorageCatalog>();
            silo.Services.AddSingleton<IJournalStorageProvider>(journals);
            silo.Services.AddSingleton<IJournalStorageCatalog>(journals);
            silo.Services.AddSingleton<IChatClient>(chatClient);
            silo.Services.AddSingleton(tools);

            // Step results are Orleans-serialized: Microsoft.Extensions.AI types go through System.Text.Json.
            silo.Services.AddSerializer(serializer => serializer.AddJsonSerializer(
                type => type.Namespace == typeof(ChatResponse).Namespace,
                AIJsonUtilities.DefaultOptions));
        });

        var cluster = builder.Build();
        await cluster.DeployAsync(cancellationToken);
        return new DurableTurnCluster(chatClient, tools, journals, cluster);
    }

    /// <summary>The silo which hosts <paramref name="grain"/>'s activation.</summary>
    public InProcessSiloHandle HostOf(IAddressable grain)
    {
        if (!Cluster.TryGetGrainContext(grain.GetGrainId(), out var context))
        {
            throw new InvalidOperationException($"{grain.GetGrainId()} has no activation.");
        }

        return Cluster.Silos.Single(silo => silo.SiloAddress.Equals(context.Address.SiloAddress));
    }

    /// <summary>Reads <paramref name="grain"/>'s journal as text (JSON Lines).</summary>
    public async Task<string> ReadJournalAsync(IAddressable grain, CancellationToken cancellationToken)
    {
        var reader = new JournalText();
        await Journals.CreateStorage(JournalId.FromGrainId(grain.GetGrainId())).ReadAsync(reader, cancellationToken);
        return reader.ToString();
    }

    public async ValueTask DisposeAsync()
    {
        Tools.ReleaseHeldCalls();
        _events.Dispose();
        await Cluster.DisposeAsync();
    }

    private sealed class EventRecorder(ConcurrentQueue<DurableTaskEvents.DurableTaskEvent> events) : IObserver<DurableTaskEvents.DurableTaskEvent>
    {
        public void OnNext(DurableTaskEvents.DurableTaskEvent value) => events.Enqueue(value);

        public void OnError(Exception error)
        {
        }

        public void OnCompleted()
        {
        }
    }

    private sealed class JournalText : IJournalStorageConsumer
    {
        private readonly MemoryStream _bytes = new();

        public void Read(JournalBufferReader buffer, IJournalMetadata? metadata)
        {
            var bytes = buffer.ToArray();
            _bytes.Write(bytes);
            buffer.Skip(bytes.Length);
        }

        public override string ToString() => Encoding.UTF8.GetString(_bytes.ToArray());
    }
}
