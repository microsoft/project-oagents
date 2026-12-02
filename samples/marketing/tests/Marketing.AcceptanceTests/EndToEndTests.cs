using Marketing.AcceptanceTests.Targets;

namespace Marketing.AcceptanceTests;

/// <summary>
/// The scenarios end to end, driven through the target selected by <c>MARKETING_TARGET</c>.
/// Reported as skipped until the selected target exists.
/// </summary>
public sealed class EndToEndTests
{
    [Fact]
    public Task CampaignReachesTheGoldenOutcome() => RunAsync(MarketingScenario.Golden);

    [Fact]
    public Task CampaignEscalatesAtTheRevisionLimit() => RunAsync(MarketingScenario.Escalation);

    [Fact]
    public async Task CampaignSurvivesASiloCrashAfterTheFirstAudit()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var scenario = MarketingScenario.Golden;
        await using var target = await StartSelectedTargetAsync(cancellationToken);
        var chaos = target.Chaos;
        if (chaos is null)
        {
            Assert.Skip($"The {MarketingTargets.Selected} target cannot inject faults.");
        }

        var campaignId = await target.SubmitBriefAsync(scenario.Brief, cancellationToken);
        await target.WaitForCampaignAsync(campaignId, campaign => campaign.Audits.Count > 0, scenario.Timeout, cancellationToken);
        await chaos.KillSiloAsync(cancellationToken);
        var view = await target.WaitForCampaignAsync(campaignId, MarketingScenario.IsSettled, scenario.Timeout, cancellationToken);

        scenario.AssertOutcome(view);
    }

    private static async Task RunAsync(MarketingScenario scenario)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var target = await StartSelectedTargetAsync(cancellationToken);

        var campaignId = await target.SubmitBriefAsync(scenario.Brief, cancellationToken);
        var view = await target.WaitForCampaignAsync(campaignId, MarketingScenario.IsSettled, scenario.Timeout, cancellationToken);

        scenario.AssertOutcome(view);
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
