using System.Text.Json;

namespace Oagents.Expressions.Tests;

/// <summary>
/// The evaluator's contract: an expression compiles against its variables' schemas or reports its mistakes with their
/// positions; values are bound once for every expression of their variables; and an evaluation gives a value or says why
/// not, without throwing, so that a rule fails closed.
/// </summary>
public sealed class ExpressionEvaluatorTests
{
    private static readonly ExpressionVariables Order = Cel.Variables("""
        {
          "input": {
            "type": "object",
            "properties": {
              "amount": { "type": "number" },
              "tags": { "type": "array", "items": { "type": "string" } },
              "address": { "type": "object", "properties": { "city": { "type": "string" } } },
              "labels": { "type": "object", "additionalProperties": { "type": "string" } },
              "at": { "type": "string", "format": "date-time" },
              "previous": { "type": ["string", "null"], "format": "date-time" }
            }
          }
        }
        """);

    [Fact]
    public void AConditionCompilesAgainstItsVariablesSchemasAndEvaluatesWithTheirValues()
    {
        var compiled = Cel.Compile("input.amount > 500 && input.tags.exists(t, t == 'urgent')", Order);

        var result = Cel.Evaluator.Evaluate(compiled, Cel.Bind(Order, """{ "input": { "amount": 750, "tags": ["new", "urgent"] } }"""));

        Assert.Equal("bool", compiled.ResultType);
        Assert.Equal(ExpressionOutcome.Value, result.Outcome);
        Assert.True(result.IsTrue);
        Assert.Null(result.Error);
    }

    [Theory]
    [InlineData("input.amout > 500", "undefined field 'amout'", 1, 6)]
    [InlineData("input.amount + 100 > 500.0", "found no matching overload for '_+_' applied to '(double, int)'", 1, 14)]
    [InlineData("input.address.cty == 'Oslo'", "undefined field 'cty'", 1, 14)]
    [InlineData("now() > input.at", "undeclared reference to 'now'", 1, 1)]
    [InlineData("input.amount > 500 &&\n  input.tag.size() > 0", "undefined field 'tag'", 2, 8)]
    [InlineData("input.amount >", "unexpected token", 1, 15)]
    public void AMistakeIsAnErrorWithItsPositionBeforeAnythingIsEvaluated(string expression, string message, int line, int column)
    {
        var compiled = Cel.Evaluator.Compile(expression, Order);

        Assert.False(compiled.Succeeded);
        Assert.Null(compiled.ResultType);
        var error = compiled.Errors[0];
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
        Assert.Equal((line, column), (error.Line, error.Column));
        Assert.StartsWith($"{line}:{column}: ", error.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("((((")]
    [InlineData("'unterminated")]
    [InlineData("input.amount > 500 and true")]
    [InlineData("input.amount = 750")]
    public void AnExpressionThatIsntOneDoesntThrow(string expression)
    {
        var compiled = Cel.Evaluator.Compile(expression, Order);

        Assert.False(compiled.Succeeded);
        Assert.NotEmpty(compiled.Errors);
    }

    [Fact]
    public void AnExpressionThatDidntCompileCantBeEvaluated()
    {
        var compiled = Cel.Evaluator.Compile("input.amout > 500", Order);

        var refused = Assert.Throws<ArgumentException>(() => Cel.Evaluator.Evaluate(compiled, Cel.Bind(Order, "{}")));

        Assert.Contains("'input.amout > 500' didn't compile, so it can't be evaluated: 1:6: undefined field 'amout'", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ValuesAreBoundForTheirVariablesOnly()
    {
        var unknown = Assert.Throws<ArgumentException>(() => Cel.Bind(Order, """{ "inptu": {} }"""));
        var other = Cel.Variables("""{ "input": { "type": "object", "properties": { "amount": { "type": "number" } } } }""");
        var elsewhere = Assert.Throws<ArgumentException>(() => Cel.Evaluator.Evaluate(Cel.Compile("input.amount > 1.0", Order), Cel.Bind(other, """{ "input": { "amount": 2 } }""")));

        Assert.Contains("'inptu' isn't one of the variables, which are 'input'.", unknown.Message, StringComparison.Ordinal);
        Assert.Contains("The values are bound for other variables than the expression was compiled against.", elsewhere.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void OneBindingServesEveryExpressionOfItsVariablesOnAnyThread()
    {
        string[] rules = ["input.amount > 500", "input.tags.exists(t, t == 'urgent')", "input.labels['team'] == 'billing'", "has(input.address)"];
        var compiled = rules.Select(rule => Cel.Compile(rule, Order)).ToArray();
        var bound = Cel.Bind(Order, """{ "input": { "amount": 750, "tags": ["urgent"], "labels": { "team": "billing" } } }""");

        var answers = new bool[1000][];
        Parallel.For(0, answers.Length, i => answers[i] = [.. compiled.Select(rule => Cel.Evaluator.Evaluate(rule, bound).IsTrue)]);

        Assert.All(answers, answer => Assert.Equal([true, true, true, false], answer));
    }

    [Fact]
    public void AVariableWithoutAValueFailsAnExpressionThatReadsIt()
    {
        var unread = Cel.Evaluate("true || input.amount > 1.0", Order);
        var read = Cel.Evaluate("input.amount > 1.0", Order);

        Assert.True(unread.IsTrue);
        Assert.Equal(ExpressionOutcome.Error, read.Outcome);
        Assert.False(read.IsTrue);
    }

    [Theory]
    [InlineData("input.amount > 500", true)]
    [InlineData("input.amount < 500", false)]
    [InlineData("input.address.city == 'Oslo'", false)]
    [InlineData("input.amount", false)]
    [InlineData("'true'", false)]
    public void OnlyTrueIsTrueSoARuleFailsClosed(string rule, bool isTrue)
    {
        // An error (input has no address), a number and a string aren't true either.
        Assert.Equal(isTrue, Cel.Evaluate(rule, Order, """{ "input": { "amount": 750 } }""").IsTrue);
    }

    [Theory]
    [InlineData("input.amount", "double")]
    [InlineData("input.tags", "list(string)")]
    [InlineData("input.address", "oagents.input.address")]
    [InlineData("input.labels", "map(string, string)")]
    [InlineData("input.at", "google.protobuf.Timestamp")]
    [InlineData("input.previous", "dyn")]
    [InlineData("input.tags.map(t, size(t))", "list(int)")]
    public void TheResultTypeIsWhatTheCheckerDeduced(string expression, string type) => Assert.Equal(type, Cel.Compile(expression, Order).ResultType);

    [Theory]
    [InlineData("duration('1.5s')", "\"1.5s\"")]
    [InlineData("timestamp('2026-12-07T10:00:00.5Z')", "\"2026-12-07T10:00:00.5Z\"")]
    [InlineData("b'abc'", "\"YWJj\"")]
    [InlineData("1.0 / 0.0", "\"Infinity\"")]
    [InlineData("-1.0 / 0.0", "\"-Infinity\"")]
    [InlineData("0.0 / 0.0", "\"NaN\"")]
    [InlineData("18446744073709551615u", "18446744073709551615")]
    [InlineData("{1: 'a', true: 'b', 'c': [1, 2.5, null]}", """{"1":"a","true":"b","c":[1,2.5,null]}""")]
    [InlineData("{1: 'a', '1': 'b'}", """{"1":"b"}""")]
    [InlineData("optional.of(2)", "2")]
    [InlineData("optional.none()", "null")]
    [InlineData("int", "\"int\"")]
    public void AValueIsGivenAsJson(string expression, string json) => Assert.Equal(json, Cel.Value(expression, ExpressionVariables.None));

    [Fact]
    public void AFailedEvaluationSaysWhyAndHasNoValue()
    {
        var result = Cel.Evaluate("input.address.city == 'Oslo'", Order, """{ "input": {} }""");

        Assert.False(result.Succeeded);
        Assert.Equal("no such key: address", result.Error);
        Assert.Null(result.ToJson());
        Assert.Equal("Error: no such key: address", result.ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("1st")]
    [InlineData("first-name")]
    [InlineData("in")]
    [InlineData("null")]
    [InlineData("int")]
    [InlineData("type")]
    public void AVariableIsNamedByAnIdentifierThatIsntReserved(string name)
    {
        var refused = Assert.Throws<ArgumentException>(() => new ExpressionVariables([KeyValuePair.Create(name, Cel.Json("true"))]));

        Assert.Contains($"'{name}' can't name a variable", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AVariableIsDeclaredOnceWithASchema()
    {
        var twice = Assert.Throws<ArgumentException>(() => new ExpressionVariables([KeyValuePair.Create("input", Cel.Json("true")), KeyValuePair.Create("input", Cel.Json("{}"))]));
        var number = Assert.Throws<ArgumentException>(() => new ExpressionVariables([KeyValuePair.Create("input", Cel.Json("5"))]));

        Assert.Contains("Variable 'input' is declared twice.", twice.Message, StringComparison.Ordinal);
        Assert.Contains("The schema of variable 'input' is Number, which isn't a JSON Schema", number.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void VariablesKeepTheirSchemasWhateverHappensToTheirDocuments()
    {
        ExpressionVariables variables;
        using (var document = JsonDocument.Parse("""{ "type": "object", "properties": { "amount": { "type": "number" } } }"""))
        {
            variables = new ExpressionVariables([KeyValuePair.Create("input", document.RootElement)]);
        }

        Assert.Equal(JsonValueKind.Object, variables.Schemas["input"].GetProperty("properties").ValueKind);
        Assert.True(Cel.Evaluate("input.amount > 1.0", variables, """{ "input": { "amount": 2 } }""").IsTrue);
    }
}
