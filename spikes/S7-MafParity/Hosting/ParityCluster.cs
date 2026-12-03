using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orleans.Configuration;
using Orleans.Durable.Journaling;
using Orleans.Durable.Journaling.Json;
using Orleans.Durable.Tasks.Diagnostics;
using Orleans.Hosting;
using Orleans.TestingHost;
using Spikes.MafParity.Agents;
using Spikes.MafParity.Scenarios;
using Spikes.MafParity.Workflows;

namespace Spikes.MafParity.Hosting;

/// <summary>JSON contracts of the journaled logs: the JSON journal format resolves types through generated contexts.</summary>
[JsonSerializable(typeof(ConversationEntry))]
[JsonSerializable(typeof(WorkflowEvent))]
[JsonSerializable(typeof(ReviewFeedback))]
internal sealed partial class ParityJsonContext : JsonSerializerContext;

/// <summary>
/// A two-silo in-process cluster whose silos share one journal store, as they would share durable storage, so agents and
/// workflows recover on the surviving silo when theirs crashes. The model, the agents' tools and the external services are
/// shared too, so their records survive a crash.
/// </summary>
public sealed class ParityCluster : IAsyncDisposable
{
    private readonly IDisposable _events;

    private ParityCluster(ScriptedModel model, ContentServices content, TravelTools travel, ToolProbe probe, InProcessTestCluster cluster)
    {
        Model = model;
        Content = content;
        Travel = travel;
        Probe = probe;
        Cluster = cluster;
        _events = DurableTaskEvents.AllEvents.Subscribe(new EventRecorder(Events));
    }

    public ScriptedModel Model { get; }

    public ContentServices Content { get; }

    public TravelTools Travel { get; }

    public ToolProbe Probe { get; }

    public InProcessTestCluster Cluster { get; }

    public IClusterClient Client => Cluster.Client!;

    /// <summary>Durable task transitions, in the order the silos staged them.</summary>
    public ConcurrentQueue<DurableTaskEvents.DurableTaskEvent> Events { get; } = new();

    public static async Task<ParityCluster> StartAsync(CancellationToken cancellationToken)
    {
        var model = new ScriptedModel();
        var content = new ContentServices();
        var travel = new TravelTools();
        var probe = new ToolProbe();
        var catalog = ScenarioAgents.Catalog(travel);
        var journals = new VolatileJournalStorageProvider();
        var clusterId = $"s7-{Guid.NewGuid():N}";
        var builder = new InProcessTestClusterBuilder(2);
        builder.ConfigureClient(client => client
            .AddDurableTasks()
            .Configure<ClusterOptions>(options => (options.ClusterId, options.ServiceId) = (clusterId, clusterId)));
        builder.ConfigureSilo((_, silo) =>
        {
            silo.Configure<ClusterOptions>(options => (options.ClusterId, options.ServiceId) = (clusterId, clusterId));
            silo.AddJournaling();
            silo.UseInMemoryDurableJobs();

            // A runnable turn or workflow whose silo died resumes within a second, rather than the default 30 s.
            silo.AddDurableTasks(options => options.RunnableExecutionWakeupDelay = TimeSpan.FromSeconds(1));
            silo.Services.Configure<JsonJournalOptions>(options => options.AddTypeInfoResolver(ParityJsonContext.Default));
            silo.Services.RemoveAll<IJournalStorageProvider>();
            silo.Services.RemoveAll<IJournalStorageCatalog>();
            silo.Services.AddSingleton<IJournalStorageProvider>(journals);
            silo.Services.AddSingleton<IJournalStorageCatalog>(journals);
            silo.Services.AddSingleton<IChatClient>(model);
            silo.Services.AddSingleton(catalog);
            silo.Services.AddSingleton(content);
            silo.Services.AddSingleton(probe);
        });

        var cluster = builder.Build();
        await cluster.DeployAsync(cancellationToken);
        return new ParityCluster(model, content, travel, probe, cluster);
    }

    public IAgentGrain Agent(string agent, string session) => Client.GetGrain<IAgentGrain>(AgentGrain.KeyOf(agent, session));

    public IContentWorkflowGrain Workflow(string workflowId) => Client.GetGrain<IContentWorkflowGrain>(workflowId);

    /// <summary>The silo which hosts <paramref name="grain"/>'s activation, if it has one.</summary>
    public InProcessSiloHandle? HostOf(IAddressable grain) =>
        Cluster.TryGetGrainContext(grain.GetGrainId(), out var context)
            ? Cluster.Silos.SingleOrDefault(silo => silo.SiloAddress.Equals(context.Address.SiloAddress))
            : null;

    /// <summary>Kills the silo which hosts <paramref name="grain"/>, as a crash would, and waits for the cluster to notice.</summary>
    public async Task<InProcessSiloHandle> CrashHostOfAsync(IAddressable grain, CancellationToken cancellationToken)
    {
        var silo = HostOf(grain) ?? throw new InvalidOperationException($"{grain.GetGrainId()} has no activation.");
        await Cluster.KillSiloAsync(silo, cancellationToken);
        await Cluster.WaitForLivenessToStabilizeAsync(didKill: true);
        return silo;
    }

    /// <summary>Polls a workflow's progress until it satisfies <paramref name="condition"/>.</summary>
    public async Task<WorkflowProgress> WaitForProgressAsync(string workflowId, Func<WorkflowProgress, bool> condition, CancellationToken cancellationToken)
    {
        while (true)
        {
            var progress = await Workflow(workflowId).GetProgressAsync();
            if (condition(progress))
            {
                return progress;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(20), cancellationToken);
        }
    }

    /// <summary>
    /// Waits, without calling the workflow's grain, until its run completes: the runtime's diagnostic events report it, so the
    /// wait can't be what activates the grain.
    /// </summary>
    public Task WaitForRunToEndAsync(IContentWorkflowGrain workflow, CancellationToken cancellationToken) =>
        WaitForTaskResultAsync(workflow, ContentWorkflowGrain.RunId, cancellationToken);

    /// <summary>Waits until the runtime stages a result for <paramref name="taskId"/> on <paramref name="grain"/>.</summary>
    public async Task WaitForTaskResultAsync(IAddressable grain, string taskId, CancellationToken cancellationToken)
    {
        while (!Events.OfType<DurableTaskEvents.TaskCompleted>().Any(completed =>
            completed.GrainContext.GrainId == grain.GetGrainId() && completed.TaskId.ToString() == taskId))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), cancellationToken);
        }
    }

    /// <summary>
    /// The grains of every workflow run created, once per creation: a start which reaches an existing run, such as a replay's,
    /// creates nothing, and a second workflow would appear as a second entry.
    /// </summary>
    public IReadOnlyList<GrainId> WorkflowRunsCreated()
    {
        var workflowType = Workflow("any").GetGrainId().Type;
        return
        [
            .. Events.OfType<DurableTaskEvents.TaskCreated>()
                .Where(created => created.GrainContext.GrainId.Type.Equals(workflowType) && created.TaskId.ToString() == ContentWorkflowGrain.RunId)
                .Select(created => created.GrainContext.GrainId),
        ];
    }

    public async ValueTask DisposeAsync()
    {
        Probe.ReleaseAll();
        Content.ReleaseAll();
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
}
