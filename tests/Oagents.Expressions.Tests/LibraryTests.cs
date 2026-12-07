namespace Oagents.Expressions.Tests;

/// <summary>
/// The Oagents CEL environment's functions beyond CEL's standard ones: the strings, math, optionals, bindings and
/// two-variable comprehension libraries, Kubernetes' list functions, and comparisons across int, uint and double.
/// </summary>
public sealed class LibraryTests
{
    private static readonly ExpressionVariables Input = Cel.Variables("""
        {
          "input": {
            "type": "object",
            "properties": {
              "amount": { "type": "number" },
              "count": { "type": "integer" },
              "amounts": { "type": "array", "items": { "type": "number" } },
              "counts": { "type": "array", "items": { "type": "integer" } },
              "orders": {
                "type": "array",
                "items": { "type": "object", "properties": { "amounts": { "type": "array", "items": { "type": "number" } } } }
              },
              "address": { "type": "object", "properties": { "city": { "type": "string" } } }
            }
          }
        }
        """);

    private const string Values = """{ "input": { "amount": 750, "count": 3, "amounts": [], "counts": [3, 1, 2], "orders": [{ "amounts": [] }, { "amounts": [2] }] } }""";

    [Theory]
    [InlineData("[1, 2, 3].isSorted()", "true")]
    [InlineData("['a', 'b', 'b', 'c'].isSorted()", "true")]
    [InlineData("[2.0, 1.0].isSorted()", "false")]
    [InlineData("[].isSorted()", "true")]
    [InlineData("[1, 3].sum()", "4")]
    [InlineData("[1.0, 3.5].sum()", "4.5")]
    [InlineData("[1u, 1u].sum() == 2u", "true")]
    [InlineData("[duration('1s'), duration('1m')].sum()", "\"61s\"")]
    [InlineData("[].sum()", "0")]
    [InlineData("[1, 3].min()", "1")]
    [InlineData("[1, 3].max()", "3")]
    [InlineData("['b', 'a', 'c'].max()", "\"c\"")]
    [InlineData("[1, 2.5].max()", "2.5")]
    [InlineData("[timestamp('2026-01-01T00:00:00Z'), timestamp('2025-01-01T00:00:00Z')].min()", "\"2025-01-01T00:00:00Z\"")]
    [InlineData("[1, 2, 2, 3].indexOf(2)", "1")]
    [InlineData("['a', 'b', 'b', 'c'].lastIndexOf('b')", "2")]
    [InlineData("[1.0].indexOf(1.1)", "-1")]
    [InlineData("[].indexOf('string')", "-1")]
    [InlineData("'banana'.indexOf('an')", "1")]
    [InlineData("'banana'.lastIndexOf('an')", "3")]
    public void KubernetesListFunctionsAreThere(string expression, string value) => Assert.Equal(value, Cel.Value(expression, ExpressionVariables.None));

    [Theory]
    [InlineData("[].max()", "max called on empty list")]
    [InlineData("[].min()", "min called on empty list")]
    [InlineData("[1, 9223372036854775807, -5].sum()", "return error for overflow")]
    public void ListFunctionsFailWhereKubernetesDo(string expression, string error) =>
        Assert.Equal(error, Cel.Evaluate(expression, ExpressionVariables.None).Error);

    [Theory]
    [InlineData("input.amounts.sum() + 1.5 == 1.5 && type(input.amounts.sum()) == double")]
    [InlineData("input.amounts.map(a, uint(a)).sum() == 0u")]
    [InlineData("input.amounts.map(a, duration('1s')).sum() == duration('0s')")]
    [InlineData("type(input.counts.filter(c, c > 5).sum()) == int")]
    [InlineData("input.orders.all(o, o.amounts.sum() >= 0.0) && {'total': input.orders.map(o, o.amounts.sum()).sum()}.total == 2.0")]
    public void TheSumOfAnEmptyListIsTheZeroOfTheTypeTheCheckerGaveIt(string expression) =>
        Assert.True(Cel.Evaluate(expression, Input, Values).IsTrue, expression);

    [Theory]
    [InlineData("math.greatest(input.counts)", "3")]
    [InlineData("math.least(input.counts.map(c, c * 2))", "2")]
    [InlineData("math.greatest([1, 5, 2])", "5")]
    [InlineData("math.greatest(1, 2.5)", "2.5")]
    [InlineData("math.least(3u)", "3")]
    [InlineData("math.greatest(input.amount)", "750")]
    public void MathGreatestAndLeastTakeAListVariableAsCelGoDoes(string expression, string value) =>
        Assert.Equal(value, Cel.Value(expression, Input, Values));

    [Fact]
    public void MathGreatestNeedsAnArgument() =>
        Assert.Contains(Cel.Evaluator.Compile("math.greatest()", Input).Errors, e => e.Message.Contains("math.greatest() requires at least one argument", StringComparison.Ordinal));

    [Theory]
    [InlineData("input.amount > 500")]
    [InlineData("input.amount == 750")]
    [InlineData("input.amount != 751")]
    [InlineData("input.count == 3.0 && input.count < 3.5 && input.count >= 3u")]
    [InlineData("1u < 2.5 && 2.5 > 1u && 1 <= 1u")]
    public void NumbersCompareAcrossIntUintAndDouble(string expression) => Assert.True(Cel.Evaluate(expression, Input, Values).IsTrue, expression);

    [Theory]
    [InlineData("'Ada'.lowerAscii() == 'ada' && ['a', 'b'].join('-') == 'a-b' && 'a,b'.split(',') == ['a', 'b']")]
    [InlineData("math.abs(-2) == 2 && math.ceil(1.2) == 2.0")]
    [InlineData("input.?address.city.orValue('none') == 'none' && optional.of(1).hasValue()")]
    [InlineData("cel.bind(x, input.count * 2, x * x) == 36")]
    [InlineData("{'a': 1, 'b': 2}.all(k, v, v > 0) && [1, 2].transformList(i, v, v * 2) == [2, 4]")]
    public void TheExtensionLibrariesAreThere(string expression) => Assert.True(Cel.Evaluate(expression, Input, Values).IsTrue, expression);

    [Theory]
    [InlineData("now()")]
    [InlineData("rand()")]
    [InlineData("uuid()")]
    public void ThereIsNoClockRandomnessOrIdentifier(string expression) =>
        Assert.Contains(Cel.Evaluator.Compile(expression, Input).Errors, e => e.Message.StartsWith("undeclared reference", StringComparison.Ordinal));
}
