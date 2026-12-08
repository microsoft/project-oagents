using Celly;

namespace Oagents.Expressions;

/// <summary>An expression compiled against its variables: planned for evaluation, or with the errors that stopped it.</summary>
public sealed class CompiledExpression
{
    internal CompiledExpression(string expression, ExpressionVariables variables, IReadOnlyList<ExpressionError> errors, string? resultType = null, CelProgram? program = null, bool loops = false)
    {
        Expression = expression;
        Variables = variables;
        Errors = errors;
        ResultType = resultType;
        Program = program;
        Loops = loops;
    }

    /// <summary>Gets the expression.</summary>
    public string Expression { get; }

    /// <summary>Gets the variables that the expression was compiled against, which its evaluations bind values for.</summary>
    public ExpressionVariables Variables { get; }

    /// <summary>Gets the errors found as the expression compiled, where it has any: in its syntax, a name or a type.</summary>
    public IReadOnlyList<ExpressionError> Errors { get; }

    /// <summary>Gets whether the expression compiled, and so can be evaluated.</summary>
    public bool Succeeded => Errors.Count == 0;

    /// <summary>
    /// Gets the CEL type that the checker deduced for the expression's value, such as <c>bool</c>, <c>list(string)</c> or
    /// <c>dyn</c>; null when the expression didn't compile. A condition or a rule is a <c>bool</c>.
    /// </summary>
    public string? ResultType { get; }

    /// <summary>Gets the planned evaluation, when the expression compiled.</summary>
    internal CelProgram? Program { get; }

    /// <summary>
    /// Gets whether the expression has a comprehension, without which its evaluation needs no limits: it has no iterations to
    /// count, and reads its variables only where it names them.
    /// </summary>
    internal bool Loops { get; }

    /// <inheritdoc />
    public override string ToString() => Expression;
}
