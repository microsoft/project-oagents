using System.Text.Json;

namespace Oagents.Expressions.Tests;

/// <summary>Variables, values and evaluations, written as JSON, for the tests.</summary>
internal static class Cel
{
    public static CelExpressionEvaluator Evaluator { get; } = new();

    /// <summary>Variables from <c>{ "name": schema, … }</c>.</summary>
    public static ExpressionVariables Variables(string schemas) =>
        new(Json(schemas).EnumerateObject().Select(p => KeyValuePair.Create(p.Name, p.Value)));

    /// <summary>Values from <c>{ "name": value, … }</c>.</summary>
    public static BoundVariables Bind(ExpressionVariables variables, string values) =>
        Evaluator.Bind(variables, Json(values).EnumerateObject().ToDictionary(p => p.Name, p => p.Value));

    /// <summary>Compiles an expression that has no errors.</summary>
    public static CompiledExpression Compile(string expression, ExpressionVariables variables)
    {
        var compiled = Evaluator.Compile(expression, variables);
        Assert.True(compiled.Succeeded, $"{expression}: {string.Join("; ", compiled.Errors)}");
        return compiled;
    }

    public static ExpressionResult Evaluate(string expression, ExpressionVariables variables, string values = "{}", ExpressionLimits? limits = null) =>
        Evaluator.Evaluate(Compile(expression, variables), Bind(variables, values), limits);

    /// <summary>The value of an expression that succeeds, as JSON text.</summary>
    public static string Value(string expression, ExpressionVariables variables, string values = "{}")
    {
        var result = Evaluate(expression, variables, values);
        Assert.True(result.Succeeded, $"{expression}: {result}");
        return result.ToJson()?.ToJsonString() ?? "null";
    }

    public static JsonElement Json(string json) => JsonSerializer.Deserialize<JsonElement>(json);
}
