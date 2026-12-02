using System.Text.Json.Nodes;
using Spikes.Declarative.Definitions;
using Spikes.Expressions.Engines;

namespace Spikes.Expressions.Corpus;

public sealed record Example(JsonObject Input, JsonNode? Expect);

/// <summary>One task, its variables, the reference answer in each language, and examples that check an answer.</summary>
public sealed record Case(
    string Id,
    string Use,
    string Task,
    JsonObject VariableSchemas,
    Declarations Declarations,
    string? Cel,
    string? PowerFx,
    string? Note,
    IReadOnlyList<Example> Examples)
{
    public string? In(Language language) => language == Language.Cel ? Cel : PowerFx;

    public override string ToString() => Id;
}

public static class CorpusFile
{
    private static readonly Lazy<IReadOnlyList<Case>> Cases = new(() => Load(Path.Combine(AppContext.BaseDirectory, "Corpus", "cases.yaml")));

    public static IReadOnlyList<Case> All => Cases.Value;

    public static Case Get(string id) => All.Single(c => c.Id == id);

    public static IReadOnlyList<Case> Load(string path)
    {
        var root = YamlDefinitionReader.Read(File.ReadAllText(path), new DefinitionLimits()).Root!.AsObject();
        var schemas = root["schemas"]!.AsObject();
        var cases = new List<Case>();
        foreach (var node in root["cases"]!.AsArray())
        {
            var item = node!.AsObject();
            var variables = new JsonObject();
            foreach (var (name, schema) in item["variables"]!.AsObject())
            {
                variables[name] = schema is JsonValue reference
                    ? schemas[reference.GetValue<string>()]?.DeepClone() ?? throw new InvalidDataException($"{item["id"]}: no schema '{reference}'")
                    : schema!.DeepClone();
            }

            cases.Add(new Case(
                Id: (string)item["id"]!,
                Use: (string)item["use"]!,
                Task: (string)item["task"]!,
                VariableSchemas: variables,
                Declarations: Declarations.Parse(variables),
                Cel: (string?)item["cel"],
                PowerFx: (string?)item["powerfx"],
                Note: (string?)item["note"],
                Examples: [.. item["examples"]!.AsArray().Select(e => new Example(e!["input"]!.AsObject(), e["expect"]?.DeepClone()))]));
        }

        var duplicate = cases.GroupBy(c => c.Id).FirstOrDefault(g => g.Count() > 1);
        return duplicate is null ? cases : throw new InvalidDataException($"Two cases are named '{duplicate.Key}'.");
    }
}

/// <summary>Runs an answer to a case on an engine: it must compile, and give each example's expected result.</summary>
public static class CaseRunner
{
    public sealed record Result(bool Compiled, bool Passed, string? Detail)
    {
        public override string ToString() => Passed ? "passes" : Detail!;
    }

    public static Result Run(IExpressionEngine engine, Case @case, string expression)
    {
        var compiled = engine.Compile(expression, @case.Declarations);
        if (!compiled.Succeeded)
        {
            return new(false, false, $"doesn't compile: {compiled.Errors[0]}");
        }

        for (var i = 0; i < @case.Examples.Count; i++)
        {
            var example = @case.Examples[i];
            var outcome = compiled.Evaluate(example.Input);
            if (!outcome.Succeeded)
            {
                return new(true, false, $"example {i + 1} fails: {outcome.Error}");
            }

            if (!JsonResults.Equal(example.Expect, outcome.Value))
            {
                return new(true, false, $"example {i + 1} gives {outcome.Value?.ToJsonString() ?? "null"}, not {example.Expect?.ToJsonString() ?? "null"}");
            }
        }

        return new(true, true, null);
    }
}

/// <summary>Compares results: numbers by value within a relative 1e-9, whether integers, doubles or decimals.</summary>
public static class JsonResults
{
    public static bool Equal(JsonNode? expected, JsonNode? actual)
    {
        switch (expected, actual)
        {
            case (null, null):
                return true;
            case (JsonObject e, JsonObject a):
                return e.Count == a.Count && e.All(p => a.TryGetPropertyValue(p.Key, out var v) && Equal(p.Value, v));
            case (JsonArray e, JsonArray a):
                return e.Count == a.Count && e.Zip(a).All(pair => Equal(pair.First, pair.Second));
            case (JsonValue e, JsonValue a) when IsNumber(e) && IsNumber(a):
                var x = double.Parse(e.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture);
                var y = double.Parse(a.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture);
                return x == y || Math.Abs(x - y) <= 1e-9 * Math.Max(Math.Abs(x), Math.Abs(y));
            case (JsonValue e, JsonValue a):
                return JsonNode.DeepEquals(e, a);
            default:
                return false;
        }
    }

    private static bool IsNumber(JsonValue value) => value.GetValueKind() == System.Text.Json.JsonValueKind.Number;
}
