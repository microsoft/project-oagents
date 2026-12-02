namespace Marketing.AcceptanceTests;

/// <summary>The golden scenario exercises what it is meant to: one audit loop that removes a flagged claim.</summary>
public sealed class GoldenScenarioDefinitionTests
{
    private readonly GoldenScenario _scenario = GoldenScenario.Load();

    [Fact]
    public void ScriptRunsOneAuditLoopWithinTheRevisionLimit()
    {
        var script = _scenario.Script;
        Assert.Equal(script.Writer.Count, script.Auditor.Count);
        Assert.InRange(script.Writer.Count, 2, _scenario.MaxRevisions);
        Assert.All(script.Auditor.SkipLast(1), audit =>
        {
            Assert.False(audit.Approved);
            Assert.NotEmpty(audit.Findings);
        });
        Assert.True(script.Auditor[^1].Approved);
        Assert.Empty(script.Auditor[^1].Findings);
    }

    [Fact]
    public void AuditorFlagsTheClaimThatTheRevisionRemoves()
    {
        var script = _scenario.Script;
        Assert.NotEmpty(_scenario.Expect.FinalArticleMustNotContain);
        Assert.All(_scenario.Expect.FinalArticleMustNotContain, claim =>
        {
            Assert.Contains(claim, script.Writer[0], StringComparison.OrdinalIgnoreCase);
            Assert.Contains(script.Auditor[0].Findings, finding => finding.Contains(claim, StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(claim, script.Writer[^1], StringComparison.OrdinalIgnoreCase);
        });
    }
}
