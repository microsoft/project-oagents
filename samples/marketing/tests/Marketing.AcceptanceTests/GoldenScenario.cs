using System.Text.Json;
using Marketing.Contracts;

namespace Marketing.AcceptanceTests;

/// <summary>The golden scenario of the canonical sample, loaded from <c>scenario/golden.json</c>.</summary>
public sealed record GoldenScenario(
    string Name,
    string Brief,
    int MaxRevisions,
    int TimeoutSeconds,
    ScenarioScript Script,
    ScenarioExpectations Expect)
{
    /// <summary>Loads the scenario copied next to the test assembly.</summary>
    public static GoldenScenario Load()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "scenario", "golden.json");
        return JsonSerializer.Deserialize<GoldenScenario>(File.ReadAllText(path), JsonSerializerOptions.Web)
            ?? throw new InvalidOperationException($"{path} is empty.");
    }

    /// <summary>
    /// The events a correct run publishes, in causal order: every draft is audited, the last revision is finalized,
    /// and the image and the post (which may arrive in either order) are derived from the final article.
    /// </summary>
    public IReadOnlyList<IMarketingEvent> ExpectedEvents(string campaignId)
    {
        var events = new List<IMarketingEvent> { new CampaignRequested(campaignId, Brief) };
        for (var i = 0; i < Script.Writer.Count; i++)
        {
            events.Add(new ArticleDrafted(campaignId, i + 1, Script.Writer[i]));
            events.Add(new ArticleAudited(campaignId, i + 1, Script.Auditor[i].Approved, Script.Auditor[i].Findings));
        }

        events.Add(new ArticleFinalized(campaignId, Script.Writer.Count, Script.Writer[^1], Script.Auditor[^1].Findings));
        var image = Script.GraphicDesigner.Single();
        events.Add(new ImageCreated(campaignId, image.ImageUri, image.Prompt));
        events.Add(new SocialPostDrafted(campaignId, Script.CommunityManager.Single()));
        return events;
    }

    /// <summary>Asserts what every finished run guarantees, scripted or with a real model.</summary>
    public void AssertInvariants(CampaignView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        Assert.Equal(CampaignStatus.Ready, view.Status);
        Assert.NotNull(view.Article);
        Assert.True(view.Article.Final);
        Assert.InRange(view.Article.Revision, 1, MaxRevisions);
        Assert.Equal(Enumerable.Range(1, view.Article.Revision), view.Audits.Select(audit => audit.Revision));
        Assert.All(view.Audits.SkipLast(1), audit => Assert.False(audit.Approved));
        Assert.True(view.Audits[^1].Approved || view.Article.Revision == MaxRevisions);
        Assert.NotNull(view.ImageUri);
        Assert.NotNull(view.SocialPost);
    }

    /// <summary>Asserts that a deterministic run (scripted or replayed) reached exactly the expected outcome.</summary>
    public void AssertOutcome(CampaignView view)
    {
        AssertInvariants(view);
        Assert.Equal(Expect.Revisions, view.Article!.Revision);
        Assert.Equal(Expect.AuditFindings, view.Audits.Sum(audit => audit.Findings.Count));
        Assert.All(Expect.FinalArticleMustNotContain, phrase =>
            Assert.DoesNotContain(phrase, view.Article.Text, StringComparison.OrdinalIgnoreCase));
        Assert.All(Expect.SocialPostMustContain, text =>
            Assert.Contains(text, view.SocialPost, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>Scripted model responses for deterministic runs, per agent in call order.</summary>
public sealed record ScenarioScript(
    IReadOnlyList<string> Writer,
    IReadOnlyList<AuditScript> Auditor,
    IReadOnlyList<ImageScript> GraphicDesigner,
    IReadOnlyList<string> CommunityManager);

/// <summary>A scripted audit result.</summary>
public sealed record AuditScript(bool Approved, IReadOnlyList<string> Findings);

/// <summary>A scripted image (a placeholder in deterministic mode).</summary>
public sealed record ImageScript(string ImageUri, string Prompt);

/// <summary>What a finished campaign must look like.</summary>
public sealed record ScenarioExpectations(
    int Revisions,
    int AuditFindings,
    IReadOnlyList<string> FinalArticleMustNotContain,
    IReadOnlyList<string> SocialPostMustContain);
