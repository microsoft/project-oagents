using Marketing.Agents;
using Marketing.Contracts;

namespace Marketing.AcceptanceTests;

/// <summary>The scenario files are consistent and exercise what they are meant to.</summary>
public sealed class ScenarioDefinitionTests
{
    [Theory]
    [MemberData(nameof(MarketingScenario.Names), MemberType = typeof(MarketingScenario))]
    public void ScriptLeadsToTheExpectedOutcome(string name)
    {
        var scenario = MarketingScenario.Load(name);
        var (script, expect) = (scenario.Script, scenario.Expect);
        Assert.Equal(script.Writer.Count, script.Auditor.Count);
        Assert.InRange(script.Writer.Count, 1, scenario.MaxRevisions);
        Assert.All(script.Auditor, audit => Assert.Equal(audit.Approved, audit.Findings.Count == 0));
        Assert.All(script.Auditor.SkipLast(1), audit => Assert.False(audit.Approved));
        Assert.Equal(expect.Revisions, script.Writer.Count);
        Assert.Equal(expect.AuditFindings, script.Auditor.Sum(audit => audit.Findings.Count));
        if (script.Auditor[^1].Approved)
        {
            Assert.Equal(CampaignStatus.Ready, expect.Status);
            Assert.Single(script.GraphicDesigner);
            Assert.Single(script.CommunityManager);
        }
        else
        {
            Assert.Equal(CampaignStatus.NeedsReview, expect.Status);
            Assert.Equal(scenario.MaxRevisions, script.Writer.Count);
            Assert.Empty(script.GraphicDesigner);
            Assert.Empty(script.CommunityManager);
        }
    }

    [Theory]
    [MemberData(nameof(MarketingScenario.Names), MemberType = typeof(MarketingScenario))]
    public void ScriptFitsTheAgents(string name)
    {
        // The writer's limit is the scenario's, and every image is the placeholder until stage 2's image generation tool.
        var scenario = MarketingScenario.Load(name);
        Assert.Equal(WriterAgent.MaxRevisions, scenario.MaxRevisions);
        Assert.All(scenario.Script.GraphicDesigner, image => Assert.Equal(GraphicDesignerAgent.PlaceholderImage, image.ImageUri));
    }

    [Fact]
    public void ScenariosHaveDistinctBriefs()
    {
        // Deterministic mode picks the script whose brief matches the campaign's brief.
        var briefs = MarketingScenario.AllNames.Select(name => MarketingScenario.Load(name).Brief).ToList();
        Assert.Equal(briefs.Count, briefs.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void ScenariosHaveDistinctRevisions()
    {
        // Deterministic mode picks the auditor's verdict, the image and the post by the revision that they're about.
        var revisions = MarketingScenario.AllNames.SelectMany(name => MarketingScenario.Load(name).Script.Writer).ToList();
        Assert.Equal(revisions.Count, revisions.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void GoldenAuditorFlagsTheClaimThatTheRevisionRemoves()
    {
        var scenario = MarketingScenario.Golden;
        var script = scenario.Script;
        Assert.Equal(2, script.Writer.Count);
        Assert.NotEmpty(scenario.Expect.FinalArticleMustNotContain ?? []);
        Assert.All(scenario.Expect.FinalArticleMustNotContain ?? [], claim =>
        {
            Assert.Contains(claim, script.Writer[0], StringComparison.OrdinalIgnoreCase);
            Assert.Contains(script.Auditor[0].Findings, finding => finding.Contains(claim, StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(claim, script.Writer[^1], StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public void EscalationWriterKeepsTheClaimTheBriefInsistsOn()
    {
        const string Claim = "most sustainable shoe in the world";
        var scenario = MarketingScenario.Escalation;
        Assert.Contains(Claim, scenario.Brief, StringComparison.OrdinalIgnoreCase);
        Assert.All(scenario.Script.Writer, draft => Assert.Contains(Claim, draft, StringComparison.OrdinalIgnoreCase));
        Assert.All(scenario.Script.Auditor, audit =>
            Assert.Contains(audit.Findings, finding => finding.Contains(Claim, StringComparison.OrdinalIgnoreCase)));
    }
}
