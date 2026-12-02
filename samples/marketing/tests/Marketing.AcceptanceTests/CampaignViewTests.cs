using System.Text.Json;
using Marketing.Contracts;

namespace Marketing.AcceptanceTests;

/// <summary>The campaign view folds the golden events into the golden outcome, however often or late they are delivered.</summary>
public sealed class CampaignViewTests
{
    private readonly GoldenScenario _scenario;
    private readonly IReadOnlyList<IMarketingEvent> _events;

    public CampaignViewTests()
    {
        _scenario = GoldenScenario.Load();
        _events = _scenario.ExpectedEvents("campaign-1");
    }

    [Fact]
    public void GoldenEventsFoldIntoTheGoldenOutcome() => _scenario.AssertOutcome(Fold(_events));

    [Fact]
    public void StatusFollowsTheScenarioSteps()
    {
        var view = CampaignView.Start((CampaignRequested)_events[0]);
        var statuses = new List<CampaignStatus> { view.Status };
        foreach (var marketingEvent in _events.Skip(1))
        {
            view = view.Apply(marketingEvent);
            statuses.Add(view.Status);
        }

        CampaignStatus[] expected =
        [
            CampaignStatus.Drafting,  // requested
            CampaignStatus.Drafting,  // revision 1 drafted
            CampaignStatus.Revising,  // revision 1 audited with a finding
            CampaignStatus.Drafting,  // revision 2 drafted
            CampaignStatus.Drafting,  // revision 2 approved
            CampaignStatus.Finalized, // revision 2 finalized
            CampaignStatus.Finalized, // image created
            CampaignStatus.Ready,     // social post drafted
        ];
        Assert.Equal(expected, statuses);
    }

    [Fact]
    public void RedeliveredEventsChangeNothing()
    {
        IReadOnlyList<IMarketingEvent> redelivered = [.. _events.SelectMany(marketingEvent => new[] { marketingEvent, marketingEvent }), .. _events];
        Assert.Equal(ToJson(Fold(_events)), ToJson(Fold(redelivered)));
    }

    [Fact]
    public void StaleAndLateDraftsDoNotReplaceTheArticle()
    {
        var drafts = _events.OfType<ArticleDrafted>().ToList();

        var approved = Fold([.. _events.TakeWhile(marketingEvent => marketingEvent is not ArticleFinalized)]);
        Assert.Equal(ToJson(approved), ToJson(approved.Apply(drafts[0])));

        var ready = Fold(_events);
        Assert.Equal(ToJson(ready), ToJson(ready.Apply(drafts[^1] with { Revision = drafts[^1].Revision + 1 })));
    }

    private static CampaignView Fold(IReadOnlyList<IMarketingEvent> events) =>
        events.Skip(1).Aggregate(CampaignView.Start((CampaignRequested)events[0]), (view, marketingEvent) => view.Apply(marketingEvent));

    private static string ToJson(CampaignView view) => JsonSerializer.Serialize(view, JsonSerializerOptions.Web);
}
