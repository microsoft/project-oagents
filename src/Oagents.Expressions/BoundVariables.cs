using Celly.Interpreter;
using Celly.Values;

namespace Oagents.Expressions;

/// <summary>Variables' values, converted by their schemas (<see cref="IExpressionEvaluator.Bind"/>).</summary>
/// <remarks>
/// Any expression compiled against the same <see cref="ExpressionVariables"/> can be evaluated with them, on any thread:
/// a set of rules can share one binding.
/// </remarks>
public sealed class BoundVariables
{
    internal BoundVariables(ExpressionVariables variables, Dictionary<string, CelValue> values)
    {
        Variables = variables;
        Values = values;
        Activation = new ValueActivation(values);
    }

    /// <summary>Gets the variables that the values are for.</summary>
    public ExpressionVariables Variables { get; }

    /// <summary>Gets the values, by variable.</summary>
    internal IReadOnlyDictionary<string, CelValue> Values { get; }

    /// <summary>Gets the values for an evaluation without limits.</summary>
    internal IActivation Activation { get; }
}
