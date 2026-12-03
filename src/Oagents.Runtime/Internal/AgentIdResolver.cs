using Orleans.Metadata;
using Orleans.Runtime;

namespace Oagents.Runtime;

/// <summary>The grain types that host agents.</summary>
internal static class AgentGrainTypes
{
    /// <summary>The prefix of code-defined agents' grain types, followed by the agent type: <c>oagents.agent.billing</c>.</summary>
    public const string CodeDefinedPrefix = "oagents.agent.";

    /// <summary>The generic grain type of declarative agents, keyed <c>{type}/{key}</c>.</summary>
    public static readonly GrainType Declarative = GrainType.Create("oagents.declarative-agent");

    public static GrainType CodeDefined(string agentType) => GrainType.Create(CodeDefinedPrefix + agentType);
}

/// <summary>Resolves code-defined agent types from the cluster's manifest, and declarative ones from the registry.</summary>
internal sealed class AgentIdResolver(IClusterManifestProvider manifests, IDeclarativeAgentTypes declarativeTypes) : IAgentIdResolver
{
    // Replaced, never changed, so the activations that share the resolver read it without locks.
    private CodeDefinedTypes? _codeDefined;

    public GrainId GetGrainId(AgentId agent)
    {
        if (agent == default)
        {
            throw new ArgumentException("The default agent id identifies no agent.", nameof(agent));
        }

        var codeDefined = CodeDefined().GrainTypes.TryGetValue(agent.Type, out var grainType);
        var declarative = declarativeTypes.Contains(agent.Type);
        return (codeDefined, declarative) switch
        {
            (true, false) => GrainId.Create(grainType, IdSpan.Create(agent.Key)),
            (false, true) => GrainId.Create(AgentGrainTypes.Declarative, IdSpan.Create(agent.ToString())),
            (true, true) => throw new InvalidOperationException(
                $"Agent type '{agent.Type}' is both code-defined and declarative: an agent type is one or the other."),
            _ => throw new ArgumentException(
                $"No agent of type '{agent.Type}' exists in the cluster: no agent class has [Agent(\"{agent.Type}\")], and no declarative agent has that type.",
                nameof(agent)),
        };
    }

    public bool TryGetAgentId(GrainId grainId, out AgentId agent)
    {
        agent = default;
        if (grainId.Type.Equals(AgentGrainTypes.Declarative))
        {
            return AgentId.TryParse(grainId.Key.ToString(), out agent);
        }

        var grainType = grainId.Type.ToString();
        if (grainType is null || !grainType.StartsWith(AgentGrainTypes.CodeDefinedPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var type = grainType[AgentGrainTypes.CodeDefinedPrefix.Length..];
        var key = grainId.Key.ToString();
        if (!AgentId.IsValidType(type) || !AgentId.IsValidKey(key))
        {
            return false;
        }

        agent = new AgentId(type, key);
        return true;
    }

    // The code-defined agent types in the cluster, by agent type, until the manifest changes, as when a silo with new agent
    // classes joins. Only types that exist are kept, so ids that callers make up can't grow it.
    private CodeDefinedTypes CodeDefined()
    {
        var manifest = manifests.Current;
        if (Volatile.Read(ref _codeDefined) is { } cached && cached.Version == manifest.Version)
        {
            return cached;
        }

        var grainTypes = new Dictionary<string, GrainType>(StringComparer.Ordinal);
        foreach (var grainType in manifest.AllGrainManifests.SelectMany(grains => grains.Grains.Keys))
        {
            var name = grainType.ToString();
            if (name is not null && name.StartsWith(AgentGrainTypes.CodeDefinedPrefix, StringComparison.Ordinal))
            {
                grainTypes.TryAdd(name[AgentGrainTypes.CodeDefinedPrefix.Length..], grainType);
            }
        }

        var snapshot = new CodeDefinedTypes(manifest.Version, grainTypes);
        Volatile.Write(ref _codeDefined, snapshot);
        return snapshot;
    }

    private sealed record CodeDefinedTypes(MajorMinorVersion Version, Dictionary<string, GrainType> GrainTypes);
}

/// <summary>No declarative agent types: what the runtime knows until a definition registry provides them.</summary>
internal sealed class NoDeclarativeAgentTypes : IDeclarativeAgentTypes
{
    public bool Contains(string agentType) => false;
}
