using Marketing.Contracts;

namespace Marketing.AcceptanceTests.Targets;

/// <summary>A running marketing sample that the acceptance tests drive the way the UI does.</summary>
public interface IMarketingTarget : IAsyncDisposable
{
    /// <summary>Fault injection for targets that support it; otherwise <see langword="null"/>.</summary>
    ITargetChaos? Chaos { get; }

    /// <summary>Submits a campaign brief and returns the new campaign's id.</summary>
    Task<string> SubmitBriefAsync(string brief, CancellationToken cancellationToken);

    /// <summary>Reads the campaign as the UI sees it, or <see langword="null"/> while it does not exist yet.</summary>
    Task<CampaignView?> GetCampaignAsync(string campaignId, CancellationToken cancellationToken);
}

/// <summary>Fault injection used by the durability variant of the scenario.</summary>
public interface ITargetChaos
{
    /// <summary>Abruptly stops one silo hosting the sample's agents.</summary>
    Task KillSiloAsync(CancellationToken cancellationToken);
}

/// <summary>Helpers shared by all targets.</summary>
public static class MarketingTargetExtensions
{
    /// <summary>Polls the campaign until <paramref name="condition"/> holds, or fails after <paramref name="timeout"/>.</summary>
    public static async Task<CampaignView> WaitForCampaignAsync(
        this IMarketingTarget target,
        string campaignId,
        Func<CampaignView, bool> condition,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(condition);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        CampaignView? last = null;
        try
        {
            while (true)
            {
                last = await target.GetCampaignAsync(campaignId, deadline.Token);
                if (last is not null && condition(last))
                {
                    return last;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(250), deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Campaign '{campaignId}' did not reach the expected state within {timeout}. Last view: {last}");
        }
    }
}
