using Orleans.Durable.Journaling;

namespace Oagents;

/// <summary>An agent's journaled state: named, durable collections and values.</summary>
/// <remarks>
/// <para>
/// Get each piece of state once, when the agent is constructed, such as in a field initializer: the runtime recovers state
/// from the journal when it activates the agent, so it must know every name by then. A name identifies the state in the
/// journal for as long as the agent exists, so keep it stable. Names that start with <c>orleans.</c> or <c>oagents.</c> are
/// reserved for the runtime.
/// </para>
/// <para>
/// Change state only in an event handler, after its asynchronous work: the runtime commits the change with the event's
/// delivery. Every type the state holds needs JSON metadata in the journal's format, such as from a source-generated
/// <see cref="System.Text.Json.Serialization.JsonSerializerContext"/>. The JSON journal escapes every non-ASCII character,
/// so text in other scripts takes up to three times its UTF-8 size there (spike S5); events don't, since the journal stores
/// them as bytes.
/// </para>
/// </remarks>
public sealed class AgentState
{
    private readonly IDurableStateManager _manager;

    internal AgentState(IDurableStateManager manager) => _manager = manager;

    /// <summary>Gets, or adds, a journaled value.</summary>
    /// <typeparam name="T">The value's type.</typeparam>
    /// <param name="name">The state's name in the journal.</param>
    /// <returns>The value.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or reserved.</exception>
    public IDurableValue<T> GetOrAddValue<T>(string name) => _manager.GetOrAddValue<T>(Check(name));

    /// <summary>Gets, or adds, a journaled dictionary.</summary>
    /// <typeparam name="TKey">The keys' type.</typeparam>
    /// <typeparam name="TValue">The values' type.</typeparam>
    /// <param name="name">The state's name in the journal.</param>
    /// <returns>The dictionary.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or reserved.</exception>
    public IDurableDictionary<TKey, TValue> GetOrAddDictionary<TKey, TValue>(string name)
        where TKey : notnull => _manager.GetOrAddDictionary<TKey, TValue>(Check(name));

    /// <summary>Gets, or adds, a journaled list.</summary>
    /// <typeparam name="T">The items' type.</typeparam>
    /// <param name="name">The state's name in the journal.</param>
    /// <returns>The list.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or reserved.</exception>
    public IDurableList<T> GetOrAddList<T>(string name) => _manager.GetOrAddList<T>(Check(name));

    /// <summary>Gets, or adds, a journaled queue.</summary>
    /// <typeparam name="T">The items' type.</typeparam>
    /// <param name="name">The state's name in the journal.</param>
    /// <returns>The queue.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or reserved.</exception>
    public IDurableQueue<T> GetOrAddQueue<T>(string name) => _manager.GetOrAddQueue<T>(Check(name));

    /// <summary>Gets, or adds, a journaled set.</summary>
    /// <typeparam name="T">The items' type.</typeparam>
    /// <param name="name">The state's name in the journal.</param>
    /// <returns>The set.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or reserved.</exception>
    public IDurableSet<T> GetOrAddSet<T>(string name) => _manager.GetOrAddSet<T>(Check(name));

    /// <summary>Gets, or adds, a journaled log, which only grows: an append-only history, such as a conversation.</summary>
    /// <typeparam name="T">The entries' type.</typeparam>
    /// <param name="name">The state's name in the journal.</param>
    /// <returns>The log.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or reserved.</exception>
    public IDurableLog<T> GetOrAddLog<T>(string name) => _manager.GetOrAddLog<T>(Check(name));

    private static string Check(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.StartsWith("orleans.", StringComparison.OrdinalIgnoreCase) || name.StartsWith("oagents.", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"'{name}' is reserved: state names that start with 'orleans.' or 'oagents.' belong to the runtime.", nameof(name));
        }

        return name;
    }
}
