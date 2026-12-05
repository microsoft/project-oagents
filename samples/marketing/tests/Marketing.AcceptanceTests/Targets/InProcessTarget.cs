using System.Text;
using System.Text.Json;
using Marketing.Agents;
using Marketing.Contracts;
using Marketing.Deterministic;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Oagents;
using Oagents.Testing;
using Orleans.Durable.Journaling.Json;

namespace Marketing.AcceptanceTests.Targets;

/// <summary>
/// The sample's agents in an in-process cluster of two silos, with the deterministic mode's model. Its client submits briefs
/// and reads campaigns as the sample's API does; its chaos kills the silo of the last campaign's writer; and it records the
/// events that the agents accept.
/// </summary>
internal sealed class InProcessTarget : IMarketingTarget, ITargetChaos, ITargetRecorder
{
    // The model takes its time, as a real one does, so that a campaign is under way for a few seconds: long enough for the
    // durability variant to kill a silo while it is.
    private static readonly TimeSpan ModelLatency = TimeSpan.FromMilliseconds(500);

    private readonly OagentsTestCluster _cluster;
    private string? _lastCampaign;

    private InProcessTarget(OagentsTestCluster cluster) => _cluster = cluster;

    /// <inheritdoc />
    public ITargetChaos Chaos => this;

    /// <inheritdoc />
    public ITargetRecorder Recorder => this;

    /// <summary>Starts the cluster.</summary>
    /// <param name="cancellationToken">Cancels the start.</param>
    /// <returns>The target.</returns>
    public static async Task<IMarketingTarget> StartAsync(CancellationToken cancellationToken)
    {
        var model = ScriptedModel.Create(ModelLatency);
        var cluster = await new OagentsTestClusterBuilder()
            .WithSilos(2)
            .ConfigureSilo(silo =>
            {
                silo.UseJsonJournalFormat(MarketingAgentsJsonContext.Default);
                silo.Services.AddSingleton<IChatClient>(model);
            })
            .StartAsync(cancellationToken);
        return new InProcessTarget(cluster);
    }

    /// <inheritdoc />
    public async Task<string> SubmitBriefAsync(string brief, CancellationToken cancellationToken)
    {
        var campaignId = Guid.NewGuid().ToString("N");
        await _cluster.Agents.PublishAsync(new CampaignRequested(campaignId, brief), campaignId, cancellationToken);
        _lastCampaign = campaignId;
        return campaignId;
    }

    /// <inheritdoc />
    public async Task<CampaignView?> GetCampaignAsync(string campaignId, CancellationToken cancellationToken) =>
        await _cluster.Agents.AskAsync<GetCampaign, CampaignView?>(new AgentId(MarketingAgents.CampaignBoard, campaignId), new GetCampaign(), cancellationToken);

    /// <inheritdoc />
    public Task KillSiloAsync(CancellationToken cancellationToken)
    {
        var campaignId = _lastCampaign ?? throw new InvalidOperationException("No campaign is under way: submit a brief first.");
        return _cluster.KillSiloHostingAsync(new AgentId(MarketingAgents.Writer, campaignId), cancellationToken);
    }

    /// <inheritdoc />
    public IReadOnlyList<AcceptedEvent> Accepted(string campaignId) =>
        [.. _cluster.Deliveries.All.Where(delivery => delivery.Receiver.Key == campaignId).Select(Accepted)];

    /// <inheritdoc />
    public ValueTask DisposeAsync() => _cluster.DisposeAsync();

    private static AcceptedEvent Accepted(Delivery delivery)
    {
        var data = delivery.Event.Data ?? ReadOnlyMemory<byte>.Empty;
        return EventCatalog.V1.FirstOrDefault(descriptor => descriptor.Type == delivery.Event.Type) is { } descriptor
            && JsonSerializer.Deserialize(data.Span, descriptor.PayloadType, MarketingJsonContext.Default) is IMarketingEvent payload
            ? AcceptedEvent.Of(delivery.Receiver.Type, payload)
            : new AcceptedEvent(delivery.Receiver.Type, delivery.Event.Type, Encoding.UTF8.GetString(data.Span));
    }
}
