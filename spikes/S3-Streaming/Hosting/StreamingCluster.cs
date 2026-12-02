using System.Net.Http.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orleans.Configuration;
using Orleans.Durable.Journaling;
using Orleans.Durable.Journaling.Json;
using Orleans.Hosting;
using Orleans.TestingHost;
using Spikes.Streaming.Conversation;
using Spikes.Streaming.Gateway;

namespace Spikes.Streaming.Hosting;

public sealed record StreamingSetup
{
    public int Silos { get; init; } = 2;

    /// <summary>Latency added to every journal write, to model a remote journal store.</summary>
    public TimeSpan JournalAppendLatency { get; init; }
}

/// <summary>
/// An in-process cluster whose silos share one journal store, as they would share durable storage, so a conversation
/// recovers on the surviving silo when its silo crashes; and a gateway on localhost which is a client of the cluster.
/// </summary>
public sealed class StreamingCluster : IAsyncDisposable
{
    private StreamingCluster(InProcessTestCluster cluster, GatewayHost gateway, StreamingModel model, StreamProbe probe)
    {
        Cluster = cluster;
        Gateway = gateway;
        Model = model;
        Probe = probe;
        Http = new HttpClient { BaseAddress = gateway.Address, Timeout = Timeout.InfiniteTimeSpan };
    }

    public InProcessTestCluster Cluster { get; }

    public IClusterClient Client => Cluster.Client!;

    public GatewayHost Gateway { get; }

    public HttpClient Http { get; }

    public StreamingModel Model { get; }

    public StreamProbe Probe { get; }

    public JournalMeter Journal { get; } = new();

    public static async Task<StreamingCluster> StartAsync(StreamingSetup setup, CancellationToken cancellationToken)
    {
        var probe = new StreamProbe();
        var model = new StreamingModel(probe);
        var journals = new VolatileJournalStorageProvider();
        var latency = setup.JournalAppendLatency > TimeSpan.Zero ? new LatencyJournalStorageProvider(journals, setup.JournalAppendLatency) : null;
        var clusterId = $"s3-{Guid.NewGuid():N}";
        var builder = new InProcessTestClusterBuilder((short)setup.Silos);
        builder.ConfigureClient(client => client
            .AddDurableTasks()
            .Configure<ClusterOptions>(options => (options.ClusterId, options.ServiceId) = (clusterId, clusterId)));
        builder.ConfigureSilo((_, silo) =>
        {
            silo.Configure<ClusterOptions>(options => (options.ClusterId, options.ServiceId) = (clusterId, clusterId));
            silo.AddJournaling();
            silo.UseInMemoryDurableJobs();
            // The default wake-up delay, 30 s: a turn whose silo died recovers when a read activates its conversation.
            silo.AddDurableTasks();
            silo.Services.Configure<JsonJournalOptions>(options => options.AddTypeInfoResolver(ConversationJsonContext.Default));
            silo.Services.RemoveAll<IJournalStorageProvider>();
            silo.Services.RemoveAll<IJournalStorageCatalog>();
            silo.Services.AddSingleton<IJournalStorageProvider>(latency is null ? journals : latency);
            silo.Services.AddSingleton<IJournalStorageCatalog>(latency is null ? journals : latency);
            silo.Services.AddSingleton<IChatClient>(model);
            silo.Services.AddSingleton(probe);
        });

        var cluster = builder.Build();
        await cluster.DeployAsync(cancellationToken);
        var gateway = await GatewayHost.StartAsync(cluster.Client!, probe, model, cancellationToken);
        return new StreamingCluster(cluster, gateway, model, probe);
    }

    public IConversationGrain Conversation(string id) => Client.GetGrain<IConversationGrain>(id);

    /// <summary>Submits a user message through the gateway, which starts its turn.</summary>
    public Task<Submission> SubmitAsync(string conversationId, string turnId, CancellationToken cancellationToken) =>
        SubmitAsync(conversationId, new UserMessage(turnId, $"Write tagline {turnId}."), cancellationToken);

    public async Task<Submission> SubmitAsync(string conversationId, UserMessage message, CancellationToken cancellationToken)
    {
        using var response = await Http.PostAsJsonAsync($"conversations/{conversationId}/messages", message, GatewayJson.Options, cancellationToken);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<Submission>(GatewayJson.Options, cancellationToken))!;
    }

    /// <summary>
    /// Releases the turn's second attempt, which waits before its first fragment, once a read of the conversation has started
    /// since <paramref name="readersBefore"/> had: the replacement draft then streams to a reader of the new activation, however
    /// long the gateway took to find that its read had died.
    /// </summary>
    public async Task ReleaseRetryOnceReadAgainAsync(string turnId, int readersBefore, CancellationToken cancellationToken)
    {
        var retry = Model.HoldOf(turnId, attempt: 2);
        await retry.Reached.WaitAsync(cancellationToken);
        while (Probe.ReadersStarted <= readersBefore)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10), cancellationToken);
        }

        retry.Release();
    }

    /// <summary>The silo which hosts <paramref name="grain"/>'s activation, if it has one.</summary>
    public InProcessSiloHandle? HostOf(IAddressable grain) =>
        Cluster.TryGetGrainContext(grain.GetGrainId(), out var context)
            ? Cluster.Silos.SingleOrDefault(silo => silo.SiloAddress.Equals(context.Address.SiloAddress))
            : null;

    public async ValueTask DisposeAsync()
    {
        Http.Dispose();
        Journal.Dispose();
        await Gateway.DisposeAsync();
        await Cluster.DisposeAsync();
    }
}
