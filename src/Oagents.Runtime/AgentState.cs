using Oagents.Runtime;
using Orleans.Durable.Journaling;

namespace Oagents;

/// <summary>An agent's journaled state: named, durable collections and values.</summary>
/// <remarks>
/// <para>
/// Get each piece of state once, when the agent is constructed, such as in a field initializer: the runtime recovers state
/// from the journal when it activates the agent, so it must know every name by then. A name identifies the state in the
/// journal for as long as the agent exists, so keep it stable: a piece of state whose type changes incompatibly takes a new
/// name, to which the agent class migrates the old one's state, with the next <see cref="Agent.StateVersion"/>. Names that
/// start with <c>orleans.</c> or <c>oagents.</c> are reserved for the runtime.
/// </para>
/// <para>
/// The Oagents source generator records the state that an agent class declares here, in its own members or its base
/// classes' in its assembly, by constant names, so that a test can check each piece's JSON Schema against the revisions that
/// the source tree records (<see cref="IAgentStates"/>): name each piece with a constant. The runtime warns, once, of a piece
/// of state that an agent declares and the registrations don't have, such as one that a helper declares for it, which
/// <c>OagentsOptions.AddState</c> registers.
/// </para>
/// <para>
/// Change state only in an event handler, after its asynchronous work and anything else that can throw: the runtime commits
/// the change with the event's delivery. A handler that throws before it changes state is retried in place, while the agent
/// goes on with its other events; one that throws after it is rolled back by restarting the agent, which costs a recovery
/// from the journal and fails the calls that reach the agent meanwhile. A change made before an await can be committed
/// meanwhile, by the journal write of a delivery that arrives while the handler waits. The runtime sees changes only to the
/// state this class gives: keep an agent's state here, since a change to durable state that an agent takes from its
/// services, such as a keyed <see cref="IDurableDictionary{TKey, TValue}"/>, commits even if the handler then throws. Nor
/// does it see a change made in place, to an object that a value or collection holds, which the journal's next snapshot
/// writes: set or replace what the state holds to change it.
/// </para>
/// <para>
/// Every type the state holds needs JSON metadata in the journal's format, such as from a source-generated
/// <see cref="System.Text.Json.Serialization.JsonSerializerContext"/>. The JSON journal escapes every non-ASCII character,
/// so text in other scripts takes up to three times its UTF-8 size there (spike S5); events don't, since the journal stores
/// them as bytes. Setting a value writes it as the journal will, so that a value the journal can't write, such as a NaN
/// that JSON can't represent, throws where it's set, rather than failing the journal's write and with it every event in its
/// batch: the extra write costs as much as the journal's own, once for each set.
/// </para>
/// </remarks>
public sealed class AgentState
{
    private readonly IDurableStateManager _manager;
    private readonly JournalValues? _values;
    private readonly Action<StateKind, string, Type?, Type>? _declared;

    /// <param name="manager">The agent's state manager.</param>
    /// <param name="values">Checks values as the journal writes them, as they're set.</param>
    /// <param name="declared">Told of each piece of state that the agent declares: its kind, name, key type and value type.</param>
    internal AgentState(IDurableStateManager manager, JournalValues? values = null, Action<StateKind, string, Type?, Type>? declared = null)
    {
        _manager = manager;
        _values = values;
        _declared = declared;
    }

    /// <summary>Gets the changes made to the agent's state, which tell whether a handler that failed changed any.</summary>
    internal StateChanges Changes { get; } = new();

    /// <summary>Gets, or adds, a journaled value.</summary>
    /// <typeparam name="T">The value's type.</typeparam>
    /// <param name="name">The state's name in the journal.</param>
    /// <returns>The value.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or reserved.</exception>
    /// <remarks>Watch the value through <see cref="WatchAsync{T}(IDurableValue{T}, CancellationToken)"/>: Orleans' own <c>WatchAsync</c> throws <see cref="NotSupportedException"/> for it.</remarks>
    public IDurableValue<T> GetOrAddValue<T>(string name) =>
        new TrackedValue<T>(_manager.GetOrAddValue<T>(Declare(StateKind.Value, name, null, typeof(T))), Changes, _values?.CheckOf<T>());

    /// <summary>Watches a value's committed changes.</summary>
    /// <typeparam name="T">The value's type.</typeparam>
    /// <param name="value">A value from <see cref="GetOrAddValue{T}(string)"/>.</param>
    /// <param name="cancellationToken">Ends the watch.</param>
    /// <returns>The value as it's committed now, and then after each committed change.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is null.</exception>
    /// <exception cref="NotSupportedException"><paramref name="value"/> is neither from this class nor Orleans' own.</exception>
    /// <remarks>
    /// The values that <see cref="GetOrAddValue{T}(string)"/> gives count their changes, so that the runtime can contain a
    /// handler's failure, and Orleans' own <c>WatchAsync</c> watches only the values that Orleans makes.
    /// </remarks>
    public IAsyncEnumerable<ValueChange<T>> WatchAsync<T>(IDurableValue<T> value, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(value);
        return (value is TrackedValue<T> tracked ? tracked.Inner : value).WatchAsync(cancellationToken);
    }

    /// <summary>Gets, or adds, a journaled dictionary.</summary>
    /// <typeparam name="TKey">The keys' type.</typeparam>
    /// <typeparam name="TValue">The values' type.</typeparam>
    /// <param name="name">The state's name in the journal.</param>
    /// <returns>The dictionary.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or reserved.</exception>
    public IDurableDictionary<TKey, TValue> GetOrAddDictionary<TKey, TValue>(string name)
        where TKey : notnull => new TrackedDictionary<TKey, TValue>(_manager.GetOrAddDictionary<TKey, TValue>(Declare(StateKind.Dictionary, name, typeof(TKey), typeof(TValue))), Changes);

    /// <summary>Gets, or adds, a journaled list.</summary>
    /// <typeparam name="T">The items' type.</typeparam>
    /// <param name="name">The state's name in the journal.</param>
    /// <returns>The list.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or reserved.</exception>
    public IDurableList<T> GetOrAddList<T>(string name) => new TrackedList<T>(_manager.GetOrAddList<T>(Declare(StateKind.List, name, null, typeof(T))), Changes);

    /// <summary>Gets, or adds, a journaled queue.</summary>
    /// <typeparam name="T">The items' type.</typeparam>
    /// <param name="name">The state's name in the journal.</param>
    /// <returns>The queue.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or reserved.</exception>
    public IDurableQueue<T> GetOrAddQueue<T>(string name) => new TrackedQueue<T>(_manager.GetOrAddQueue<T>(Declare(StateKind.Queue, name, null, typeof(T))), Changes);

    /// <summary>Gets, or adds, a journaled set.</summary>
    /// <typeparam name="T">The items' type.</typeparam>
    /// <param name="name">The state's name in the journal.</param>
    /// <returns>The set.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or reserved.</exception>
    public IDurableSet<T> GetOrAddSet<T>(string name) => new TrackedSet<T>(_manager.GetOrAddSet<T>(Declare(StateKind.Set, name, null, typeof(T))), Changes);

    /// <summary>Gets, or adds, a journaled log, which only grows: an append-only history, such as a conversation.</summary>
    /// <typeparam name="T">The entries' type.</typeparam>
    /// <param name="name">The state's name in the journal.</param>
    /// <returns>The log.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or reserved.</exception>
    public IDurableLog<T> GetOrAddLog<T>(string name) => new TrackedLog<T>(_manager.GetOrAddLog<T>(Declare(StateKind.Log, name, null, typeof(T))), Changes);

    /// <summary>Checks a state's name: not empty, and not reserved for the runtime.</summary>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or reserved.</exception>
    internal static string CheckName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.StartsWith("orleans.", StringComparison.OrdinalIgnoreCase) || name.StartsWith("oagents.", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"'{name}' is reserved: state names that start with 'orleans.' or 'oagents.' belong to the runtime.", nameof(name));
        }

        return name;
    }

    // Checks the name, and tells of the declaration: before the manager declares the state, whose refusal fails the agent's
    // construction anyway.
    private string Declare(StateKind kind, string name, Type? keyType, Type valueType)
    {
        CheckName(name);
        _declared?.Invoke(kind, name, keyType, valueType);
        return name;
    }
}
