using System.Text.Json.Serialization;

namespace Spikes.Streaming.Conversation;

/// <summary>JSON contracts of the journaled conversation: the JSON journal format resolves types through generated contexts.</summary>
[JsonSerializable(typeof(ConversationEntry))]
internal sealed partial class ConversationJsonContext : JsonSerializerContext;
