using System.Text.Json.Nodes;
using Spikes.Expressions.Corpus;
using Spikes.Expressions.Engines;

namespace Spikes.Expressions.Tests;

/// <summary>
/// Where the languages give different answers to the same question. These matter most for policies and filters, which
/// run on data the expression's author didn't see, and for durable workflows, which evaluate a condition again when they
/// replay.
/// </summary>
public sealed class SemanticsTests
{
    private static readonly CellyEngine Cel = AllEngines.Celly;
    private static readonly PowerFxEngine PowerFx = AllEngines.PowerFx;

    private static Outcome Evaluate(IExpressionEngine engine, string expression, string caseId, string input)
    {
        var compiled = engine.Compile(expression, CorpusFile.Get(caseId).Declarations);
        Assert.True(compiled.Succeeded, $"{engine.Id}: {expression}: {string.Join("; ", compiled.Errors)}");
        return compiled.Evaluate(JsonNode.Parse(input)!.AsObject());
    }

    [Fact]
    public void AMissingFieldIsAnErrorInCelAndBlankInPowerFxWhichCanLetAFilterThrough()
    {
        // An audit event whose data lacks "approved": a bug in the producer, or an older version of the event.
        const string Malformed = """{ "event": { "id": "e-9", "type": "com.contoso.marketing.article.audited.v1", "source": "auditor", "data": { "campaignId": "c-1", "revision": 1 } } }""";
        var @case = CorpusFile.Get("filter.rejected-audit");

        var cel = Evaluate(Cel, @case.Cel!, @case.Id, Malformed);
        Assert.False(cel.Succeeded);
        Assert.Contains("no such key: approved", cel.Error);

        // Blank is false, so "not approved" is true: the subscriber gets the event as if the auditor had rejected the article.
        Assert.True(Evaluate(PowerFx, @case.PowerFx!, @case.Id, Malformed).Value!.GetValue<bool>());
    }

    [Fact]
    public void BlankCountsAsZeroInPowerFxArithmeticAndComparisons()
    {
        const string NoClearance = """{ "principal": { "subject": "ana", "groups": [] }, "input": { "campaignId": "c-1", "brief": "b", "maxRevisions": 3 } }""";

        // "Callers below clearance 3 are rate-limited": a caller whose token has no clearance is below 3 in Power Fx...
        Assert.True(Evaluate(PowerFx, "principal.clearance < 3", "policy.classified-data", NoClearance).Value!.GetValue<bool>());
        Assert.Equal(1m, Evaluate(PowerFx, "principal.clearance + 1", "policy.classified-data", NoClearance).Value!.GetValue<decimal>());

        // ... and neither below nor above it in CEL, where the evaluation fails until the expression asks has() first.
        Assert.Contains("no such key: clearance", Evaluate(Cel, "principal.clearance < 3", "policy.classified-data", NoClearance).Error);
        Assert.False(Evaluate(Cel, "has(principal.clearance) && principal.clearance < 3", "policy.classified-data", NoClearance).Value!.GetValue<bool>());
    }

    [Fact]
    public void CelLogicalOperatorsAbsorbAnErrorWhenTheOtherSideDecides()
    {
        // CEL's && and || are commutative over errors: true || error is true, false && error is false; otherwise the error stands.
        const string Admin = """{ "principal": { "subject": "ana", "groups": ["marketing-admins"] }, "input": { "campaignId": "c-1", "brief": "b", "maxRevisions": 3 } }""";
        const string Editor = """{ "principal": { "subject": "ben", "groups": ["marketing-editors"] }, "input": { "campaignId": "c-1", "brief": "b", "maxRevisions": 3 } }""";
        const string Rule = "principal.clearance >= 3 || 'marketing-admins' in principal.groups";
        Assert.True(Evaluate(Cel, Rule, "policy.classified-data", Admin).Value!.GetValue<bool>());
        Assert.Contains("no such key: clearance", Evaluate(Cel, Rule, "policy.classified-data", Editor).Error);
    }

    [Fact]
    public void PowerFxIgnoresCaseInInStartsWithAndEndsWithButNotInEquals()
    {
        // MCP tool names and CloudEvents types are case-sensitive; an allow-list that ignores case allows a different name.
        const string Upper = """{ "tool": { "name": "GENERATE_IMAGE" }, "agent": { "type": "graphic-designer", "namespace": "marketing", "allowedTools": ["generate_image"] } }""";
        Assert.True(Evaluate(PowerFx, "tool.name in agent.allowedTools", "policy.tool-allowlist", Upper).Value!.GetValue<bool>());
        Assert.False(Evaluate(PowerFx, "tool.name = \"generate_image\"", "policy.tool-allowlist", Upper).Value!.GetValue<bool>());
        Assert.False(Evaluate(Cel, "tool.name in agent.allowedTools", "policy.tool-allowlist", Upper).Value!.GetValue<bool>());

        const string Topic = """{ "request": { "action": "publish", "topic": "COM.CONTOSO.MARKETING.article.drafted.V1" } }""";
        var publish = CorpusFile.Get("policy.publish-topic");
        Assert.True(Evaluate(PowerFx, publish.PowerFx!, publish.Id, Topic).Value!.GetValue<bool>());
        Assert.False(Evaluate(Cel, publish.Cel!, publish.Id, Topic).Value!.GetValue<bool>());
    }

    [Fact]
    public void DivisionOfIntegersTruncatesInCelAndNotInPowerFx()
    {
        const string Usage = """{ "usage": { "inputTokens": 7, "outputTokens": 2 } }""";
        Assert.Equal(3, Evaluate(Cel, "usage.inputTokens / usage.outputTokens", "value.model-cost", Usage).Value!.GetValue<long>());
        Assert.Equal(3.5m, Evaluate(PowerFx, "usage.inputTokens / usage.outputTokens", "value.model-cost", Usage).Value!.GetValue<decimal>());
    }

    [Fact]
    public void CoalesceInPowerFxTreatsEmptyTextAsBlank()
    {
        const string EmptyTone = """{ "input": { "campaignId": "c-1", "brief": "b", "maxRevisions": 3, "tone": "" } }""";
        var tone = CorpusFile.Get("value.tone");
        Assert.Equal("friendly", Evaluate(PowerFx, tone.PowerFx!, tone.Id, EmptyTone).Value!.GetValue<string>());
        Assert.Equal("", Evaluate(Cel, tone.Cel!, tone.Id, EmptyTone).Value!.GetValue<string>());
    }

    [Fact]
    public void CelCountsCodePointsAndPowerFxCountsUtf16Units()
    {
        // A social post's length limit: one emoji is one character in CEL and two in Power Fx.
        const string Post = """{ "args": { "channels": ["x"], "text": "Run 🏃" } }""";
        Assert.Equal(5, Evaluate(Cel, "size(args.text)", "approval.social-post", Post).Value!.GetValue<long>());
        Assert.Equal(6m, Evaluate(PowerFx, "Len(args.text)", "approval.social-post", Post).Value!.GetValue<decimal>());
    }

    [Fact]
    public void PowerFxHasFunctionsThatChangeOnEveryEvaluationAndCelHasNone()
    {
        // A durable workflow evaluates its conditions again when it replays; a condition must give the same answer.
        var maf = new PowerFxEngine(deterministic: false);
        var none = new Declarations(new Dictionary<string, TypeSchema>());
        var rand = maf.Compile("Rand()", none);
        Assert.True(rand.Succeeded);
        Assert.NotEqual(rand.Evaluate([]).Value!.ToJsonString(), rand.Evaluate([]).Value!.ToJsonString());
        foreach (var function in PowerFxEngine.NonDeterministicFunctions)
        {
            var call = function == "RandBetween" ? "RandBetween(1, 6)" : $"{function}()";
            Assert.True(maf.Compile(call, none).Succeeded, call);
            Assert.False(PowerFx.Compile(call, none).Succeeded, $"Oagents' configuration should remove {call}");
        }

        // CEL's standard library and the extensions Oagents enables have no clock, randomness or identifiers: time comes in a variable.
        foreach (var call in new[] { "now()", "rand()", "uuid()", "timestamp.now()" })
        {
            Assert.False(Cel.Compile(call, none).Succeeded, call);
        }
    }
}
