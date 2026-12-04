using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Oagents.Hosting;
using Oagents.Runtime.Tests.Agents;
using Orleans.Configuration;
using Orleans.Durable.Journaling;
using Orleans.Durable.Journaling.Json;
using Orleans.Durable.Messaging;
using Orleans.Durable.Messaging.Configuration;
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

    /// <param name="messaging">Configures durable messaging after Oagents does, as an application would.</param>
    /// <param name="oagents">Configures Oagents in the silos and the client, after the tests' own configuration.</param>
    public static async Task<AgentCluster> StartAsync(
        CancellationToken cancellationToken,
        IDeclarativeAgentTypes? declarativeTypes = null,
        short silos = 1,
        Action<DurableMessagingOptions>? messaging = null,
        Action<OagentsOptions>? oagents = null)
    {
        void ConfigureAll(OagentsOptions options)
        {
            Configure(options);
            oagents?.Invoke(options);
        }

        var journals = new JournalRecorder(new VolatileJournalStorageProvider());
        var hooks = new TestHooks();
        var clusterId = $"oagents-{Guid.NewGuid():N}";
        var builder = new InProcessTestClusterBuilder(silos);
        builder.ConfigureSilo((_, silo) =>
        {
            silo.Configure<ClusterOptions>(options => (options.ClusterId, options.ServiceId) = (clusterId, clusterId));
            silo.AddOagents(ConfigureAll);
            if (messaging is not null)
            {
                silo.Services.Configure(messaging);
            }

            silo.AddIncomingGrainCallFilter(async context =>
            {
                if (context.InterfaceMethod?.DeclaringType != typeof(ISubscriptionRegistry))
                {
                    await context.Invoke();
                    return;
                }

                hooks.RegistryCalls.AddOrUpdate(context.InterfaceMethod.Name, 1, static (_, count) => count + 1);
                if (context.InterfaceMethod.Name != nameof(ISubscriptionRegistry.WaitForChangeAsync))
                {
                    await context.Invoke();
                    return;
                }

                var version = (long)context.Request.GetArgument(1)!;
                var started = Stopwatch.GetTimestamp();
                hooks.RegistryWaitsRunning.AddOrUpdate(version, 1, static (_, count) => count + 1);
                try
                {
                    await context.Invoke();
                }
                finally
                {
                    hooks.RegistryWaitsRunning.AddOrUpdate(version, 0, static (_, count) => count - 1);
                }

                hooks.RegistryWaits.Enqueue(((TimeSpan)context.Request.GetArgument(2)!, Stopwatch.GetElapsedTime(started)));
            });
            silo.AddIncomingGrainCallFilter(async context =>
            {
                if (!hooks.Withheld.IsEmpty
                    && context.InterfaceMethod?.DeclaringType == typeof(IMessagingExtension)
                    && context.Request.GetArgument(0) is InboxMessage message
                    && message.Envelope.Subject == AgentEventProtobufFormat.MediaType)
                {
                    var @event = AgentEventProtobufFormat.Deserialize(message.Envelope.Payload);
                    if (hooks.Withheld.Values.Any(withhold => withhold(context.TargetId, @event)))
                    {
                        throw new InvalidOperationException($"The test withholds event '{@event.Id}' from '{context.TargetId}'.");
                    }
                }

                await context.Invoke();
            });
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

            client.AddOagents(ConfigureAll);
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
            .AddEventType(EventTypes.StepTaken, TestJsonContext.Default.Step)
            .AddEventType(EventTypes.TickCounted, TestJsonContext.Default.Tick)
            .AddOrderedTopic(EventTypes.StepTaken)
            .Subscribe(EventTypes.InvoiceIssued, "ledger")
            .SetRetryPolicy("flaky", new RetryPolicy { MaxAttempts = 3, MaxDelay = TimeSpan.FromSeconds(1) })
            .SetRetryPolicy("flaky", EventTypes.Audited, RetryPolicy.None)
            .SetRetryPolicy("conflicting", new RetryPolicy { MaxAttempts = 2 })
            .SetRetryPolicy("patient", RetryPolicy.None);
    }

    /// <summary>The routing tables of every process: each silo's, then the client's.</summary>
    internal IReadOnlyList<RoutingTables> RoutingTables =>
        [.. Cluster.Silos.Select(silo => silo.ServiceProvider.GetRequiredService<RoutingTables>()), Client.ServiceProvider.GetRequiredService<RoutingTables>()];

    /// <summary>The journal writes of an agent's grain, in order.</summary>
    public IReadOnlyList<string> JournalOf(AgentId agent) => Journals.WritesOf(JournalId.FromGrainId(Resolver.GetGrainId(agent)));

    public ValueTask DisposeAsync() => Cluster.DisposeAsync();
}

/// <summary>Records every journal append, by journal, as the UTF-8 text that the JSON journal writes.</summary>
public sealed class JournalRecorder(VolatileJournalStorageProvider inner) : IJournalStorageProvider, IJournalStorageCatalog
{
    private readonly ConcurrentDictionary<JournalId, ConcurrentQueue<string>> _writes = new();
    private readonly ConcurrentDictionary<JournalId, ConcurrentQueue<string>> _snapshots = new();

    /// <summary>Journals whose next append fails, as it would while the store is unavailable.</summary>
    public ConcurrentDictionary<JournalId, bool> FailNextAppend { get; } = new();

    public IReadOnlyList<string> WritesOf(JournalId journal) => _writes.TryGetValue(journal, out var writes) ? [.. writes] : [];

    /// <summary>The snapshots that replaced a journal, in order, as the UTF-8 text that the JSON journal writes.</summary>
    public IReadOnlyList<string> SnapshotsOf(JournalId journal) => _snapshots.TryGetValue(journal, out var snapshots) ? [.. snapshots] : [];

    public IJournalStorage CreateStorage(JournalId journalId) => new Storage(
        inner.CreateStorage(journalId),
        _writes.GetOrAdd(journalId, _ => new ConcurrentQueue<string>()),
        _snapshots.GetOrAdd(journalId, _ => new ConcurrentQueue<string>()),
        () => FailNextAppend.TryRemove(journalId, out _));

    public IAsyncEnumerable<JournalCatalogEntry> ListAsync(JournalCatalogListOptions? options = null, CancellationToken cancellationToken = default) =>
        inner.ListAsync(options, cancellationToken);

    private sealed class Storage(IJournalStorage inner, ConcurrentQueue<string> writes, ConcurrentQueue<string> snapshots, Func<bool> failNext) : IJournalStorage
    {
        public bool IsCompactionRequested => inner.IsCompactionRequested;

        public ValueTask ReadAsync(IJournalStorageConsumer consumer, CancellationToken cancellationToken) => inner.ReadAsync(consumer, cancellationToken);

        public async ValueTask AppendAsync(ReadOnlySequence<byte> value, CancellationToken cancellationToken)
        {
            if (failNext())
            {
                throw new IOException("The journal store is unavailable.");
            }

            await inner.AppendAsync(value, cancellationToken);
            writes.Enqueue(System.Text.Encoding.UTF8.GetString(value.ToArray()));
        }

        public async ValueTask ReplaceAsync(ReadOnlySequence<byte> value, CancellationToken cancellationToken)
        {
            await inner.ReplaceAsync(value, cancellationToken);
            snapshots.Enqueue(System.Text.Encoding.UTF8.GetString(value.ToArray()));
        }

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
    private int _counted;

    /// <summary>Orders whose first billing attempt changes state, stages events, and then throws.</summary>
    public ConcurrentDictionary<string, bool> FailFirstAttempt { get; } = new(StringComparer.Ordinal);

    /// <summary>Holds the gated agent's activation, so that the events sent to it stay in their senders' outboxes.</summary>
    public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Set when the starter agent's first attempt has staged an event and awaits.</summary>
    public TaskCompletionSource StarterWaiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The calls each method of the subscription registry received, on every silo.</summary>
    public ConcurrentDictionary<string, int> RegistryCalls { get; } = new(StringComparer.Ordinal);

    /// <summary>The waits for a change running at the subscription registry, by the version that each waits to pass.</summary>
    public ConcurrentDictionary<long, int> RegistryWaitsRunning { get; } = new();

    /// <summary>The waits for a change that the subscription registry ended: the longest each asked for, and how long it took.</summary>
    public ConcurrentQueue<(TimeSpan MaxWait, TimeSpan Took)> RegistryWaits { get; } = new();

    /// <summary>
    /// Deliveries that fail, before they reach their receiver's inbox, while any of these says so: the sender's outbox retries
    /// them later. Each test names its own.
    /// </summary>
    public ConcurrentDictionary<string, Func<GrainId, AgentEvent, bool>> Withheld { get; } = new(StringComparer.Ordinal);

    /// <summary>Set when a recorder handles tick 0, which waits until <see cref="Unjammed"/>.</summary>
    public TaskCompletionSource RecorderJammed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The steps that the recorder fails, by its key and the step's number: how many attempts fail.</summary>
    public ConcurrentDictionary<string, int> FailingSteps { get; } = new(StringComparer.Ordinal);

    /// <summary>Each attempt the flaky agent makes at a note: the attempt's number, and when it started.</summary>
    public ConcurrentQueue<(string Note, int Attempt, DateTimeOffset At)> FlakyAttempts { get; } = new();

    /// <summary>Notes that the flaky agent handles from now on, whatever they ask it to do.</summary>
    public ConcurrentDictionary<string, bool> Healed { get; } = new(StringComparer.Ordinal);

    /// <summary>Set when the patient agent's first run waits.</summary>
    public TaskCompletionSource PatientWaiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Lets the jammed agent's handlers go on.</summary>
    public TaskCompletionSource Unjammed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Gets how many events the counting agent has handled.</summary>
    public int Counted => Volatile.Read(ref _counted);

    public void Count() => Interlocked.Increment(ref _counted);

    /// <summary>When the slow agent's handlers start and end.</summary>
    public ConcurrentQueue<string> Timeline { get; } = new();

    /// <summary>Counts an attempt to handle an event, and returns its number.</summary>
    public int Attempt(string agent, string eventId) => _attempts.AddOrUpdate($"{agent} {eventId}", 1, static (_, count) => count + 1);

    public int AttemptsOf(string agent, string eventId) => _attempts.TryGetValue($"{agent} {eventId}", out var count) ? count : 0;
}
