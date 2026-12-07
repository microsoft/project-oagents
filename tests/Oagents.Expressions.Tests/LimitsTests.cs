using System.Diagnostics;
using System.Text.Json;

namespace Oagents.Expressions.Tests;

/// <summary>
/// Every evaluation of an expression with a comprehension is bounded: by an iteration budget, which Celly counts exactly
/// across the expression's comprehensions, and by a deadline, a backstop that the evaluation checks as it reads variables.
/// </summary>
public sealed class LimitsTests
{
    private static readonly ExpressionVariables Strings = Cel.Variables("""{ "xs": { "type": "array", "items": { "type": "string" } } }""");

    // Three nested comprehensions over one list of n strings: n³ iterations.
    private const string Bomb = "size(xs.map(a, xs.map(b, xs.map(c, a + b + c))))";

    [Fact]
    public void AComprehensionBombStopsAtItsIterationBudget()
    {
        // 200³ = 8 million iterations, stopped after 100,000.
        var (result, elapsed) = Timed(Bomb, 200, ExpressionLimits.Default);

        Assert.Equal(ExpressionOutcome.IterationBudgetExceeded, result.Outcome);
        Assert.Equal("the evaluation ran more than its budget of 100,000 iterations", result.Error);
        Assert.False(result.IsTrue);
        Assert.InRange(elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData(19, ExpressionOutcome.IterationBudgetExceeded)]
    [InlineData(20, ExpressionOutcome.Value)]
    public void TheBudgetCountsTheIterationsOfEveryComprehension(long budget, ExpressionOutcome outcome)
    {
        var result = Cel.Evaluate("xs.all(x, x != '') && xs.all(x, size(x) == 1)", Strings, Values(10), new ExpressionLimits { MaxIterations = budget });

        Assert.Equal(outcome, result.Outcome);
    }

    [Fact]
    public void AnEvaluationThatRunsPastItsDeadlineStops()
    {
        // 300³ = 27 million iterations, which take seconds; Celly's cancellation alone would let them run on (UPSTREAM.md, Celly 2).
        var (result, elapsed) = Timed(Bomb, 300, new ExpressionLimits { MaxIterations = long.MaxValue, Timeout = TimeSpan.FromMilliseconds(50) });

        Assert.Equal(ExpressionOutcome.DeadlineExceeded, result.Outcome);
        Assert.Equal("the evaluation ran past its deadline of 50 ms", result.Error);
        Assert.InRange(elapsed, TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(2));
    }

    [Fact]
    public void AnExpressionWithoutAComprehensionIsntLimited()
    {
        var tight = new ExpressionLimits { MaxIterations = 1, Timeout = TimeSpan.FromTicks(1) };

        Assert.True(Cel.Evaluate("size(xs) == 3 && xs[0] + xs[1] == 'xx'", Strings, Values(3), tight).IsTrue);
        Assert.Equal(ExpressionOutcome.IterationBudgetExceeded, Cel.Evaluate("xs.all(x, x == 'x')", Strings, Values(3), tight).Outcome);
    }

    [Fact]
    public void TheLimitsArePositiveAndTheDeadlineIsWithinADay()
    {
        Assert.Equal(100_000, ExpressionLimits.Default.MaxIterations);
        Assert.Equal(TimeSpan.FromSeconds(1), ExpressionLimits.Default.Timeout);
        Assert.Throws<ArgumentOutOfRangeException>(() => new ExpressionLimits { MaxIterations = 0 });
        Assert.Throws<ArgumentOutOfRangeException>(() => new ExpressionLimits { Timeout = TimeSpan.Zero });
        Assert.Throws<ArgumentOutOfRangeException>(() => new ExpressionLimits { Timeout = TimeSpan.FromDays(1) + TimeSpan.FromTicks(1) });
    }

    private static (ExpressionResult Result, TimeSpan Elapsed) Timed(string expression, int strings, ExpressionLimits limits)
    {
        var compiled = Cel.Compile(expression, Strings);
        var bound = Cel.Bind(Strings, Values(strings));
        var stopwatch = Stopwatch.StartNew();
        var result = Cel.Evaluator.Evaluate(compiled, bound, limits);
        return (result, stopwatch.Elapsed);
    }

    private static string Values(int strings) => JsonSerializer.Serialize(new { xs = Enumerable.Repeat("x", strings) });
}
