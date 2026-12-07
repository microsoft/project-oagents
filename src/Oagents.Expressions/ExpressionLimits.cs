namespace Oagents.Expressions;

/// <summary>The bounds of one evaluation, so that an expression that would run too long fails instead.</summary>
/// <remarks>
/// The iteration budget bounds an expression's comprehensions exactly; the deadline is a backstop, for iterations that each
/// take long. An expression without a comprehension is evaluated without them: it has no iterations to count, and reads its
/// variables only where it names them. Neither bounds one function's call, such as <c>replace()</c> of a long text, which
/// estimating an expression's cost from its schemas' size bounds, as it's registered, will (P4-03).
/// </remarks>
public sealed record ExpressionLimits
{
    /// <summary>Gets the default limits: 100,000 iterations, and a second.</summary>
    public static ExpressionLimits Default { get; } = new();

    /// <summary>
    /// Gets the most iterations that one evaluation may run, across all of its comprehensions: <c>all</c>, <c>exists</c>,
    /// <c>exists_one</c>, <c>map</c>, <c>filter</c> and the two-variable comprehensions. 100,000 by default, which spike S6's
    /// comprehension bomb ran in about 0.1 s.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value isn't positive.</exception>
    public long MaxIterations
    {
        get;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            field = value;
        }
    } = 100_000;

    /// <summary>
    /// Gets how long one evaluation may run: one second by default. The evaluation checks its deadline as it reads its
    /// variables, so an expression that runs on without reading them, such as one that only builds a string, runs to the
    /// end of its iteration budget.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value isn't positive, or is more than a day.</exception>
    public TimeSpan Timeout
    {
        get;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, TimeSpan.Zero);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, TimeSpan.FromDays(1));
            field = value;
        }
    } = TimeSpan.FromSeconds(1);
}
