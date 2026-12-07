using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Oagents.Runtime;

namespace Oagents;

/// <summary>The kind of a piece of an agent's state: the durable collection or value that <see cref="AgentState"/> gives.</summary>
public enum StateKind
{
    /// <summary>A value, from <see cref="AgentState.GetOrAddValue{T}(string)"/>.</summary>
    Value,

    /// <summary>A dictionary, from <see cref="AgentState.GetOrAddDictionary{TKey, TValue}(string)"/>.</summary>
    Dictionary,

    /// <summary>A list, from <see cref="AgentState.GetOrAddList{T}(string)"/>.</summary>
    List,

    /// <summary>A queue, from <see cref="AgentState.GetOrAddQueue{T}(string)"/>.</summary>
    Queue,

    /// <summary>A set, from <see cref="AgentState.GetOrAddSet{T}(string)"/>.</summary>
    Set,

    /// <summary>A log, from <see cref="AgentState.GetOrAddLog{T}(string)"/>.</summary>
    Log,
}

/// <summary>
/// The pieces of state that agent types journal, with their JSON Schemas: what the Oagents source generator records from
/// agent classes, and what <c>OagentsOptions.AddState</c> adds.
/// </summary>
/// <remarks>
/// <para>
/// A silo's services have the states of the agent types that its configuration and its agents' assemblies register. Each
/// schema comes from the JSON contracts that the silo's JSON journal writes the state with, so it describes what the journal
/// holds, as an event type's schema describes its events: a test checks it against the revisions that the source tree
/// records, and a change that isn't compatible with them needs a migration, to a new name, with the next
/// <see cref="Agent.StateVersion"/> (<c>Oagents.Testing</c>'s <c>AgentStateSchemas</c>).
/// </para>
/// <para>
/// The schemas are generated when they're first read, so a silo that journals in another format, without JSON contracts for
/// its agents' state, starts all the same: reading the schema of a piece of state whose types have no contract throws.
/// </para>
/// </remarks>
public interface IAgentStates : IReadOnlyCollection<AgentStateInfo>
{
    /// <summary>Gets a piece of an agent type's state by its name.</summary>
    /// <param name="agentType">The agent type.</param>
    /// <param name="name">The state's name in the journal.</param>
    /// <param name="info">The piece of state, if it's registered.</param>
    /// <returns>Whether the piece of state is registered.</returns>
    bool TryGet(string agentType, string name, [NotNullWhen(true)] out AgentStateInfo? info);
}

/// <summary>
/// A registered piece of an agent type's state: its name, its kind, the types it holds, and its JSON Schema.
/// </summary>
public sealed class AgentStateInfo
{
    private readonly Lazy<SchemaDocument> _schema;

    internal AgentStateInfo(string agentType, string name, StateKind kind, Type? keyType, Type valueType, Func<Type, JsonTypeInfo> contracts)
    {
        AgentType = agentType;
        Name = name;
        Kind = kind;
        KeyType = keyType;
        ValueType = valueType;
        _schema = new(() => SchemaDocuments.CreateState(agentType, name, kind, Contract(valueType), keyType is null ? null : Contract(keyType)));

        JsonTypeInfo Contract(Type type)
        {
            try
            {
                return contracts(type);
            }
            catch (NotSupportedException exception)
            {
                throw new InvalidOperationException(
                    $"Agent type '{agentType}' has state '{name}' of {type}, which the JSON journal has no contract for: add {type} to the JSON context that the silo registers with UseJsonJournalFormat, as the JSON journal needs, and the state's schema comes from it.",
                    exception);
            }
        }
    }

    /// <summary>
    /// Gets the agent type: a DNS subdomain, such as <c>billing</c>; or, for the state that Oagents journals for itself, the
    /// grain type that journals it, such as <c>oagents.agent</c> for every agent's.
    /// </summary>
    public string AgentType { get; }

    /// <summary>Gets the state's name in the journal.</summary>
    public string Name { get; }

    /// <summary>Gets the kind of state: a value, or a durable collection.</summary>
    public StateKind Kind { get; }

    /// <summary>Gets a dictionary's keys' type; or <see langword="null"/> for any other kind of state.</summary>
    public Type? KeyType { get; }

    /// <summary>Gets the type that the state holds: a value's, a collection's items', or a dictionary's values'.</summary>
    public Type ValueType { get; }

    /// <summary>
    /// Gets the state's JSON Schema (2020-12), generated from the JSON contracts that the journal writes it with: a document
    /// whose <c>$id</c> is <see cref="SchemaId"/>, whose <c>title</c> is the agent type and the state's name, and whose
    /// <c>x-oagents-state</c> is the state's kind.
    /// </summary>
    /// <remarks>
    /// It describes the state as a JSON document holds it: a value as its contract writes it, and null too for a reference
    /// type, which the value is until it's set; a list, a queue or a log as an array of its items, in order, and a set as one
    /// of unique items; and a dictionary as an array of its entries, each an object with its <c>key</c> and its <c>value</c>.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// The JSON journal has no contract for a type that the state holds, or a JSON Schema can't describe its contract.
    /// </exception>
    public JsonElement Schema => _schema.Value.Document;

    /// <summary>Gets the schema's id: <c>urn:oagents:schema:</c> and the digest of its content, as an event type's schema's is.</summary>
    /// <exception cref="InvalidOperationException">The schema can't be generated (see <see cref="Schema"/>).</exception>
    public string SchemaId => _schema.Value.Id;

    /// <inheritdoc/>
    public override string ToString() => SchemaDocuments.StateTitle(AgentType, Name);
}
