using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Oagents.Expressions.Tests.Corpus;

/// <summary>
/// Spike S6's corpus (<c>spikes/S6-Expressions/Corpus/cases.yaml</c>, P1-10): the expressions that Oagents needs, from
/// the marketing sample's campaign, the design plan's claims workflow and invoice agent, <c>AgentPolicy</c> rules and
/// CloudEvents filters, each with examples of its inputs and results. Every case's CEL answer passes its examples.
/// </summary>
public sealed partial class CorpusTests
{
    private static readonly Lazy<IReadOnlyList<Case>> Cases = new(Load);

    public static TheoryData<string> Ids => [.. Cases.Value.Select(c => c.Id)];

    [Fact]
    public void CelExpressesEveryTaskOfTheCorpus()
    {
        Assert.InRange(Cases.Value.Count, 29, 1000);
        Assert.All(Cases.Value, c => Assert.True(c.Cel is not null, $"{c.Id} has no CEL answer"));
        Assert.InRange(Cases.Value.Sum(c => c.Examples.Count), 77, 10_000);
    }

    [Theory]
    [MemberData(nameof(Ids))]
    public void TheAnswerPassesItsExamples(string id)
    {
        var @case = Cases.Value.Single(c => c.Id == id);
        var variables = new ExpressionVariables(@case.Variables.Select(v => KeyValuePair.Create(v.Key, JsonSerializer.SerializeToElement(v.Value))));
        var compiled = Cel.Evaluator.Compile(@case.Cel!, variables);
        Assert.True(compiled.Succeeded, $"{@case.Cel}: {string.Join("; ", compiled.Errors)}");

        foreach (var (example, i) in @case.Examples.Select((e, i) => (e, i + 1)))
        {
            var bound = Cel.Evaluator.Bind(variables, example.Input.ToDictionary(p => p.Key, p => JsonSerializer.SerializeToElement(p.Value)));
            var result = Cel.Evaluator.Evaluate(compiled, bound);

            Assert.True(result.Succeeded, $"example {i}: {result}");
            Assert.True(Same(example.Expect, result.ToJson()), $"example {i} gives {result}, not {example.Expect?.ToJsonString() ?? "null"}");
        }
    }

    /// <summary>JSON values alike, with numbers alike within a relative 1e-9, whether written as integers or not.</summary>
    private static bool Same(JsonNode? expected, JsonNode? actual) => (expected, actual) switch
    {
        (null, null) => true,
        (JsonObject e, JsonObject a) => e.Count == a.Count && e.All(p => a.TryGetPropertyValue(p.Key, out var v) && Same(p.Value, v)),
        (JsonArray e, JsonArray a) => e.Count == a.Count && e.Zip(a).All(pair => Same(pair.First, pair.Second)),
        (JsonValue e, JsonValue a) when e.GetValueKind() == JsonValueKind.Number && a.GetValueKind() == JsonValueKind.Number =>
            Math.Abs(Number(e) - Number(a)) <= 1e-9 * Math.Max(1, Math.Abs(Number(e))),
        (JsonValue e, JsonValue a) => JsonNode.DeepEquals(e, a),
        _ => false,
    };

    private static double Number(JsonValue value) => double.Parse(value.ToJsonString(), CultureInfo.InvariantCulture);

    private sealed record Example(JsonObject Input, JsonNode? Expect);

    private sealed record Case(string Id, IReadOnlyDictionary<string, JsonNode?> Variables, string? Cel, IReadOnlyList<Example> Examples);

    private static List<Case> Load()
    {
        var yaml = new YamlStream();
        using (var reader = File.OpenText(Path.Combine(AppContext.BaseDirectory, "Corpus", "cases.yaml")))
        {
            yaml.Load(reader);
        }

        var root = ToJson(yaml.Documents[0].RootNode)!.AsObject();
        var schemas = root["schemas"]!.AsObject();
        return
        [
            .. root["cases"]!.AsArray().Select(node => new Case(
                (string)node!["id"]!,
                node["variables"]!.AsObject().ToDictionary(
                    v => v.Key,
                    v => v.Value is JsonValue name ? schemas[name.GetValue<string>()]?.DeepClone() : v.Value?.DeepClone()),
                (string?)node["cel"],
                [.. node["examples"]!.AsArray().Select(e => new Example(e!["input"]!.AsObject(), e["expect"]?.DeepClone()))])),
        ];
    }

    /// <summary>YAML as JSON, with plain scalars resolved by YAML 1.2's core schema: null, booleans, integers, floats, or strings.</summary>
    private static JsonNode? ToJson(YamlNode node) => node switch
    {
        YamlMappingNode map => new JsonObject(map.Children.Select(p => KeyValuePair.Create(((YamlScalarNode)p.Key).Value!, ToJson(p.Value)))),
        YamlSequenceNode list => new JsonArray([.. list.Children.Select(ToJson)]),
        YamlScalarNode { Style: ScalarStyle.Plain, Value: var plain } => plain switch
        {
            null or "" or "~" or "null" or "Null" or "NULL" => null,
            "true" or "True" or "TRUE" => JsonValue.Create(true),
            "false" or "False" or "FALSE" => JsonValue.Create(false),
            _ when Integer().IsMatch(plain) => JsonValue.Create(long.Parse(plain, CultureInfo.InvariantCulture)),
            _ when Float().IsMatch(plain) => JsonValue.Create(double.Parse(plain, CultureInfo.InvariantCulture)),
            _ => JsonValue.Create(plain),
        },
        YamlScalarNode scalar => JsonValue.Create(scalar.Value),
        _ => throw new InvalidDataException($"Unexpected YAML node {node.NodeType} at {node.Start}"),
    };

    [GeneratedRegex(@"^[-+]?[0-9]+$")]
    private static partial Regex Integer();

    [GeneratedRegex(@"^[-+]?(\.[0-9]+|[0-9]+(\.[0-9]*)?)([eE][-+]?[0-9]+)?$")]
    private static partial Regex Float();
}
