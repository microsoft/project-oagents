using Orleans.Concurrency;
using Spikes.Declarative.Definitions;

namespace Spikes.Declarative.Registry;

/// <summary>An immutable version of a definition: its revision, the digest of its canonical JSON, and that JSON.</summary>
[GenerateSerializer, Immutable, Alias("oagents.spike.s5.definition-version.v1")]
public sealed record DefinitionVersion(
    [property: Id(0)] string Name,
    [property: Id(1)] int Revision,
    [property: Id(2)] string Digest,
    [property: Id(3)] string CanonicalJson,
    [property: Id(4)] string? VersionLabel,
    [property: Id(5)] DateTimeOffset RegisteredAt);

/// <summary>Which revision new sessions get: the stable one, or for a share of session keys a canary.</summary>
[GenerateSerializer, Immutable, Alias("oagents.spike.s5.rollout.v1")]
public sealed record Rollout(
    [property: Id(0)] int? Stable,
    [property: Id(1)] int? Canary,
    [property: Id(2)] int CanaryPercent)
{
    public static Rollout None { get; } = new(null, null, 0);
}

[GenerateSerializer, Immutable, Alias("oagents.spike.s5.registration.v1")]
public sealed record Registration(
    [property: Id(0)] bool Accepted,
    [property: Id(1)] int Revision,
    [property: Id(2)] string? Digest,
    [property: Id(3)] bool Created,
    [property: Id(4)] Rollout Rollout,
    [property: Id(5)] IReadOnlyList<DefinitionError> Errors)
{
    public static Registration Rejected(IReadOnlyList<DefinitionError> errors) => new(false, 0, null, false, Rollout.None, errors);
}

[GenerateSerializer, Immutable, Alias("oagents.spike.s5.version-summary.v1")]
public sealed record VersionSummary(
    [property: Id(0)] int Revision,
    [property: Id(1)] string Digest,
    [property: Id(2)] string? VersionLabel,
    [property: Id(3)] DateTimeOffset RegisteredAt);

[GenerateSerializer, Immutable, Alias("oagents.spike.s5.registry-view.v1")]
public sealed record RegistryView(
    [property: Id(0)] string Name,
    [property: Id(1)] IReadOnlyList<VersionSummary> Versions,
    [property: Id(2)] Rollout Rollout);

/// <summary>
/// The registry of one definition, keyed <c>{kind}/{name}</c>: its immutable versions and its rollout. Lookups are
/// <see cref="ReadOnlyAttribute">read-only</see>, so they interleave with each other; registrations and rollout changes
/// wait for the lookups in progress and run alone.
/// </summary>
[Alias("oagents.spike.s5.definition-registry")]
public interface IDefinitionRegistryGrain : IGrainWithStringKey
{
    /// <summary>Validates and stores a definition. Content already stored keeps its revision, and is activated again if asked.</summary>
    Task<Registration> RegisterAsync(string text, string sourceName, bool activate);

    /// <summary>Points new sessions at a revision and ends any canary: a rollout, or a rollback to an earlier revision.</summary>
    Task<Rollout> ActivateAsync(int revision);

    /// <summary>Gives a revision to <paramref name="percent"/> % of new sessions, chosen by a hash of their key.</summary>
    Task<Rollout> StartCanaryAsync(int revision, int percent);

    Task<Rollout> PromoteCanaryAsync();

    Task<Rollout> AbortCanaryAsync();

    /// <summary>The version a new session with this key gets, or null if no revision is active.</summary>
    [ReadOnly]
    Task<DefinitionVersion?> ResolveAsync(string sessionKey);

    /// <summary>The same lookup without <see cref="ReadOnlyAttribute"/>, so that lookups run one at a time: a baseline for the benchmark.</summary>
    Task<DefinitionVersion?> ResolveExclusiveAsync(string sessionKey);

    [ReadOnly]
    Task<DefinitionVersion?> GetAsync(int revision);

    [ReadOnly]
    Task<RegistryView> DescribeAsync();
}

/// <summary>Where definitions are registered from: the API that a gateway, a CLI, an MCP server or the operator calls.</summary>
[Alias("oagents.spike.s5.definitions")]
public interface IDefinitionsGrain : IGrainWithIntegerKey
{
    /// <summary>Validates a definition, then registers it with its definition's registry.</summary>
    Task<Registration> RegisterAsync(string text, string sourceName, bool activate);
}

public static class DefinitionRegistry
{
    public const string AgentKind = "agent";

    public static string KeyOf(string kind, string name) => $"{kind}/{name}";

    public static IDefinitionRegistryGrain Agent(this IGrainFactory grains, string name) =>
        grains.GetGrain<IDefinitionRegistryGrain>(KeyOf(AgentKind, name));

    public static IDefinitionsGrain Definitions(this IGrainFactory grains) => grains.GetGrain<IDefinitionsGrain>(0);
}
