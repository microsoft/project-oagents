using Celly;

namespace Oagents.Expressions;

/// <summary>An expression compiled against its variables: planned for evaluation, or with the errors that stopped it.</summary>
public sealed class CompiledExpression
{
    private static readonly IReadOnlySet<string> None = new HashSet<string>();
    private static readonly IReadOnlyDictionary<string, IReadOnlySet<string>?> NoSelections = new Dictionary<string, IReadOnlySet<string>?>();

    internal CompiledExpression(
        string expression,
        ExpressionVariables variables,
        IReadOnlyList<ExpressionError> errors,
        string? resultType = null,
        CelProgram? program = null,
        bool loops = false,
        IReadOnlySet<string>? references = null,
        IReadOnlyDictionary<string, IReadOnlySet<string>?>? selectedFields = null)
    {
        Expression = expression;
        Variables = variables;
        Errors = errors;
        ResultType = resultType;
        Program = program;
        Loops = loops;
        References = references ?? None;
        SelectedFields = selectedFields ?? NoSelections;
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

    /// <summary>
    /// Gets the variables that the expression reads: those that it names, but where a comprehension or a binding gives the
    /// name a value of its own. Empty when the expression didn't compile.
    /// </summary>
    /// <remarks>
    /// An evaluation reads only these, so values for the others needn't be bound: a host can bind an expensive value, such as
    /// one parsed from a payload, for the expressions that read it alone.
    /// </remarks>
    public IReadOnlySet<string> References { get; }

    /// <summary>
    /// Gets, for each variable that the expression reads, the fields of its value that it selects, as <c>tenantid</c> in
    /// <c>has(event.tenantid)</c> and <c>address</c> in <c>input.address.city</c>; or null for a variable that it reads
    /// otherwise, whole, as by comparing it, indexing it or passing it to a function. Empty when the expression didn't compile.
    /// </summary>
    /// <remarks>
    /// An evaluation reads only these fields of the variable's value, so a host can bind a large value with only the
    /// properties that its expressions read. Binding checks less of it then: the properties left out aren't checked against
    /// their schemas. To keep the checks that stop an expression and a .NET handler from reading different values, keep every
    /// occurrence of each property read, and the properties whose names differ from one only in case, which
    /// <see cref="IExpressionEvaluator.Bind"/> refuses.
    /// </remarks>
    public IReadOnlyDictionary<string, IReadOnlySet<string>?> SelectedFields { get; }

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
