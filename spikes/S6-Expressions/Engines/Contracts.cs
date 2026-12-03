using System.Text.Json.Nodes;

namespace Spikes.Expressions.Engines;

public enum Language
{
    Cel,
    PowerFx,
}

/// <summary>A position in an expression: line and column, both 1-based.</summary>
public readonly record struct Position(int Line, int Column)
{
    /// <summary>The position of a UTF-16 offset, which is how Power Fx reports spans.</summary>
    public static Position FromOffset(string text, int offset)
    {
        int line = 1, column = 1;
        for (var i = 0; i < Math.Min(offset, text.Length); i++)
        {
            if (text[i] == '\n')
            {
                line++;
                column = 1;
            }
            else
            {
                column++;
            }
        }

        return new(line, column);
    }

    public override string ToString() => $"{Line}:{Column}";
}

/// <summary>An error found before evaluation: a syntax error, an unknown name or function, a type mismatch.</summary>
public sealed record Diagnostic(Position? Position, string Message)
{
    public override string ToString() => Position is { } at ? $"{at}: {Message}" : Message;
}

/// <summary>Bounds on one evaluation. An engine ignores what it can't enforce, and says so in <see cref="IExpressionEngine.Enforces"/>.</summary>
public sealed record Budget
{
    public static Budget None { get; } = new();

    /// <summary>The most comprehension iterations (CEL macros, Power Fx table functions) one evaluation may run; 0 for no limit.</summary>
    public long MaxIterations { get; init; }

    /// <summary>The most memory one evaluation may allocate for strings and tables; 0 for no limit.</summary>
    public long MaxMemoryBytes { get; init; }

    public CancellationToken Cancellation { get; init; }
}

[Flags]
public enum Limits
{
    None = 0,
    Iterations = 1,
    Memory = 2,
    Cancellation = 4,
}

/// <summary>The result of an evaluation: a JSON value, or the evaluation error.</summary>
public sealed record Outcome(JsonNode? Value, string? Error)
{
    public bool Succeeded => Error is null;

    public static Outcome Ok(JsonNode? value) => new(value, null);

    public static Outcome Failed(string error) => new(null, error);

    public override string ToString() => Error is null ? Value?.ToJsonString() ?? "null" : $"error: {Error}";
}

/// <summary>
/// One implementation of an expression language. The variables an expression may use are declared with JSON Schemas, the
/// payload contracts of Oagents (ADR-0005); an engine that can type-check uses them, and every engine converts input
/// values by them, so that a JSON number declared as <c>number</c> is a double even when it is written without a fraction.
/// </summary>
public interface IExpressionEngine
{
    /// <summary>A short, stable name: <c>celly</c>, <c>cel-net</c>, <c>cel-telus</c> or <c>powerfx</c>.</summary>
    string Id { get; }

    /// <summary>The package and its version.</summary>
    string Package { get; }

    Language Language { get; }

    /// <summary>Whether compiling checks names and types against the declarations, or only parses.</summary>
    bool TypeChecks { get; }

    Limits Enforces { get; }

    /// <summary>Parses, type-checks where the engine can, and plans. Never throws for a bad expression: its errors are in the result.</summary>
    ICompiled Compile(string expression, Declarations declarations);
}

public interface ICompiled
{
    string Expression { get; }

    /// <summary>The errors found before evaluation; empty when the expression compiled.</summary>
    IReadOnlyList<Diagnostic> Errors { get; }

    bool Succeeded => Errors.Count == 0;

    /// <summary>Converts JSON variables into the engine's values, by the declarations' schemas.</summary>
    object Bind(JsonObject variables);

    /// <summary>Evaluates with variables from <see cref="Bind"/>. Never throws for an evaluation error: it's in the outcome.</summary>
    Outcome Evaluate(object bound, Budget budget);

    Outcome Evaluate(JsonObject variables, Budget? budget = null) => Evaluate(Bind(variables), budget ?? Budget.None);
}

/// <summary>A compilation that failed: it has errors and can't be evaluated.</summary>
public sealed class FailedCompilation(string expression, IReadOnlyList<Diagnostic> errors) : ICompiled
{
    public string Expression => expression;

    public IReadOnlyList<Diagnostic> Errors => errors;

    public object Bind(JsonObject variables) => throw new InvalidOperationException($"'{expression}' didn't compile: {errors[0]}");

    public Outcome Evaluate(object bound, Budget budget) => throw new InvalidOperationException($"'{expression}' didn't compile: {errors[0]}");
}
