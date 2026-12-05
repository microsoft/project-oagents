using System.Text.Json;
using Marketing.Contracts;
using static Marketing.Contracts.CampaignStatus;

namespace Marketing.AcceptanceTests;

/// <summary>The campaign view folds each scenario's events into its expected outcome, however often or late they are delivered.</summary>
public sealed class CampaignViewTests
{
    [Theory]
    [MemberData(nameof(MarketingScenario.Names), MemberType = typeof(MarketingScenario))]
    public void ScenarioEventsFoldIntoTheExpectedOutcome(string name)
    {
        var scenario = MarketingScenario.Load(name);
        scenario.AssertOutcome(Fold(scenario.ExpectedEvents("campaign-1")));
    }

    [Theory]
    [InlineData("golden", new[] { Drafting, Drafting, Revising, Drafting, Drafting, Finalized, Finalized, Ready })]
    [InlineData("escalation", new[] { Drafting, Drafting, Revising, Drafting, Revising, Drafting, Revising, NeedsReview })]
    public void StatusFollowsTheScenarioSteps(string name, CampaignStatus[] expected)
    {
        var events = MarketingScenario.Load(name).ExpectedEvents("campaign-1");
        var view = CampaignView.Start((CampaignRequested)events[0]);
        var statuses = new List<CampaignStatus> { view.Status };
        foreach (var marketingEvent in events.Skip(1))
        {
            view = view.Apply(marketingEvent);
            statuses.Add(view.Status);
        }

        Assert.Equal(expected, statuses);
    }

    [Theory]
    [MemberData(nameof(MarketingScenario.Names), MemberType = typeof(MarketingScenario))]
    public void RedeliveredEventsChangeNothing(string name)
    {
        var events = MarketingScenario.Load(name).ExpectedEvents("campaign-1");
        IReadOnlyList<IMarketingEvent> redelivered = [.. events.SelectMany(marketingEvent => new[] { marketingEvent, marketingEvent }), .. events];
        Assert.Equal(ToJson(Fold(events)), ToJson(Fold(redelivered)));
    }

    [Fact]
    public void StaleAndLateDraftsDoNotReplaceTheArticle()
    {
        var events = MarketingScenario.Golden.ExpectedEvents("campaign-1");
        var drafts = events.OfType<ArticleDrafted>().ToList();

        var approved = Fold([.. events.TakeWhile(marketingEvent => marketingEvent is not ArticleFinalized)]);
        Assert.Equal(ToJson(approved), ToJson(approved.Apply(drafts[0])));

        var ready = Fold(events);
        Assert.Equal(ToJson(ready), ToJson(ready.Apply(drafts[^1] with { Revision = drafts[^1].Revision + 1 })));
    }

    [Fact]
    public void EscalationShowsTheEscalatedRevisionEvenBeforeItsDraftArrives()
    {
        // Delivery is unordered by default, so the escalation can overtake the draft it escalates.
        var events = MarketingScenario.Escalation.ExpectedEvents("campaign-1");
        var escalated = events.OfType<ArticleEscalated>().Single();
        var view = Fold([.. events.TakeWhile(marketingEvent => marketingEvent is not ArticleDrafted { Revision: var revision } || revision != escalated.Revision), escalated]);

        Assert.Equal(NeedsReview, view.Status);
        Assert.Equal(new ArticleView(escalated.Revision, escalated.Text, Final: false), view.Article);
    }

    [Theory]
    [MemberData(nameof(MarketingScenario.Names), MemberType = typeof(MarketingScenario))]
    public void CampaignSettlesOnceItsViewShowsEveryAudit(string name)
    {
        // The last audit can reach the board after the events that settle the campaign, as when the board retries it.
        var events = MarketingScenario.Load(name).ExpectedEvents("campaign-1");
        var lastAudit = events.OfType<ArticleAudited>().Last();
        var view = Fold([.. events.Where(marketingEvent => !ReferenceEquals(marketingEvent, lastAudit))]);

        Assert.Contains(view.Status, new[] { Ready, NeedsReview });
        Assert.False(MarketingScenario.IsSettled(view));
        Assert.True(MarketingScenario.IsSettled(view.Apply(lastAudit)));
    }

    private static CampaignView Fold(IReadOnlyList<IMarketingEvent> events) =>
        events.Skip(1).Aggregate(CampaignView.Start((CampaignRequested)events[0]), (view, marketingEvent) => view.Apply(marketingEvent));

    private static string ToJson(CampaignView view) => JsonSerializer.Serialize(view, JsonSerializerOptions.Web);
}
