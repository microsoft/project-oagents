using System.Text.Json;
using System.Text.Json.Serialization;

namespace Spikes.Streaming.Gateway;

/// <summary>The AG-UI 1.0 events this gateway emits: the subset a streamed text reply needs.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(RunStarted), "RUN_STARTED")]
[JsonDerivedType(typeof(RunFinished), "RUN_FINISHED")]
[JsonDerivedType(typeof(RunError), "RUN_ERROR")]
[JsonDerivedType(typeof(TextMessageStart), "TEXT_MESSAGE_START")]
[JsonDerivedType(typeof(TextMessageContent), "TEXT_MESSAGE_CONTENT")]
[JsonDerivedType(typeof(TextMessageEnd), "TEXT_MESSAGE_END")]
[JsonDerivedType(typeof(MessagesSnapshot), "MESSAGES_SNAPSHOT")]
[JsonDerivedType(typeof(Custom), "CUSTOM")]
public abstract record AgUiEvent;

public sealed record RunStarted(string ThreadId, string RunId) : AgUiEvent
{
    public string ProtocolVersion { get; init; } = "1.0";
}

public sealed record RunFinished(string ThreadId, string RunId, RunOutcome? Outcome) : AgUiEvent;

public sealed record RunOutcome(string Type)
{
    public static readonly RunOutcome Success = new("success");
    public static readonly RunOutcome Cancelled = new("cancelled");
}

public sealed record RunError(string Message, string? Code) : AgUiEvent;

public sealed record TextMessageStart(string MessageId, string Role) : AgUiEvent;

public sealed record TextMessageContent(string MessageId, string Delta) : AgUiEvent;

public sealed record TextMessageEnd(string MessageId) : AgUiEvent;

public sealed record MessagesSnapshot(IReadOnlyList<AgUiMessage> Messages) : AgUiEvent;

public sealed record Custom(string Name, JsonElement Value) : AgUiEvent;

public sealed record AgUiMessage(string Id, string Role, string Content);

/// <summary>The input which opens a run. The gateway reads only what a text conversation needs.</summary>
public sealed record RunAgentInput(string ThreadId, string RunId, IReadOnlyList<InputMessage> Messages);

public sealed record InputMessage(string Id, string Role, JsonElement? Content)
{
    public string Text => Content is { ValueKind: JsonValueKind.String } text ? text.GetString()! : "";
}

public static class AgUiJson
{
    /// <summary>One protocol event per SSE <c>data</c> field, as the HTTP + SSE binding requires.</summary>
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string Serialize(AgUiEvent agUiEvent) => JsonSerializer.Serialize(agUiEvent, Options);

    public static AgUiEvent Deserialize(string json) => JsonSerializer.Deserialize<AgUiEvent>(json, Options)
        ?? throw new JsonException("An AG-UI event can't be null.");
}
