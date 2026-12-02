using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Spikes.Declarative.Definitions;

namespace Spikes.Declarative.Agents;

/// <summary>What a definition turns into: the instructions and the chat options, with the catalog's tools.</summary>
public sealed record AgentBlueprint(string Name, int Revision, string Instructions, ChatOptions Options)
{
    public List<ChatMessage> Messages(IEnumerable<HistoryEntry> history, string text) =>
    [
        new(ChatRole.System, Instructions),
        .. history.Select(entry => new ChatMessage(new ChatRole(entry.Role), entry.Text)),
        new(ChatRole.User, text),
    ];
}

/// <summary>
/// Builds agents from pinned definitions, once per digest on each silo: a digest names immutable content, so a built
/// agent never goes stale and needs no invalidation.
/// </summary>
public sealed class AgentFactory(RuntimeCatalog catalog)
{
    // GetOrAdd may run a factory once per racing caller; a Lazy value builds each digest once.
    private readonly ConcurrentDictionary<string, Lazy<AgentBlueprint>> _built = new(StringComparer.Ordinal);
    private int _builds;

    /// <summary>How many times this silo built an agent from a definition.</summary>
    public int Builds => Volatile.Read(ref _builds);

    public AgentBlueprint Get(PinnedDefinition pinned) => _built.GetOrAdd(pinned.Digest, _ => new(() => Build(pinned))).Value;

    private AgentBlueprint Build(PinnedDefinition pinned)
    {
        Interlocked.Increment(ref _builds);
        var resource = JsonSerializer.Deserialize(pinned.CanonicalJson, DefinitionJsonContext.Default.AgentResource)!;
        var tools = (resource.Spec.Tools ?? []).Select(tool => catalog.Tools.TryGetValue(tool.Function.Ref, out var function)
            ? (AITool)function
            : throw new InvalidOperationException($"'{pinned.Name}' revision {pinned.Revision} needs the tool '{tool.Function.Ref}', which this silo doesn't provide."));
        var options = new ChatOptions
        {
            ModelId = resource.Spec.Model?.Ref ?? RuntimeCatalog.DefaultModel,
            Temperature = (float?)resource.Spec.Model?.Options?.Temperature,
            MaxOutputTokens = resource.Spec.Model?.Options?.MaxOutputTokens,
            Tools = [.. tools],
        };
        return new(pinned.Name, pinned.Revision, resource.Spec.Instructions, options);
    }
}
