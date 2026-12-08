using System.Globalization;
using System.Text.Json.Nodes;
using Celly.Values;
using Oagents.Expressions.Internal;

namespace Oagents.Expressions;

/// <summary>What an evaluation gave: the expression's value, or why it has none.</summary>
public sealed class ExpressionResult
{
    // Celly's error when an evaluation runs past its iteration budget.
    private const string BudgetExceeded = "operation cancelled: evaluation iteration budget exceeded";

    private readonly CelValue? _value;

    private ExpressionResult(ExpressionOutcome outcome, CelValue? value, string? error)
    {
        Outcome = outcome;
        _value = value;
        Error = error;
    }

    /// <summary>Gets whether the evaluation gave a value, or why it didn't.</summary>
    public ExpressionOutcome Outcome { get; }

    /// <summary>Gets whether the evaluation gave a value.</summary>
    public bool Succeeded => Outcome == ExpressionOutcome.Value;

    /// <summary>Gets why the evaluation gave no value, such as <c>no such key: approved</c>; null when it gave one.</summary>
    public string? Error { get; }

    /// <summary>
    /// Gets whether the value is the boolean true: whether a condition holds, or a rule passes. A failed evaluation isn't,
    /// nor a value of another type, so a rule fails closed.
    /// </summary>
    public bool IsTrue => _value is BoolValue { Value: true };

    /// <summary>
    /// Gets whether the value is the boolean false: a condition that doesn't hold, as against one that can't be evaluated, or
    /// that gives a value of another type, which isn't either.
    /// </summary>
    public bool IsFalse => _value is BoolValue { Value: false };

    /// <summary>
    /// Gets the value as JSON: bytes in base64, a timestamp in RFC 3339, a duration in seconds (<c>1.5s</c>), a double that
    /// JSON can't hold as <c>NaN</c>, <c>Infinity</c> or <c>-Infinity</c>, a map's keys as strings, an optional as its value
    /// or null, and a type as its name.
    /// </summary>
    /// <returns>A new node, which the caller owns; null for CEL's null, and when the evaluation gave no value.</returns>
    public JsonNode? ToJson() => _value is null ? null : JsonValues.ToJson(_value);

    /// <summary>Gets the value as JSON text, or the outcome and the error.</summary>
    /// <returns>The result.</returns>
    public override string ToString() => Succeeded ? ToJson()?.ToJsonString() ?? "null" : $"{Outcome}: {Error}";

    internal static ExpressionResult Of(CelValue value, ExpressionLimits limits) => value switch
    {
        ErrorValue { Message: BudgetExceeded } => new(
            ExpressionOutcome.IterationBudgetExceeded,
            null,
            string.Create(CultureInfo.InvariantCulture, $"the evaluation ran more than its budget of {limits.MaxIterations:N0} iterations")),
        ErrorValue { Message: CelExpressionEvaluator.DeadlineExceeded } => new(
            ExpressionOutcome.DeadlineExceeded,
            null,
            string.Create(CultureInfo.InvariantCulture, $"the evaluation ran past its deadline of {limits.Timeout.TotalMilliseconds:N0} ms")),
        ErrorValue error => Failed(error.Message),
        UnknownValue => Failed("the value is unknown"),
        _ => new(ExpressionOutcome.Value, value, null),
    };

    internal static ExpressionResult Failed(string error) => new(ExpressionOutcome.Error, null, error);
}

/// <summary>Whether an evaluation gave a value, or why it didn't.</summary>
public enum ExpressionOutcome
{
    /// <summary>The expression has a value.</summary>
    Value,

    /// <summary>
    /// The expression failed: it read a field that a value lacks, or a variable whose value doesn't match its schema,
    /// divided by zero, or called a function with arguments it doesn't take, for instance.
    /// </summary>
    Error,

    /// <summary>The evaluation ran more iterations than its budget (<see cref="ExpressionLimits.MaxIterations"/>).</summary>
    IterationBudgetExceeded,

    /// <summary>The evaluation ran past its deadline (<see cref="ExpressionLimits.Timeout"/>).</summary>
    DeadlineExceeded,
}
