using System.Diagnostics;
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
        await AssertEachEventAcceptedOnceAsync(target, scenario, campaignId, cancellationToken);
    }

    private static async Task RunAsync(MarketingScenario scenario)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var target = await StartSelectedTargetAsync(cancellationToken);

        var campaignId = await target.SubmitBriefAsync(scenario.Brief, cancellationToken);
        var view = await target.WaitForCampaignAsync(campaignId, MarketingScenario.IsSettled, scenario.Timeout, cancellationToken);

        scenario.AssertOutcome(view);
        await AssertEachEventAcceptedOnceAsync(target, scenario, campaignId, cancellationToken);
    }

    // Nothing lost or duplicated: each event reaches each of its consumers once, on targets that record what their agents
    // accept. A settled view needs only some of the events, and not a draft that a later one replaced, so the check waits for
    // the others first.
    private static async Task AssertEachEventAcceptedOnceAsync(
        IMarketingTarget target, MarketingScenario scenario, string campaignId, CancellationToken cancellationToken)
    {
        if (target.Recorder is not { } recorder)
        {
            return;
        }

        var expected = Sorted(scenario.ExpectedDeliveries(campaignId));
        var accepted = recorder.Accepted(campaignId);
        for (var waited = Stopwatch.StartNew(); !expected.All(accepted.Contains) && waited.Elapsed < scenario.Timeout; accepted = recorder.Accepted(campaignId))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
        }

        Assert.Equal(expected, Sorted(accepted));
    }

    private static List<AcceptedEvent> Sorted(IEnumerable<AcceptedEvent> events) =>
    [
        .. events.OrderBy(accepted => accepted.Agent, StringComparer.Ordinal)
            .ThenBy(accepted => accepted.Type, StringComparer.Ordinal)
            .ThenBy(accepted => accepted.Data, StringComparer.Ordinal),
    ];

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
