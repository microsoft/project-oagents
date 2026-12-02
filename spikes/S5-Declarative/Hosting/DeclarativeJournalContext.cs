using System.Text.Json.Serialization;
using Spikes.Declarative.Agents;
using Spikes.Declarative.Registry;

namespace Spikes.Declarative.Hosting;

/// <summary>
/// JSON contracts of the journaled state: the JSON journal format resolves types through generated contexts. Besides the
/// grains' own types, it needs <see cref="string"/>, <see cref="uint"/> and <see cref="DateTime"/> for the state manager's
/// internal state directory and retirement tracker. Only Durable Jobs registers those, and these silos don't use Durable
/// Jobs, so without them no grain can activate (upstream issue 1).
/// </summary>
[JsonSerializable(typeof(DefinitionVersion))]
[JsonSerializable(typeof(Rollout))]
[JsonSerializable(typeof(PinnedDefinition))]
[JsonSerializable(typeof(HistoryEntry))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(uint))]
[JsonSerializable(typeof(DateTime))]
internal sealed partial class DeclarativeJournalContext : JsonSerializerContext;

/// <summary>Only the grains' own types: what an application would register, which upstream issue 1 shows isn't enough.</summary>
[JsonSerializable(typeof(DefinitionVersion))]
[JsonSerializable(typeof(Rollout))]
[JsonSerializable(typeof(PinnedDefinition))]
[JsonSerializable(typeof(HistoryEntry))]
internal sealed partial class GrainStateOnlyJsonContext : JsonSerializerContext;
