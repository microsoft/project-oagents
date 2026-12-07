namespace Oagents.Runtime;

/// <summary>
/// The kinds of agents' state, as a state's schema document names them, in <see cref="Keyword"/>: so the schema compatibility
/// check tells a change of a state's kind from a change of the types it holds. Oagents.Testing compiles this file too.
/// </summary>
internal static class StateKinds
{
    /// <summary>The keyword of a state's schema document that names the state's kind, such as <c>dictionary</c>: <c>x-oagents-state</c>.</summary>
    public const string Keyword = "x-oagents-state";

    /// <summary>Gets the name of a kind of state, such as <c>dictionary</c>.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="kind"/> isn't a kind of state.</exception>
    public static string Name(StateKind kind) => kind switch
    {
        StateKind.Value => "value",
        StateKind.Dictionary => "dictionary",
        StateKind.List => "list",
        StateKind.Queue => "queue",
        StateKind.Set => "set",
        StateKind.Log => "log",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "A state is a value, a dictionary, a list, a queue, a set or a log."),
    };
}
