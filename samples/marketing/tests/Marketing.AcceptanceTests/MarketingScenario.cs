using System.Text.Json;
using Marketing.AcceptanceTests.Targets;
using Marketing.Contracts;

namespace Marketing.AcceptanceTests;

/// <summary>A scenario of the canonical sample, loaded from <c>scenario/{name}.json</c>.</summary>
public sealed record MarketingScenario(
    string Name,
    string Brief,
    int MaxRevisions,
    int TimeoutSeconds,
    ScenarioScript Script,
    ScenarioExpectations Expect,
    IReadOnlyList<string>? Rubric = null)
{
    private static string ScenarioDirectory => Path.Combine(AppContext.BaseDirectory, "scenario");

    /// <summary>The names of the scenario files copied next to the test assembly.</summary>
    public static IReadOnlyList<string> AllNames =>
        [.. Directory.EnumerateFiles(ScenarioDirectory, "*.json").Select(path => Path.GetFileNameWithoutExtension(path)).Order()];

    /// <summary><see cref="AllNames"/> as theory data, for tests that apply to every scenario.</summary>
    public static TheoryData<string> Names => new(AllNames);

    /// <summary>The golden scenario: one audit loop, then the image and the post.</summary>
    public static MarketingScenario Golden => Load("golden");

    /// <summary>The escalation variant: the brief insists on a claim that the auditor rejects up to the revision limit.</summary>
    public static MarketingScenario Escalation => Load("escalation");

    /// <summary>How long a run may take to settle.</summary>
    public TimeSpan Timeout => TimeSpan.FromSeconds(TimeoutSeconds);

    /// <summary>Loads <c>scenario/{name}.json</c>.</summary>
    public static MarketingScenario Load(string name)
    {
        var path = Path.Combine(ScenarioDirectory, $"{name}.json");
        return JsonSerializer.Deserialize<MarketingScenario>(File.ReadAllText(path), JsonSerializerOptions.Web)
            ?? throw new InvalidOperationException($"{path} is empty.");
    }

    /// <summary>
    /// Whether a campaign has settled: it is ready, or it waits for a person, and its view shows each revision's audit. An audit
    /// can reach the campaign board after the events that settle the campaign, such as when the board retries it.
    /// </summary>
    public static bool IsSettled(CampaignView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        return view.Status is CampaignStatus.Ready or CampaignStatus.NeedsReview && view.Article is { } article && view.Audits.Count == article.Revision;
    }

    /// <summary>
    /// The events a correct run publishes, in causal order: every draft is audited; then either the approved revision is
    /// finalized and the image and the post (which may arrive in either order) are made from it, or the last revision is escalated.
    /// </summary>
    public IReadOnlyList<IMarketingEvent> ExpectedEvents(string campaignId)
    {
        var events = new List<IMarketingEvent> { new CampaignRequested(campaignId, Brief) };
        for (var i = 0; i < Script.Writer.Count; i++)
        {
            events.Add(new ArticleDrafted(campaignId, i + 1, Script.Writer[i]));
            events.Add(new ArticleAudited(campaignId, i + 1, Script.Auditor[i].Approved, Script.Auditor[i].Findings));
        }

        if (!Script.Auditor[^1].Approved)
        {
            events.Add(new ArticleEscalated(campaignId, Script.Writer.Count, Script.Writer[^1], Script.Auditor[^1].Findings));
            return events;
        }

        events.Add(new ArticleFinalized(campaignId, Script.Writer.Count, Script.Writer[^1]));
        var image = Script.GraphicDesigner.Single();
        events.Add(new ImageCreated(campaignId, image.ImageUri, image.Prompt));
        events.Add(new SocialPostDrafted(campaignId, Script.CommunityManager.Single()));
        return events;
    }

    /// <summary>The events of a correct run as the agents accept them: each of <see cref="ExpectedEvents"/> once by each of its consumers.</summary>
    public IReadOnlyList<AcceptedEvent> ExpectedDeliveries(string campaignId) =>
    [
        .. from marketingEvent in ExpectedEvents(campaignId)
           from consumer in EventCatalog.V1.Single(descriptor => descriptor.PayloadType == marketingEvent.GetType()).Consumers
           select AcceptedEvent.Of(consumer, marketingEvent),
    ];

    /// <summary>Asserts what every settled run guarantees, scripted or with a real model.</summary>
    public void AssertInvariants(CampaignView view)
    {
        Assert.True(IsSettled(view), $"Campaign '{view.CampaignId}' has not settled: {view.Status}, with {view.Audits.Count} audit(s) of revision {view.Article?.Revision}.");
        Assert.NotNull(view.Article);
        Assert.InRange(view.Article.Revision, 1, MaxRevisions);
        Assert.Equal(Enumerable.Range(1, view.Article.Revision), view.Audits.Select(audit => audit.Revision));
        Assert.All(view.Audits.SkipLast(1), audit => Assert.False(audit.Approved));
        if (view.Status == CampaignStatus.Ready)
        {
            Assert.True(view.Article.Final);
            Assert.True(view.Audits[^1].Approved);
            Assert.False(view.Escalated);
            Assert.NotNull(view.ImageUri);
            Assert.NotNull(view.SocialPost);
        }
        else
        {
            Assert.False(view.Article.Final);
            Assert.Equal(MaxRevisions, view.Article.Revision);
            Assert.False(view.Audits[^1].Approved);
            Assert.True(view.Escalated);
            Assert.Null(view.ImageUri);
            Assert.Null(view.SocialPost);
        }
    }

    /// <summary>Asserts that a deterministic run (scripted or replayed) reached exactly the expected outcome.</summary>
    public void AssertOutcome(CampaignView view)
    {
        AssertInvariants(view);
        Assert.Equal(Expect.Status, view.Status);
        Assert.Equal(Expect.Revisions, view.Article!.Revision);
        Assert.Equal(Expect.AuditFindings, view.Audits.Sum(audit => audit.Findings.Count));
        Assert.All(Expect.FinalArticleMustNotContain ?? [], phrase =>
            Assert.DoesNotContain(phrase, view.Article.Text, StringComparison.OrdinalIgnoreCase));
        Assert.All(Expect.SocialPostMustContain ?? [], text =>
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

/// <summary>What a settled campaign must look like in a deterministic run.</summary>
public sealed record ScenarioExpectations(
    CampaignStatus Status,
    int Revisions,
    int AuditFindings,
    IReadOnlyList<string>? FinalArticleMustNotContain = null,
    IReadOnlyList<string>? SocialPostMustContain = null);
