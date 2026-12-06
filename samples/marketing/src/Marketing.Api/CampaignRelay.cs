using System.Text.Json;
using Marketing.Agents;
using Marketing.Contracts;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Oagents;

namespace Marketing.Api;

/// <summary>
/// Watches the campaign boards' updates, and sends each page the messages for what its campaigns' views show that the last
/// update did not. Updates are best effort: what one that's lost showed comes with the next.
/// </summary>
/// <remarks>
/// Every process that watches gets every update, so each of the API's replicas sends the messages to the pages connected to
/// it. It's healthy once it watches: the AppHost starts the front end after that.
/// </remarks>
/// <param name="agents">The cluster's agents.</param>
/// <param name="hub">The front end's hub.</param>
/// <param name="shown">The views that the pages have, by campaign.</param>
/// <param name="logger">The logger.</param>
public sealed partial class CampaignRelay(IAgentClient agents, IHubContext<ArticleHub> hub, IMemoryCache shown, ILogger<CampaignRelay> logger)
    : BackgroundService, IHealthCheck
{
    private static readonly MemoryCacheEntryOptions KeepShown = new() { SlidingExpiration = TimeSpan.FromHours(1) };

    private volatile bool _watching;

    /// <inheritdoc />
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult(_watching
            ? HealthCheckResult.Healthy("Watching the campaign boards' updates.")
            : HealthCheckResult.Unhealthy("Not watching the campaign boards' updates yet."));

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var watch = await agents.WatchAsync(CampaignViewUpdated.TypeName, stoppingToken);
                _watching = true;
                await foreach (var update in watch.WithCancellation(stoppingToken))
                {
                    await RelayAsync(update, stoppingToken);
                }
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                LogWatchFailed(logger, exception);
                await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
            }
            finally
            {
                _watching = false;
            }
        }
    }

    private async Task RelayAsync(AgentEvent update, CancellationToken cancellationToken)
    {
        // An update without a session is of a campaign that no page submitted, such as one through the HTTP API.
        if (update.SessionId is not { } session)
        {
            return;
        }

        CampaignView view;
        try
        {
            view = update.GetData(MarketingAgentsJsonContext.Default.CampaignViewUpdated)?.View ?? throw new JsonException("The update has no view.");
        }
        catch (JsonException exception)
        {
            LogUnreadable(logger, exception, update.Id, update.Source);
            return;
        }

        var before = shown.Get<CampaignView>(view.CampaignId);
        shown.Set(view.CampaignId, view, KeepShown);
        foreach (var message in FrontEndMessages.Between(session, before, view))
        {
            await hub.Clients.Group(ArticleHub.GroupOf(session)).SendAsync("ReceiveMessage", message, cancellationToken);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Watching the campaign boards' updates failed: watching them again.")]
    private static partial void LogWatchFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The campaign board's update '{EventId}' from '{Source}' doesn't read as a view: it's skipped.")]
    private static partial void LogUnreadable(ILogger logger, Exception exception, string eventId, string source);
}
