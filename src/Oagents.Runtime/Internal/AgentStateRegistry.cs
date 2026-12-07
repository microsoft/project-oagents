using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Oagents.Hosting;

namespace Oagents.Runtime;

/// <summary>A piece of an agent type's state, as an agent class declares it with <see cref="AgentState"/>, or code registers it.</summary>
internal sealed record StateDeclaration(string AgentType, string Name, StateKind Kind, Type? KeyType, Type ValueType)
{
    /// <summary>Describes the state's kind and types, for messages: such as <c>a dictionary of System.String to Contoso.Order</c>.</summary>
    public string Describe() => Kind switch
    {
        StateKind.Dictionary => $"a dictionary of {KeyType} to {ValueType}",
        _ => $"a {StateKinds.Name(Kind)} of {ValueType}",
    };
}

/// <summary>
/// The registered pieces of agent types' state, checked as the runtime starts, with the configuration's other checks: a name
/// of an agent type's has one kind of state, with one type, which its journal holds.
/// </summary>
internal sealed class StateDeclarationMap
{
    /// <summary>
    /// The most names of an agent type's state that a process reports unregistered: names that aren't constants can differ
    /// from one agent to the next, which would otherwise grow the reports, and the names kept to report each once, without end.
    /// </summary>
    public const int ReportedNames = 10;

    private readonly Dictionary<(string AgentType, string Name), StateDeclaration> _declarations = [];
    private readonly HashSet<(string AgentType, string Name)> _reported = [];
    private readonly Dictionary<string, int> _reportedOf = new(StringComparer.Ordinal);
    private readonly Lock _reporting = new();

    /// <exception cref="InvalidOperationException">A name of an agent type's is registered with two kinds or types.</exception>
    public StateDeclarationMap(IEnumerable<StateDeclaration> declarations)
    {
        foreach (var declaration in declarations)
        {
            var key = (declaration.AgentType, declaration.Name);
            if (!_declarations.TryGetValue(key, out var registered))
            {
                _declarations.Add(key, declaration);
            }
            else if (registered != declaration)
            {
                throw new InvalidOperationException(
                    $"Agent type '{declaration.AgentType}' has state '{declaration.Name}' registered as {registered.Describe()}, and as {declaration.Describe()}: a piece of state has one kind and one type, which its journal holds. A piece of state whose type changes takes a new name, to which the next state version migrates it.");
            }
        }

        All = [.. _declarations.Values.OrderBy(declaration => declaration.AgentType, StringComparer.Ordinal).ThenBy(declaration => declaration.Name, StringComparer.Ordinal)];
    }

    /// <summary>The registered pieces of state, by agent type and name.</summary>
    public IReadOnlyList<StateDeclaration> All { get; }

    /// <summary>
    /// Whether to report an agent's declaration of a piece of state that the registrations don't have, as it declares it: the
    /// first of each name of an agent type's since the process started, up to <see cref="ReportedNames"/> names; then, once,
    /// that there are more; and nothing after that, nor for a declaration that's registered as it's declared.
    /// </summary>
    /// <param name="declared">The piece of state that an agent declared.</param>
    /// <param name="registered">The registration of its agent type's and name's, if there is one.</param>
    public UnregisteredState Report(StateDeclaration declared, out StateDeclaration? registered)
    {
        if (_declarations.TryGetValue((declared.AgentType, declared.Name), out registered) && registered == declared)
        {
            return UnregisteredState.Registered;
        }

        lock (_reporting)
        {
            if (_reported.Contains((declared.AgentType, declared.Name)))
            {
                return UnregisteredState.Reported;
            }

            var reported = _reportedOf.GetValueOrDefault(declared.AgentType);
            if (reported > ReportedNames)
            {
                return UnregisteredState.Reported;
            }

            _reportedOf[declared.AgentType] = reported + 1;
            if (reported == ReportedNames)
            {
                return UnregisteredState.More;
            }

            _reported.Add((declared.AgentType, declared.Name));
            return UnregisteredState.New;
        }
    }
}

/// <summary>What the runtime reports of a piece of state that an agent declares.</summary>
internal enum UnregisteredState
{
    /// <summary>Nothing: it's registered as the agent declares it.</summary>
    Registered,

    /// <summary>That it isn't registered, as the agent declares it: the first time for its name.</summary>
    New,

    /// <summary>That the agent type has more state that isn't registered, which the process doesn't report.</summary>
    More,

    /// <summary>Nothing more: it's been reported, or so many of its agent type's have that the process reports no more.</summary>
    Reported,
}

/// <summary>
/// The registered pieces of agent types' state, with their JSON Schemas, which it generates from the given contracts when
/// they're first read.
/// </summary>
internal sealed class AgentStateRegistry : IAgentStates
{
    private readonly AgentStateInfo[] _all;
    private readonly Dictionary<(string AgentType, string Name), AgentStateInfo> _byName = [];

    /// <param name="declarations">The pieces of state, each name of an agent type's once.</param>
    /// <param name="contracts">The JSON contracts that the journal writes each type with.</param>
    public AgentStateRegistry(IEnumerable<StateDeclaration> declarations, Func<Type, JsonTypeInfo> contracts)
    {
        foreach (var declaration in declarations)
        {
            _byName.Add(
                (declaration.AgentType, declaration.Name),
                new AgentStateInfo(declaration.AgentType, declaration.Name, declaration.Kind, declaration.KeyType, declaration.ValueType, contracts));
        }

        _all = [.. _byName.Values.OrderBy(info => info.AgentType, StringComparer.Ordinal).ThenBy(info => info.Name, StringComparer.Ordinal)];
    }

    public int Count => _all.Length;

    /// <summary>
    /// Gets the JSON contracts of a serializer's options, as the schema generator takes them: from a read-only copy of the
    /// options, whose lookups give the contracts that it caches. Until options are read-only, each lookup gives a new
    /// contract, and the exporter, which tells a type that holds itself by its contract, writes such a type's schema once more
    /// before it refers to it: so a schema would depend on the lookups made before it.
    /// </summary>
    public static Func<Type, JsonTypeInfo> ContractsOf(JsonSerializerOptions options)
    {
        var copy = new JsonSerializerOptions(options);
        copy.MakeReadOnly();
        return copy.GetTypeInfo;
    }

    public bool TryGet(string agentType, string name, [NotNullWhen(true)] out AgentStateInfo? info) => _byName.TryGetValue((agentType, name), out info);

    public IEnumerator<AgentStateInfo> GetEnumerator() => ((IEnumerable<AgentStateInfo>)_all).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>
/// The state that Oagents journals for itself: every agent's, under the grain type <c>oagents.agent</c>, and the subscription
/// registry's. Its schemas, by Oagents' own JSON contracts, are recorded in Oagents' source tree, which checks them as an
/// application checks its agents' (<c>tests/Oagents.Runtime.Tests/Journals/Schemas/Oagents</c>).
/// </summary>
/// <remarks>
/// An agent's ephemeral outbox, which an ephemeral transport adds, journals nothing, and what Orleans journals for itself, such
/// as its inboxes and outboxes, evolves with Orleans.
/// </remarks>
internal static class OagentsStates
{
    /// <summary>The grain type that every agent's own state is recorded under: <c>oagents.agent</c>.</summary>
    public const string Agent = "oagents.agent";

    /// <summary>The subscription registry's grain type: <c>oagents.subscription-registry</c>.</summary>
    public const string SubscriptionRegistry = "oagents.subscription-registry";

    /// <summary>The pieces of state that Oagents journals for itself.</summary>
    public static IReadOnlyList<StateDeclaration> Declarations { get; } =
    [
        new(Agent, SentEvents.EventsName, StateKind.Dictionary, typeof(string), typeof(SentEvent)),
        new(Agent, SentEvents.DeliveriesName, StateKind.Dictionary, typeof(string), typeof(SentDelivery)),
        new(Agent, SentEvents.SequencesName, StateKind.Dictionary, typeof(string), typeof(long)),
        new(Agent, OrderedStreams.StreamsName, StateKind.Dictionary, typeof(string), typeof(OrderedStream)),
        new(Agent, OrderedStreams.HeldName, StateKind.Dictionary, typeof(string), typeof(HeldEvent)),
        new(Agent, OrderedStreams.MissedName, StateKind.Dictionary, typeof(string), typeof(MissedEvents)),
        new(Agent, AgentContext.StateVersionName, StateKind.Value, null, typeof(int)),
        new(Agent, ScheduleTable.SchedulesName, StateKind.Dictionary, typeof(string), typeof(ScheduleEntry)),
        new(Agent, ScheduleTable.WakeUpsName, StateKind.Dictionary, typeof(string), typeof(DateTimeOffset)),
        new(SubscriptionRegistry, SubscriptionRegistryGrain.EpochName, StateKind.Value, null, typeof(Guid)),
        new(SubscriptionRegistry, SubscriptionRegistryGrain.VersionName, StateKind.Value, null, typeof(long)),
        new(SubscriptionRegistry, SubscriptionRegistryGrain.SubscriptionsName, StateKind.Set, null, typeof(Subscription)),
    ];

    /// <summary>Gets the state that Oagents journals for itself, with its schemas, by Oagents' own JSON contracts.</summary>
    public static IAgentStates Registry() =>
        new AgentStateRegistry(Declarations, AgentStateRegistry.ContractsOf(new JsonSerializerOptions { TypeInfoResolver = OagentsJournalJsonContext.Default }));
}
