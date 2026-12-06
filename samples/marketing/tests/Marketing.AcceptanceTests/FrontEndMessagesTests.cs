extern alias api;

using api::Marketing.Api;
using Marketing.Contracts;
using static api::Marketing.Api.FrontEndMessages;

namespace Marketing.AcceptanceTests;

/// <summary>
/// The API's relay tells the legacy front end what each update of a campaign's view shows that the last one didn't: each step
/// once, in order, and what missed updates showed with the next one.
/// </summary>
public sealed class FrontEndMessagesTests
{
    private const string User = "user-1";

    [Fact]
    public void TheGoldenScenarioShowsEachStep()
    {
        var script = MarketingScenario.Golden.Script;
        Assert.Equal(
            [
                (Writer, script.Writer[0]),
                (Auditor, $"Revision 1: {string.Join(" ", script.Auditor[0].Findings)}"),
                (Writer, script.Writer[1]),
                (Auditor, "Revision 2 is approved."),
                (Writer, "Revision 2 is final: the graphic designer and the community manager take it from here."),
                (GraphicDesigner, script.GraphicDesigner[0].ImageUri),
                (CommunityManager, script.CommunityManager[0]),
            ],
            Steps(MarketingScenario.Golden, User).Select(message => (message.Agent, message.Message)));
    }

    [Fact]
    public void TheEscalationShowsEachRevisionAndItsAudit()
    {
        var script = MarketingScenario.Escalation.Script;
        Assert.Equal(
            [
                .. script.Writer.SelectMany((text, index) => new[]
                {
                    (Writer, text),
                    (Auditor, $"Revision {index + 1}: {string.Join(" ", script.Auditor[index].Findings)}"),
                }),
                (Writer, "The auditor still rejects revision 3, the last that I may write: a person has to review the campaign."),
            ],
            Steps(MarketingScenario.Escalation, User).Select(message => (message.Agent, message.Message)));
    }

    [Theory]
    [MemberData(nameof(MarketingScenario.Names), MemberType = typeof(MarketingScenario))]
    public void AViewAfterMissedUpdatesShowsWhatTheyShowed(string name)
    {
        // An ephemeral topic's updates can be lost: the next view shows what they showed, but the revisions between the two
        // views, since a view keeps the latest only.
        var scenario = MarketingScenario.Load(name);
        var views = Views(scenario);
        var latest = views[^1].Article!.Text;
        for (var shown = 0; shown < views.Count - 1; shown++)
        {
            var steps = Enumerable.Range(shown + 1, views.Count - shown - 1).SelectMany(next => Between(User, views[next - 1], views[next]));
            Assert.Equal(
                steps.Where(message => !(message.Agent == Writer && scenario.Script.Writer.Contains(message.Message) && message.Message != latest)),
                Between(User, views[shown], views[^1]));
        }
    }

    [Theory]
    [MemberData(nameof(MarketingScenario.Names), MemberType = typeof(MarketingScenario))]
    public void AViewShownAlreadyShowsNothing(string name)
    {
        Assert.All(Views(MarketingScenario.Load(name)), view => Assert.Empty(Between(User, view, view)));
    }

    [Fact]
    public void AnAuditThatOvertakesItsRevisionShowsFirst()
    {
        var events = MarketingScenario.Golden.ExpectedEvents("campaign-1");
        var started = CampaignView.Start((CampaignRequested)events[0]);
        var audited = started.Apply(events.OfType<ArticleAudited>().First());
        var drafted = audited.Apply(events.OfType<ArticleDrafted>().First());

        Assert.Equal([Auditor], Between(User, started, audited).Select(message => message.Agent));
        Assert.Equal([Writer], Between(User, audited, drafted).Select(message => message.Agent));
    }

    /// <summary>The front end's messages for a scenario, its views one by one: what a page sees when no update is lost.</summary>
    public static IReadOnlyList<FrontEndMessage> Steps(MarketingScenario scenario, string userId)
    {
        ArgumentNullException.ThrowIfNull(scenario);
        var views = Views(scenario);
        return [.. Between(userId, null, views[0]), .. Enumerable.Range(1, views.Count - 1).SelectMany(next => Between(userId, views[next - 1], views[next]))];
    }

    // The campaign board's views, as it folds the scenario's events.
    private static List<CampaignView> Views(MarketingScenario scenario)
    {
        var events = scenario.ExpectedEvents("campaign-1");
        var view = CampaignView.Start((CampaignRequested)events[0]);
        List<CampaignView> views = [view];
        foreach (var marketingEvent in events.Skip(1))
        {
            view = view.Apply(marketingEvent);
            views.Add(view);
        }

        return views;
    }
}
