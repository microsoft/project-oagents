using System.Text.RegularExpressions;
using Orleans.Concurrency;
using Spikes.Declarative.Definitions;

namespace Spikes.Declarative.Agents;

/// <summary>
/// A declarative agent's identity, encoded as one grain key <c>{type}/{key}</c>: Orleans grain types are fixed when silos
/// start, so every declarative agent type shares one grain type. A type has no '/', so the first '/' ends it and the key
/// may be hierarchical.
/// </summary>
public readonly partial record struct AgentKey(string Type, string Key)
{
    public static AgentKey Create(string type, string key)
    {
        if (type.Length > AgentTypeName.MaxLength || !TypeName().IsMatch(type))
        {
            throw new ArgumentException($"'{type}' isn't an agent type: use a DNS subdomain of at most {AgentTypeName.MaxLength} characters, such as 'translator'.", nameof(type));
        }

        ArgumentException.ThrowIfNullOrEmpty(key);
        return new(type, key);
    }

    public static AgentKey Parse(string grainKey)
    {
        var slash = grainKey.IndexOf('/', StringComparison.Ordinal);
        if (slash <= 0)
        {
            throw new ArgumentException($"'{grainKey}' isn't a declarative agent's key: expected '{{type}}/{{key}}'.", nameof(grainKey));
        }

        return Create(grainKey[..slash], grainKey[(slash + 1)..]);
    }

    public override string ToString() => $"{Type}/{Key}";

    [GeneratedRegex(AgentTypeName.Pattern)]
    private static partial Regex TypeName();
}

/// <summary>A declarative agent: any agent type the registry knows, run by one generic grain.</summary>
[Alias("oagents.spike.s5.declarative-agent")]
public interface IDeclarativeAgentGrain : IGrainWithStringKey
{
    /// <summary>Runs a turn. The session's first turn pins the version that the registry gives its key.</summary>
    Task<AgentReply> SendAsync(string text);

    /// <summary>Moves the session to the version that the registry gives its key now, keeping its history.</summary>
    Task<PinView> MigrateAsync();

    [ReadOnly]
    Task<PinView?> GetPinAsync();

    Task DeactivateAsync();
}

/// <summary>The definition a session runs: a copy of the version it started on, kept in the session's own journal.</summary>
[GenerateSerializer, Immutable, Alias("oagents.spike.s5.pinned-definition.v1")]
public sealed record PinnedDefinition(
    [property: Id(0)] string Name,
    [property: Id(1)] int Revision,
    [property: Id(2)] string Digest,
    [property: Id(3)] string CanonicalJson,
    [property: Id(4)] DateTimeOffset PinnedAt);

[GenerateSerializer, Immutable, Alias("oagents.spike.s5.history-entry.v1")]
public sealed record HistoryEntry([property: Id(0)] string Role, [property: Id(1)] string Text);

[GenerateSerializer, Immutable, Alias("oagents.spike.s5.agent-reply.v1")]
public sealed record AgentReply(
    [property: Id(0)] int Revision,
    [property: Id(1)] string Digest,
    [property: Id(2)] string Text,
    [property: Id(3)] string Silo);

[GenerateSerializer, Immutable, Alias("oagents.spike.s5.pin-view.v1")]
public sealed record PinView(
    [property: Id(0)] int Revision,
    [property: Id(1)] string Digest,
    [property: Id(2)] DateTimeOffset PinnedAt,
    [property: Id(3)] int HistoryCount);
