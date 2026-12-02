using System.Text;
using Spikes.Expressions.Corpus;
using Spikes.Expressions.Engines;

namespace Spikes.Expressions.Tests;

/// <summary>
/// Mistakes people and models make when they write expressions, and how each engine reports them. Validation runs when a
/// definition is registered (design plan §7.2), so an engine that finds a mistake before evaluation stops a broken
/// definition from being registered; and its message is what a coding agent gets back to fix the expression.
/// </summary>
public sealed class DiagnosticsTests(ITestOutputHelper output)
{
    /// <summary>A mistake, in each language, written against the variables of a corpus case.</summary>
    public sealed record Mistake(string Id, string Description, string CaseId, string Cel, string PowerFx)
    {
        public string In(Language language) => language == Language.Cel ? Cel : PowerFx;
    }

    public static readonly Mistake[] Mistakes =
    [
        new("misspelled-field", "A misspelled field", "campaign.revise",
            "!steps.audit.aproved && steps.audit.revision < input.maxRevisions",
            "!steps.audit.aproved && steps.audit.revision < input.maxRevisions"),
        new("undeclared-field", "A field the schema doesn't have", "approval.credit-note",
            "tool.name == 'create_credit_note' && args.priority == 'high'",
            "tool.name = \"create_credit_note\" && args.priority = \"high\""),
        new("other-equality", "The other language's equality operator", "approval.credit-note",
            "tool.name = 'create_credit_note' && args.amount > 500",
            "tool.name == \"create_credit_note\" && args.amount > 500"),
        new("number-text", "A number compared with text", "campaign.revise",
            "!steps.audit.approved && steps.audit.revision < '3'",
            "!steps.audit.approved && steps.audit.revision < \"3\""),
        new("boolean-text", "A boolean compared with the text \"false\"", "filter.rejected-audit",
            "event.type == 'com.contoso.marketing.article.audited.v1' && event.data.approved == 'false'",
            "event.type = \"com.contoso.marketing.article.audited.v1\" && event.data.approved = \"false\""),
        new("other-function", "A function from the other language", "campaign.blocking-finding",
            "CountIf(steps.audit.findings, f, f.severity == 'blocking') > 0",
            "steps.audit.findings.exists(f, f.severity = \"blocking\")"),
        new("missing-argument", "A call with an argument missing", "campaign.blocking-finding",
            "steps.audit.findings.exists(f.severity == 'blocking')",
            "CountIf(steps.audit.findings) > 0"),
        new("unbalanced-parenthesis", "A closing parenthesis missing", "review.quorum",
            "size(steps.reviews.filter(r, r.approved) >= 2",
            "CountIf(steps.reviews, approved >= 2"),
        new("unterminated-string", "A string without its closing quote", "approval.credit-note",
            "tool.name == 'create_credit_note && args.amount > 500",
            "tool.name = \"create_credit_note && args.amount > 500"),
        new("word-operators", "Words for the boolean operators", "campaign.revise",
            "not steps.audit.approved and steps.audit.revision < input.maxRevisions",
            "not steps.audit.approved and steps.audit.revision < input.maxRevisions"),
        new("integer-literal-arithmetic", "An integer literal added to a number field", "approval.credit-note",
            "tool.name == 'create_credit_note' && args.amount + 100 > 600",
            "tool.name = \"create_credit_note\" && args.amount + 100 > 600"),
        new("integer-literal-equality", "A number field compared for equality with an integer literal", "approval.credit-note",
            "tool.name == 'create_credit_note' && args.amount == 750",
            "tool.name = \"create_credit_note\" && args.amount = 750"),
        new("text-plus-number", "A number joined to text with the text operator", "value.audit-summary",
            "'Campaign ' + input.campaignId + ': revision ' + steps.audit.revision",
            "\"Campaign \" & input.campaignId & \": revision \" + steps.audit.revision"),
    ];

    public static TheoryData<string> MistakeIds => [.. Mistakes.Select(m => m.Id)];

    /// <summary>What each engine does with each mistake: <c>rejected</c> before evaluation, or <c>accepted</c>.</summary>
    private static readonly Dictionary<string, Dictionary<string, string>> Expected = new()
    {
        ["misspelled-field"] = new() { ["celly"] = "rejected", ["cel-net"] = "accepted", ["cel-telus"] = "accepted", ["powerfx"] = "rejected" },
        ["undeclared-field"] = new() { ["celly"] = "rejected", ["cel-net"] = "accepted", ["cel-telus"] = "accepted", ["powerfx"] = "rejected" },
        ["other-equality"] = new() { ["celly"] = "rejected", ["cel-net"] = "rejected", ["cel-telus"] = "rejected", ["powerfx"] = "rejected" },
        ["number-text"] = new() { ["celly"] = "rejected", ["cel-net"] = "accepted", ["cel-telus"] = "accepted", ["powerfx"] = "rejected" },
        ["boolean-text"] = new() { ["celly"] = "rejected", ["cel-net"] = "accepted", ["cel-telus"] = "accepted", ["powerfx"] = "rejected" },
        ["other-function"] = new() { ["celly"] = "rejected", ["cel-net"] = "rejected", ["cel-telus"] = "accepted", ["powerfx"] = "rejected" },
        ["missing-argument"] = new() { ["celly"] = "rejected", ["cel-net"] = "rejected", ["cel-telus"] = "accepted", ["powerfx"] = "rejected" },
        ["unbalanced-parenthesis"] = new() { ["celly"] = "rejected", ["cel-net"] = "rejected", ["cel-telus"] = "rejected", ["powerfx"] = "rejected" },
        ["unterminated-string"] = new() { ["celly"] = "rejected", ["cel-net"] = "rejected", ["cel-telus"] = "rejected", ["powerfx"] = "rejected" },
        ["word-operators"] = new() { ["celly"] = "rejected", ["cel-net"] = "rejected", ["cel-telus"] = "rejected", ["powerfx"] = "rejected" },
        ["integer-literal-arithmetic"] = new() { ["celly"] = "rejected", ["cel-net"] = "accepted", ["cel-telus"] = "accepted", ["powerfx"] = "accepted" },
        ["integer-literal-equality"] = new() { ["celly"] = "accepted", ["cel-net"] = "accepted", ["cel-telus"] = "accepted", ["powerfx"] = "accepted" },
        ["text-plus-number"] = new() { ["celly"] = "rejected", ["cel-net"] = "accepted", ["cel-telus"] = "accepted", ["powerfx"] = "accepted" },
    };

    [Theory]
    [MemberData(nameof(MistakeIds))]
    public void EachEngineFindsTheMistakeBeforeEvaluationOrNot(string mistakeId)
    {
        var mistake = Mistakes.Single(m => m.Id == mistakeId);
        var @case = CorpusFile.Get(mistake.CaseId);
        var actual = new Dictionary<string, string>();
        foreach (var engine in AllEngines.List)
        {
            var expression = mistake.In(engine.Language);
            var compiled = engine.Compile(expression, @case.Declarations);
            actual[engine.Id] = compiled.Succeeded ? "accepted" : "rejected";
            output.WriteLine($"{engine.Id,-10} {expression}");
            output.WriteLine($"{"",-10} {Describe(compiled, @case)}");
        }

        Assert.Equal(Expected[mistakeId], actual);
    }

    [Fact]
    public void TypedEnginesPointAtTheMistake()
    {
        // Positions are 1-based; the CEL engines and Power Fx point at the dot before the misspelled field.
        var @case = CorpusFile.Get("campaign.revise");
        var misspelled = Mistakes.Single(m => m.Id == "misspelled-field");
        Assert.Equal(new Position(1, 13), AllEngines.Celly.Compile(misspelled.Cel, @case.Declarations).Errors[0].Position);
        Assert.Equal(new Position(1, 13), AllEngines.PowerFx.Compile(misspelled.PowerFx, @case.Declarations).Errors[0].Position);
        Assert.Contains("aproved", AllEngines.Celly.Compile(misspelled.Cel, @case.Declarations).Errors[0].Message);
        Assert.Contains("aproved", AllEngines.PowerFx.Compile(misspelled.PowerFx, @case.Declarations).Errors[0].Message);
    }

    /// <summary>The table in FINDINGS.md: written to the test output, and to <c>$OAGENTS_S6_OUT/diagnostics.md</c> when set.</summary>
    [Fact]
    public void WriteTheTableOfMessages()
    {
        var table = new StringBuilder("| Mistake | Engine | Expression | Before evaluation | At evaluation, on the case's first example |\n|---|---|---|---|---|\n");
        foreach (var mistake in Mistakes)
        {
            var @case = CorpusFile.Get(mistake.CaseId);
            foreach (var engine in AllEngines.List)
            {
                var expression = mistake.In(engine.Language);
                var compiled = engine.Compile(expression, @case.Declarations);
                var before = compiled.Succeeded ? "accepted" : $"`{compiled.Errors[0]}`".Replace("|", "\\|", StringComparison.Ordinal).ReplaceLineEndings(" ");
                var at = compiled.Succeeded ? $"`{compiled.Evaluate(@case.Examples[0].Input)}`".Replace("|", "\\|", StringComparison.Ordinal) : "";
                table.Append($"| {mistake.Description} | {engine.Id} | `{expression.Replace("|", "\\|", StringComparison.Ordinal)}` | {before} | {at} |\n");
            }
        }

        output.WriteLine(table.ToString());
        if (Environment.GetEnvironmentVariable("OAGENTS_S6_OUT") is { Length: > 0 } folder)
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "diagnostics.md"), table.ToString());
        }
    }

    private static string Describe(ICompiled compiled, Case @case) => compiled.Succeeded
        ? $"accepted; on the first example: {compiled.Evaluate(@case.Examples[0].Input)}"
        : $"rejected: {string.Join(" | ", compiled.Errors.Select(e => e.ToString().ReplaceLineEndings(" ")))}";
}
