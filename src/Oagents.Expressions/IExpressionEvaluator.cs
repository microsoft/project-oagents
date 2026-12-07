using System.Text.Json;

namespace Oagents.Expressions;

/// <summary>
/// Compiles and evaluates CEL expressions, the language of Oagents' conditions, approval rules, policies, filters and
/// mappings (ADR-0006).
/// </summary>
/// <remarks>
/// <para>
/// Variables are declared with JSON Schemas (<see cref="ExpressionVariables"/>), as Oagents' payloads are, so compiling an
/// expression checks its names and types: a misspelled field, or a number compared with text, is an error before anything
/// is evaluated. Binding converts the variables' JSON values by the same schemas.
/// </para>
/// <para>
/// An expression's error, such as reading a field that a value lacks, fails its <see cref="ExpressionResult"/> rather than
/// throwing, and a rule fails with it instead of passing. <see cref="ExpressionLimits"/> bound each evaluation's comprehensions: an iteration
/// budget, and a deadline as a backstop.
/// </para>
/// </remarks>
public interface IExpressionEvaluator
{
    /// <summary>Parses and type-checks an expression against its variables, and plans its evaluation.</summary>
    /// <param name="expression">The CEL expression.</param>
    /// <param name="variables">The variables that the expression may use.</param>
    /// <returns>The compiled expression; or, since a bad expression doesn't throw, its errors.</returns>
    CompiledExpression Compile(string expression, ExpressionVariables variables);

    /// <summary>Converts the variables' JSON values by their schemas, for any expression compiled against them.</summary>
    /// <param name="variables">The variables.</param>
    /// <param name="values">
    /// Values for some or all of the variables. An expression that reads a variable without one fails; and one that reads a
    /// variable whose value has a part that doesn't match its schema, such as text where the schema has a number. A property
    /// that's null where its schema doesn't take null counts as absent.
    /// </param>
    /// <returns>The values, which hold no reference to <paramref name="values"/>, for evaluations on any thread.</returns>
    /// <exception cref="ArgumentException">A value is for a name that isn't one of the variables.</exception>
    BoundVariables Bind(ExpressionVariables variables, IReadOnlyDictionary<string, JsonElement> values);

    /// <summary>Evaluates a compiled expression with bound values, within limits.</summary>
    /// <param name="expression">An expression that compiled.</param>
    /// <param name="variables">Values bound for the variables that the expression was compiled against.</param>
    /// <param name="limits">The evaluation's limits; <see cref="ExpressionLimits.Default"/> when null.</param>
    /// <returns>The expression's value, or why it has none.</returns>
    /// <exception cref="ArgumentException">The expression didn't compile, or the values are bound for other variables.</exception>
    ExpressionResult Evaluate(CompiledExpression expression, BoundVariables variables, ExpressionLimits? limits = null);
}
