using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.AI;
using Orleans.Concurrency;
using Orleans.Durable.Journaling;
using Orleans.Durable.Tasks;

namespace Spikes.MafParity.Agents;

[GenerateSerializer, Alias("oagents.spike.s7.entry-kind")]
public enum EntryKind
{
    User = 0,

    /// <summary>An assistant message: text, tool calls, or both.</summary>
    Assistant = 1,

    /// <summary>The result of a tool call.</summary>
    ToolResult = 2,

    /// <summary>A fragment of a reply, written to a draft and never journaled.</summary>
    Delta = 3,

    /// <summary>Marks the end of a turn, with its status.</summary>
    TurnEnded = 4,
}

[GenerateSerializer, Alias("oagents.spike.s7.turn-status")]
public enum TurnStatus
{
    Completed = 0,
    Failed = 1,
    Cancelled = 2,
    StepLimitReached = 3,
}

/// <summary>A tool call as the conversation records it: the model's call ID, the tool, and the arguments as JSON.</summary>
[GenerateSerializer, Immutable, Alias("oagents.spike.s7.tool-call.v1")]
public sealed record ToolCallRecord([property: Id(0)] string CallId, [property: Id(1)] string Name, [property: Id(2)] string ArgumentsJson);

/// <summary>An entry of a conversation log, or an item of a draft.</summary>
/// <param name="Kind">What the entry is.</param>
/// <param name="Id">The message ID; for <see cref="EntryKind.TurnEnded"/>, the turn ID; empty for a delta.</param>
/// <param name="TurnId">The turn the entry belongs to: the ID of the user message which started it.</param>
/// <param name="Text">The message text, the tool's result, the delta's fragment, or why the turn ended.</param>
[GenerateSerializer, Immutable, Alias("oagents.spike.s7.conversation-entry.v1")]
public sealed record ConversationEntry(
    [property: Id(0)] EntryKind Kind,
    [property: Id(1)] string Id,
    [property: Id(2)] string TurnId,
    [property: Id(3)] string Text)
{
    /// <summary>How the turn ended, for <see cref="EntryKind.TurnEnded"/>.</summary>
    [Id(4)]
    public TurnStatus Status { get; init; }

    /// <summary>The tool calls of an assistant message.</summary>
    [Id(5)]
    public ToolCallRecord[]? ToolCalls { get; init; }

    /// <summary>The call which a tool result answers.</summary>
    [Id(6)]
    public string? CallId { get; init; }

    /// <summary>Whether the model sees the entry as part of the conversation's history.</summary>
    public bool IsHistory => Kind is EntryKind.User or EntryKind.Assistant or EntryKind.ToolResult;

    public static ConversationEntry User(string id, string text) => new(EntryKind.User, id, id, text);

    public static ConversationEntry Assistant(string id, string turnId, ChatResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        var calls = response.Messages.SelectMany(message => message.Contents).OfType<FunctionCallContent>()
            .Select(call => new ToolCallRecord(call.CallId, call.Name, JsonSerializer.Serialize(call.Arguments, AIJsonUtilities.DefaultOptions)))
            .ToArray();
        return new(EntryKind.Assistant, id, turnId, response.Text) { ToolCalls = calls.Length > 0 ? calls : null };
    }

    public static ConversationEntry ToolResult(string turnId, string callId, string result) =>
        new(EntryKind.ToolResult, $"{turnId}/{callId}", turnId, result) { CallId = callId };

    public static ConversationEntry Delta(string turnId, string text) => new(EntryKind.Delta, "", turnId, text);

    public static ConversationEntry TurnEnded(string turnId, TurnStatus status, string? reason = null) =>
        new(EntryKind.TurnEnded, turnId, turnId, reason ?? "") { Status = status };

    /// <summary>The entry as the model sees it.</summary>
    public ChatMessage ToChatMessage() => Kind switch
    {
        EntryKind.User => new(ChatRole.User, Text),
        EntryKind.Assistant => new(ChatRole.Assistant,
        [
            .. Text.Length > 0 ? [new TextContent(Text)] : Array.Empty<AIContent>(),
            .. (ToolCalls ?? []).Select(call => (AIContent)new FunctionCallContent(
                call.CallId, call.Name, JsonSerializer.Deserialize<Dictionary<string, object?>>(call.ArgumentsJson, AIJsonUtilities.DefaultOptions))),
        ]),
        EntryKind.ToolResult => new(ChatRole.Tool, [new FunctionResultContent(CallId!, Text)]),
        _ => throw new InvalidOperationException($"A {Kind} entry is not part of the history."),
    };
}

[GenerateSerializer, Immutable, Alias("oagents.spike.s7.user-message.v1")]
public sealed record UserMessage([property: Id(0)] string Id, [property: Id(1)] string Text);

/// <summary>The outcome of a turn, journaled as the durable task's result.</summary>
[GenerateSerializer, Immutable, Alias("oagents.spike.s7.turn-result.v1")]
public sealed record TurnResult(
    [property: Id(0)] TurnStatus Status,
    [property: Id(1)] string? Answer,
    [property: Id(2)] int ModelCalls,
    [property: Id(3)] string? Reason);

/// <summary>Whether a submitted message started a turn.</summary>
[GenerateSerializer, Immutable, Alias("oagents.spike.s7.submission.v1")]
public sealed record Submission([property: Id(0)] string TurnId, [property: Id(1)] bool Started);

/// <summary>A model response as a turn journals it: the JSON of Microsoft.Extensions.AI in an Oagents-owned, versioned record.</summary>
/// <remarks>As in spike S1: journaling <see cref="ChatResponse"/> itself would write its CLR type and assembly names into the journal.</remarks>
[GenerateSerializer, Immutable, Alias("oagents.spike.s7.model-response.v1")]
public sealed record ModelResponse([property: Id(0)] string Json)
{
    private static JsonTypeInfo<ChatResponse> TypeInfo =>
        (JsonTypeInfo<ChatResponse>)AIJsonUtilities.DefaultOptions.GetTypeInfo(typeof(ChatResponse));

    public static ModelResponse From(ChatResponse response) => new(JsonSerializer.Serialize(response, TypeInfo));

    public ChatResponse ToChatResponse() => JsonSerializer.Deserialize(Json, TypeInfo)
        ?? throw new InvalidOperationException("A journaled model response is empty.");
}

/// <summary>
/// What a read of a conversation yields: an event of its log, or a keep-alive when the log has had nothing new for the read's
/// keep-alive interval, so that a reader can tell a quiet conversation from a read whose silo died (spike S3).
/// </summary>
[GenerateSerializer, Immutable, Alias("oagents.spike.s7.read.v1")]
public readonly record struct ConversationRead([property: Id(0)] LogEvent<ConversationEntry>? Event)
{
    public static ConversationRead KeepAlive => default;

    public bool IsKeepAlive => Event is null;
}

/// <summary>
/// An agent session: a conversation log whose turns are durable tasks. The grain key is <c>{agent}/{session}</c>, like the
/// <c>@agent@session</c> entity IDs of MAF's Durable Task extension.
/// </summary>
[Alias("oagents.spike.s7.agent")]
public interface IAgentGrain : IGrainWithStringKey
{
    /// <summary>
    /// Appends a user message and starts its turn, in one journal write, and returns without waiting for the turn: MAF's
    /// fire-and-forget run. A message which the conversation already holds starts nothing.
    /// </summary>
    [Alias("submit"), AlwaysInterleave]
    Task<Submission> SubmitAsync(UserMessage message);

    /// <summary>Runs one turn: model and tool calls until the model answers. Each call is a recorded step.</summary>
    [Alias("run-turn")]
    DurableTask<TurnResult> RunTurnAsync(UserMessage message);

    /// <summary>Reads the log from a position, with drafts, and a keep-alive whenever it has had nothing new for <paramref name="keepAlive"/>.</summary>
    [Alias("read")]
    IAsyncEnumerable<ConversationRead> ReadAsync(
        long epoch, long fromSequence, bool includeDrafts, LogDraftId? resumeDraftId, TimeSpan keepAlive, CancellationToken cancellationToken = default);

    /// <summary>The committed entries, in order.</summary>
    [Alias("entries"), AlwaysInterleave]
    Task<ConversationEntry[]> GetEntriesAsync();
}
