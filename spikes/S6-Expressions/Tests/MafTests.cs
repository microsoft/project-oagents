using System.Text.Json;
using System.Text.Json.Nodes;
using Celly.Checking;
using Celly.Types;
using Celly.Values;
using Microsoft.PowerFx;
using Spikes.Expressions.Corpus;
using Spikes.Expressions.Engines;
using Spikes.Expressions.Maf;

namespace Spikes.Expressions.Tests;

/// <summary>
/// The Power Fx that MAF's declarative workflows really use: every expression of its samples and tests, translated to CEL
/// as an import of MAF definitions would (ADR-0019, P4-08), then compiled and, for a sample, evaluated by both languages.
/// </summary>
public sealed class MafTests(ITestOutputHelper output)
{
    public sealed record MafExpression(string Expression, string File, int? Line, string Key);

    private static readonly Lazy<(string Commit, IReadOnlyList<MafExpression> Expressions)> Corpus = new(() =>
    {
        var json = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Maf", "maf-expressions.json")))!;
        var expressions = json["expressions"]!.AsArray()
            .Select(e => new MafExpression((string)e!["expression"]!, (string)e["file"]!, (int?)e["line"], (string)e["key"]!))
            .ToList();
        return ((string)json["commit"]!, expressions);
    });

    /// <summary>CEL with MAF's scopes as dyn variables and its message functions, as an import into Oagents would declare them.</summary>
    private static readonly CellyEngine MafCel = new(
        functions:
        [
            new FunctionDecl("userMessage", [new OverloadDecl("user_message", [CelType.Dyn], CelType.Dyn, false)]),
            new FunctionDecl("agentMessage", [new OverloadDecl("agent_message", [CelType.Dyn], CelType.Dyn, false)]),
            new FunctionDecl("messageText", [new OverloadDecl("message_text", [CelType.Dyn], CelType.String, false)]),
        ],
        implementations: registry =>
        {
            registry.Register("userMessage", args => Message("user", args[0]));
            registry.Register("agentMessage", args => Message("assistant", args[0]));
            registry.Register("messageText", args => args[0] switch
            {
                StringValue text => text,
                MapValue message when message.TryGet(StringValue.Of("text"), out var text) => text,
                ListValue messages => StringValue.Of(string.Join("\n", messages.Elements.OfType<MapValue>()
                    .Select(m => m.TryGet(StringValue.Of("text"), out var t) ? (t as StringValue)?.Value : null))),
                _ => StringValue.Of(""),
            });
        });

    private static CelValue Message(string role, CelValue text) =>
        MapValue.Build([new(StringValue.Of("role"), StringValue.Of(role)), new(StringValue.Of("text"), text)]);

    private static readonly Declarations Scopes = new(PowerFxToCel.Scopes.ToDictionary(s => s, _ => TypeSchema.AnyValue));

    [Fact]
    public void OneOfMafsExpressionsIsNotValidPowerFx()
    {
        var (commit, expressions) = Corpus.Value;
        output.WriteLine($"microsoft/agent-framework@{commit[..7]}: {expressions.Count} distinct expressions");
        var invalid = expressions
            .Where(e => !Engine.Parse(e.Expression, Features.PowerFxV1, new ParserOptions { AllowsSideEffects = true, MaxExpressionLength = 100_000 }).IsSuccess)
            .ToList();
        foreach (var e in invalid)
        {
            output.WriteLine($"{e.File}:{e.Line}: {e.Expression.ReplaceLineEndings(" ")}");
        }

        // DeepResearch.yaml's UserMessage( has no closing parenthesis, and its {MessageText(Local.TaskFacts)} is in a plain
        // string, not an interpolated one (UPSTREAM.md, MAF 1).
        var only = Assert.Single(invalid);
        Assert.Equal("declarative-agents/workflow-samples/DeepResearch.yaml", only.File);
    }

    [Fact]
    public void MafsExpressionsTranslateToCelAndEveryTranslationCompiles()
    {
        var (_, expressions) = Corpus.Value;
        var translations = expressions.Select(e => (Source: e, Translation: PowerFxToCel.Translate(e.Expression))).ToList();
        var translated = translations.Where(t => t.Translation.Translated).ToList();
        var untranslated = translations.Where(t => !t.Translation.Translated).ToList();

        foreach (var (source, translation) in translated)
        {
            var compiled = MafCel.Compile(translation.Cel!, Scopes);
            Assert.True(compiled.Succeeded, $"{source.Expression} => {translation.Cel}: {string.Join("; ", compiled.Errors)}");
        }

        output.WriteLine($"{translated.Count} of {translations.Count} translated, and all of them compile in CEL.");
        foreach (var (source, translation) in untranslated)
        {
            output.WriteLine($"not translated: {source.Expression.ReplaceLineEndings(" ")[..Math.Min(90, source.Expression.ReplaceLineEndings(" ").Length)]}: {translation.Untranslated}");
        }

        foreach (var note in translations.SelectMany(t => t.Translation.Notes).GroupBy(n => n).OrderByDescending(g => g.Count()))
        {
            output.WriteLine($"{note.Count(),3} with the note: {note.Key}");
        }

        // The only expression left is the one that isn't valid Power Fx.
        Assert.Equal(["not valid Power Fx"], untranslated.Select(u => u.Translation.Untranslated!.Split(':')[0]).Distinct());
    }

    public static TheoryData<string, string, string> Samples => new()
    {
        // Each: a MAF expression, the schemas of its variables, and their values.
        { "Local.TurnCount < 4", """{ "Local": { "type": "object", "properties": { "TurnCount": { "type": "integer" } } } }""", """{ "Local": { "TurnCount": 2 } }""" },
        { "Local.TestValue1 + Local.TestValue2 = 7", """{ "Local": { "type": "object", "properties": { "TestValue1": { "type": "integer" }, "TestValue2": { "type": "integer" } } } }""", """{ "Local": { "TestValue1": 3, "TestValue2": 4 } }""" },
        { "Mod(Local.TestValue, 2) = 0", """{ "Local": { "type": "object", "properties": { "TestValue": { "type": "integer" } } } }""", """{ "Local": { "TestValue": 7 } }""" },
        { "Upper(System.LastMessage.Text) = \"EXIT\"", """{ "System": { "type": "object", "properties": { "LastMessage": { "type": "object", "properties": { "Text": { "type": "string" } } } } } }""", """{ "System": { "LastMessage": { "Text": "exit" } } }""" },
        { "If(IsBlank(inputs.name), \"World\", inputs.name)", """{ "inputs": { "type": "object", "properties": { "name": { "type": "string" } } } }""", """{ "inputs": {} }""" },
        { "If(IsBlank(inputs.name), \"World\", inputs.name)", """{ "inputs": { "type": "object", "properties": { "name": { "type": "string" } } } }""", """{ "inputs": { "name": "Ana" } }""" },
        { "IsBlank(System.LastMessage.Id)", """{ "System": { "type": "object", "properties": { "LastMessage": { "type": "object", "properties": { "Id": { "type": "string" }, "Text": { "type": "string" } } } } } }""", """{ "System": { "LastMessage": { "Text": "hi" } } }""" },
        { "Or(Local.feeling = \"great\", Local.feeling = \"good\")", """{ "Local": { "type": "object", "properties": { "feeling": { "type": "string" } } } }""", """{ "Local": { "feeling": "good" } }""" },
        { "Local.ProgressLedger.is_in_loop.answer || Not(Local.ProgressLedger.is_progress_being_made.answer)", """{ "Local": { "type": "object", "properties": { "ProgressLedger": { "type": "object", "properties": { "is_in_loop": { "type": "object", "properties": { "answer": { "type": "boolean" } } }, "is_progress_being_made": { "type": "object", "properties": { "answer": { "type": "boolean" } } } } } } } }""", """{ "Local": { "ProgressLedger": { "is_in_loop": { "answer": false }, "is_progress_being_made": { "answer": false } } } }""" },
        { "Concatenate(\"https://api.github.com/repos/\", Local.RepoOwner, \"/runtime\")", """{ "Local": { "type": "object", "properties": { "RepoOwner": { "type": "string" } } } }""", """{ "Local": { "RepoOwner": "dotnet" } }""" },
        { "CountRows(Local.NextSpeaker) = 1", """{ "Local": { "type": "object", "properties": { "NextSpeaker": { "type": "array", "items": { "type": "object", "properties": { "name": { "type": "string" } } } } } } }""", """{ "Local": { "NextSpeaker": [ { "name": "CoderAgent" } ] } }""" },
        { "First(Local.NextSpeaker).name", """{ "Local": { "type": "object", "properties": { "NextSpeaker": { "type": "array", "items": { "type": "object", "properties": { "name": { "type": "string" } } } } } } }""", """{ "Local": { "NextSpeaker": [ { "name": "CoderAgent" }, { "name": "WebAgent" } ] } }""" },
        { "Search(Local.AvailableAgents, Local.ProgressLedger.next_speaker.answer, name)", """{ "Local": { "type": "object", "properties": { "ProgressLedger": { "type": "object", "properties": { "next_speaker": { "type": "object", "properties": { "answer": { "type": "string" } } } } }, "AvailableAgents": { "type": "array", "items": { "type": "object", "properties": { "name": { "type": "string" }, "description": { "type": "string" } } } } } } }""", """{ "Local": { "ProgressLedger": { "next_speaker": { "answer": "coder" } }, "AvailableAgents": [ { "name": "WeatherAgent", "description": "weather" }, { "name": "CoderAgent", "description": "code" } ] } }""" },
        { "Concat(ForAll(Local.AvailableAgents, $\"- \" & name & $\": \" & description), Value, \"\n\")", """{ "Local": { "type": "object", "properties": { "AvailableAgents": { "type": "array", "items": { "type": "object", "properties": { "name": { "type": "string" }, "description": { "type": "string" } } } } } } }""", """{ "Local": { "AvailableAgents": [ { "name": "WeatherAgent", "description": "weather" }, { "name": "CoderAgent", "description": "code" } ] } }""" },
        { "Value(System.LastMessageText)", """{ "System": { "type": "object", "properties": { "LastMessageText": { "type": "string" } } } }""", """{ "System": { "LastMessageText": "42" } }""" },
        { "Local.OriginalInput <> Local.ConfirmedInput", """{ "Local": { "type": "object", "properties": { "OriginalInput": { "type": "string" }, "ConfirmedInput": { "type": "string" } } } }""", """{ "Local": { "OriginalInput": "a", "ConfirmedInput": "b" } }""" },
    };

    [Theory]
    [MemberData(nameof(Samples))]
    public void TranslationsGiveTheSameResultAsPowerFx(string powerFx, string schemas, string values)
    {
        Assert.Contains(Corpus.Value.Expressions, e => e.Expression.ReplaceLineEndings("\n") == powerFx);
        var declarations = Declarations.Parse(JsonNode.Parse(schemas)!.AsObject());
        var input = JsonNode.Parse(values)!.AsObject();

        var expected = AllEngines.PowerFx.Compile(powerFx, declarations);
        Assert.True(expected.Succeeded, string.Join("; ", expected.Errors));
        var powerFxResult = expected.Evaluate(input);

        var translation = PowerFxToCel.Translate(powerFx);
        output.WriteLine($"Power Fx: {powerFx}\nCEL:      {translation.Cel}\nnotes:    {string.Join("; ", translation.Notes)}");
        var cel = MafCel.Compile(translation.Cel!, Scopes);
        Assert.True(cel.Succeeded, string.Join("; ", cel.Errors));
        var celResult = cel.Evaluate(input);
        output.WriteLine($"Power Fx gives {powerFxResult}, CEL gives {celResult}");

        Assert.True(powerFxResult.Succeeded && celResult.Succeeded && JsonResults.Equal(powerFxResult.Value, celResult.Value), $"Power Fx {powerFxResult}, CEL {celResult}");
    }
}
