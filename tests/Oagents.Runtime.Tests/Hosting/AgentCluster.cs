using System.Buffers;
using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Oagents.Hosting;
using Oagents.Runtime.Tests.Agents;
using Orleans.Configuration;
using Orleans.Durable.Journaling;
using Orleans.Durable.Journaling.Json;
using Orleans.Hosting;
using Orleans.TestingHost;

namespace Oagents.Runtime.Tests.Hosting;

/// <summary>
/// An in-process cluster whose silos share one journal store, as they would share durable storage, so an agent recovers on
/// a surviving silo when its own goes away. The store records every journal write.
/// </summary>
public sealed class AgentCluster : IAsyncDisposable
{
    public const string ClusterName = "test";

    private AgentCluster(InProcessTestCluster cluster, JournalRecorder journals, TestHooks hooks)
    {
        Cluster = cluster;
        Journals = journals;
        Hooks = hooks;
    }

    public InProcessTestCluster Cluster { get; }

    public JournalRecorder Journals { get; }

    public TestHooks Hooks { get; }

    public IClusterClient Client => Cluster.Client;

    public IAgentClient Agents => Client.ServiceProvider.GetRequiredService<IAgentClient>();

    public IAgentIdResolver Resolver => Client.ServiceProvider.GetRequiredService<IAgentIdResolver>();

    public static async Task<AgentCluster> StartAsync(CancellationToken cancellationToken, IDeclarativeAgentTypes? declarativeTypes = null)
    {
        var journals = new JournalRecorder(new VolatileJournalStorageProvider());
        var hooks = new TestHooks();
        var clusterId = $"oagents-{Guid.NewGuid():N}";
        var builder = new InProcessTestClusterBuilder(1);
        builder.ConfigureSilo((_, silo) =>
        {
            silo.Configure<ClusterOptions>(options => (options.ClusterId, options.ServiceId) = (clusterId, clusterId));
            silo.AddOagents(Configure);
            silo.UseInMemoryDurableJobs();
            silo.UseJsonJournalFormat(TestJsonContext.Default);

            // One store, which records each write.
            silo.Services.RemoveAll<IJournalStorageProvider>();
            silo.Services.RemoveAll<IJournalStorageCatalog>();
            silo.Services.AddSingleton<IJournalStorageProvider>(journals);
            silo.Services.AddSingleton<IJournalStorageCatalog>(journals);
            silo.Services.AddSingleton(hooks);
        });
        builder.ConfigureClient(client =>
        {
            client.Configure<ClusterOptions>(options => (options.ClusterId, options.ServiceId) = (clusterId, clusterId));
            if (declarativeTypes is not null)
            {
                client.Services.AddSingleton(declarativeTypes);
            }

            client.AddOagents(Configure);
        });

        var cluster = builder.Build();
        await cluster.DeployAsync(cancellationToken);
        return new AgentCluster(cluster, journals, hooks);
    }

    public static void Configure(OagentsOptions options)
    {
        options.ClusterName = ClusterName;
        options
            .AddEventType(EventTypes.OrderPlaced, TestJsonContext.Default.OrderPlaced)
            .AddEventType(EventTypes.InvoiceIssued, TestJsonContext.Default.InvoiceIssued)
            .AddEventType(EventTypes.Reminded, TestJsonContext.Default.Reminded)
            .AddEventType(EventTypes.Audited, TestJsonContext.Default.Audited)
            .Subscribe(EventTypes.InvoiceIssued, "ledger");
    }

    /// <summary>The journal writes of an agent's grain, in order.</summary>
    public IReadOnlyList<string> JournalOf(AgentId agent) => Journals.WritesOf(JournalId.FromGrainId(Resolver.GetGrainId(agent)));

    public ValueTask DisposeAsync() => Cluster.DisposeAsync();
}

/// <summary>Records every journal append, by journal, as the UTF-8 text that the JSON journal writes.</summary>
public sealed class JournalRecorder(VolatileJournalStorageProvider inner) : IJournalStorageProvider, IJournalStorageCatalog
{
    private readonly ConcurrentDictionary<JournalId, ConcurrentQueue<string>> _writes = new();

    public IReadOnlyList<string> WritesOf(JournalId journal) => _writes.TryGetValue(journal, out var writes) ? [.. writes] : [];

    public IJournalStorage CreateStorage(JournalId journalId) =>
        new Storage(inner.CreateStorage(journalId), _writes.GetOrAdd(journalId, _ => new ConcurrentQueue<string>()));

    public IAsyncEnumerable<JournalCatalogEntry> ListAsync(JournalCatalogListOptions? options = null, CancellationToken cancellationToken = default) =>
        inner.ListAsync(options, cancellationToken);

    private sealed class Storage(IJournalStorage inner, ConcurrentQueue<string> writes) : IJournalStorage
    {
        public bool IsCompactionRequested => inner.IsCompactionRequested;

        public ValueTask ReadAsync(IJournalStorageConsumer consumer, CancellationToken cancellationToken) => inner.ReadAsync(consumer, cancellationToken);

        public async ValueTask AppendAsync(ReadOnlySequence<byte> value, CancellationToken cancellationToken)
        {
            await inner.AppendAsync(value, cancellationToken);
            writes.Enqueue(System.Text.Encoding.UTF8.GetString(value.ToArray()));
        }

        public ValueTask ReplaceAsync(ReadOnlySequence<byte> value, CancellationToken cancellationToken) => inner.ReplaceAsync(value, cancellationToken);

        public ValueTask DeleteAsync(CancellationToken cancellationToken) => inner.DeleteAsync(cancellationToken);

        public ValueTask<bool> CreateIfNotExistsAsync(IReadOnlyDictionary<string, string>? metadata = null, CancellationToken cancellationToken = default) =>
            inner.CreateIfNotExistsAsync(metadata, cancellationToken);

        public ValueTask<IJournalMetadata?> GetMetadataAsync(CancellationToken cancellationToken = default) => inner.GetMetadataAsync(cancellationToken);

        public ValueTask<IJournalMetadata?> UpdateMetadataAsync(
            IReadOnlyDictionary<string, string>? set = null,
            IEnumerable<string>? remove = null,
            string? expectedETag = null,
            CancellationToken cancellationToken = default) =>
            inner.UpdateMetadataAsync(set, remove, expectedETag, cancellationToken);
    }
}

/// <summary>What the tests tell the agents to do, and what the agents report back outside their state.</summary>
public sealed class TestHooks
{
    private readonly ConcurrentDictionary<string, int> _attempts = new(StringComparer.Ordinal);

    /// <summary>Orders whose first billing attempt changes state, stages events, and then throws.</summary>
    public ConcurrentDictionary<string, bool> FailFirstAttempt { get; } = new(StringComparer.Ordinal);

    /// <summary>Holds the gated agent's activation, so that the events sent to it stay in their senders' outboxes.</summary>
    public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Set when the starter agent's first attempt has staged an event and awaits.</summary>
    public TaskCompletionSource StarterWaiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>When the slow agent's handlers start and end.</summary>
    public ConcurrentQueue<string> Timeline { get; } = new();

    /// <summary>Counts an attempt to handle an event, and returns its number.</summary>
    public int Attempt(string agent, string eventId) => _attempts.AddOrUpdate($"{agent} {eventId}", 1, static (_, count) => count + 1);

    public int AttemptsOf(string agent, string eventId) => _attempts.TryGetValue($"{agent} {eventId}", out var count) ? count : 0;
}
