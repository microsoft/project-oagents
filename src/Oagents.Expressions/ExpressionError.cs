namespace Oagents.Expressions;

/// <summary>An error found as an expression compiled: in its syntax, a name or a type.</summary>
/// <param name="Message">What's wrong, in the engine's words.</param>
/// <param name="Line">The line it's on, from 1; null when the engine doesn't say.</param>
/// <param name="Column">The column it's at, from 1; null when the engine doesn't say.</param>
public sealed record ExpressionError(string Message, int? Line, int? Column)
{
    /// <summary>Gets the error with its position before it, as <c>1:6: undefined field 'amout'</c>.</summary>
    /// <returns>The error.</returns>
    public override string ToString() => Line is { } line ? $"{line}:{Column}: {Message}" : Message;
}
