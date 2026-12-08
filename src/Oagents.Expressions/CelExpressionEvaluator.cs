using System.Diagnostics;
using System.Text.Json;
using Celly.Ast;
using Celly.Common;
using Celly.Interpreter;
using Celly.Values;
using Oagents.Expressions.Internal;

namespace Oagents.Expressions;

/// <summary>
/// The CEL evaluator, on Celly (ADR-0006), in the Oagents environment: the strings, math, optionals, bindings and
/// two-variable comprehension libraries, Kubernetes' list functions, and comparisons across int, uint and double.
/// </summary>
/// <remarks>It has no state: one instance can serve a process, on any thread.</remarks>
public sealed class CelExpressionEvaluator : IExpressionEvaluator
{
    /// <summary>The error that reading a variable gives once an evaluation's deadline has passed.</summary>
    internal const string DeadlineExceeded = "deadline exceeded";

    /// <inheritdoc />
    public CompiledExpression Compile(string expression, ExpressionVariables variables)
    {
        ArgumentNullException.ThrowIfNull(expression);
        ArgumentNullException.ThrowIfNull(variables);
        var environment = variables.Environment;
        try
        {
            var parsed = environment.Parse(expression);
            if (parsed.HasErrors || parsed.Ast is not { } ast)
            {
                return Failed(expression, variables, parsed.Issues);
            }

            var check = environment.Check(ast);
            if (check.HasErrors)
            {
                return Failed(expression, variables, check.Issues);
            }

            // The variables that the expression reads, and the fields of each that it selects.
            var selections = Selections.Of(ast.Expr, variables.Schemas.ContainsKey);
            return new CompiledExpression(
                expression,
                variables,
                [],
                check.TypeOf(ast.Expr).ToString(),
                OagentsCel.Plan(environment, ast),
                loops: AstTools.DescendantsAndSelf(ast.Expr).Any(e => e is ComprehensionExpr),
                selections.Keys.ToHashSet(StringComparer.Ordinal),
                selections);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Celly reports what's wrong with an expression rather than throwing; this is for an expression that it fails on.
            return new CompiledExpression(expression, variables, [new ExpressionError($"{exception.GetType().Name}: {exception.Message}", null, null)]);
        }
    }

    /// <inheritdoc />
    public BoundVariables Bind(ExpressionVariables variables, IReadOnlyDictionary<string, JsonElement> values)
    {
        ArgumentNullException.ThrowIfNull(variables);
        ArgumentNullException.ThrowIfNull(values);
        var bound = new Dictionary<string, CelValue>(values.Count, StringComparer.Ordinal);
        foreach (var (name, value) in values)
        {
            if (!variables.Nodes.TryGetValue(name, out var schema))
            {
                var declared = variables.Nodes.Count == 0 ? "none" : string.Join(", ", variables.Nodes.Keys.Select(k => $"'{k}'"));
                throw new ArgumentException($"'{name}' isn't one of the variables, which are {declared}.", nameof(values));
            }

            bound[name] = JsonValues.Bind(name, value, schema);
        }

        return new BoundVariables(variables, bound);
    }

    /// <inheritdoc />
    public ExpressionResult Evaluate(CompiledExpression expression, BoundVariables variables, ExpressionLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(expression);
        ArgumentNullException.ThrowIfNull(variables);
        if (expression.Program is not { } program)
        {
            throw new ArgumentException($"'{expression.Expression}' didn't compile, so it can't be evaluated: {expression.Errors[0]}", nameof(expression));
        }

        if (!ReferenceEquals(variables.Variables, expression.Variables))
        {
            throw new ArgumentException("The values are bound for other variables than the expression was compiled against.", nameof(variables));
        }

        limits ??= ExpressionLimits.Default;
        try
        {
            var value = expression.Loops
                ? program.Eval(new Deadline(variables.Values, limits.Timeout), new EvalLimits { MaxIterations = limits.MaxIterations })
                : program.Eval(variables.Activation);
            return ExpressionResult.Of(value, limits);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Celly returns an expression's errors as values; this is for an evaluation that it fails on, which fails closed.
            return ExpressionResult.Failed($"{exception.GetType().Name}: {exception.Message}");
        }
    }

    private static CompiledExpression Failed(string expression, ExpressionVariables variables, IEnumerable<CelIssue> issues)
    {
        List<ExpressionError> errors =
        [
            .. issues.Where(i => i.Severity == IssueSeverity.Error).Select(i => i.Location.Line > 0
                ? new ExpressionError(i.Message, i.Location.Line, i.Location.Column + 1)
                : new ExpressionError(i.Message, null, null)),
        ];
        return new CompiledExpression(expression, variables, errors.Count > 0 ? errors : [new ExpressionError("The expression doesn't compile.", null, null)]);
    }

    /// <summary>
    /// The values of one evaluation with a deadline, which it checks on every 64th read of a variable. Once the deadline has
    /// passed, every read gives an error, which ends each comprehension in turn: Celly checks its cancellation token only on
    /// every 1,024th iteration, and ends just the innermost comprehension (spike S6, UPSTREAM.md, Celly 2).
    /// </summary>
    private sealed class Deadline(IReadOnlyDictionary<string, CelValue> values, TimeSpan timeout) : IActivation
    {
        private static readonly ErrorValue Passed = new(DeadlineExceeded);

        private readonly long _deadline = Stopwatch.GetTimestamp() + (long)Math.Ceiling(timeout.TotalSeconds * Stopwatch.Frequency);
        private int _reads;
        private bool _passed;

        public bool TryFind(string name, out CelValue value)
        {
            if (_passed || ((++_reads & 63) == 0 && Stopwatch.GetTimestamp() >= _deadline))
            {
                _passed = true;
                value = Passed;
                return true;
            }

            return values.TryGetValue(name, out value!);
        }
    }
}
