using Marketing.AcceptanceTests.Targets;
using Marketing.Contracts;

namespace Marketing.AcceptanceTests;

/// <summary>
/// The golden scenario end to end, driven through the target selected by <c>MARKETING_TARGET</c>.
/// Reported as skipped until the selected target exists.
/// </summary>
public sealed class GoldenScenarioTests
{
    private readonly GoldenScenario _scenario = GoldenScenario.Load();

    private TimeSpan Timeout => TimeSpan.FromSeconds(_scenario.TimeoutSeconds);

    [Fact]
    public async Task CampaignReachesTheGoldenOutcome()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var target = await StartSelectedTargetAsync(cancellationToken);

        var campaignId = await target.SubmitBriefAsync(_scenario.Brief, cancellationToken);
        var view = await target.WaitForCampaignAsync(campaignId, campaign => campaign.Status == CampaignStatus.Ready, Timeout, cancellationToken);

        _scenario.AssertOutcome(view);
    }

    [Fact]
    public async Task CampaignSurvivesASiloCrashAfterTheFirstAudit()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var target = await StartSelectedTargetAsync(cancellationToken);
        var chaos = target.Chaos;
        if (chaos is null)
        {
            Assert.Skip($"The {MarketingTargets.Selected} target cannot inject faults.");
        }

        var campaignId = await target.SubmitBriefAsync(_scenario.Brief, cancellationToken);
        await target.WaitForCampaignAsync(campaignId, campaign => campaign.Audits.Count > 0, Timeout, cancellationToken);
        await chaos.KillSiloAsync(cancellationToken);
        var view = await target.WaitForCampaignAsync(campaignId, campaign => campaign.Status == CampaignStatus.Ready, Timeout, cancellationToken);

        _scenario.AssertOutcome(view);
    }

    private static Task<IMarketingTarget> StartSelectedTargetAsync(CancellationToken cancellationToken)
    {
        var kind = MarketingTargets.Selected;
        if (MarketingTargets.UnavailableReason(kind) is { } reason)
        {
            Assert.Skip(reason);
        }

        return MarketingTargets.StartAsync(kind, cancellationToken);
    }
}
