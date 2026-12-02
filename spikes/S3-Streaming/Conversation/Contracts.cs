using Orleans.Concurrency;
using Orleans.Durable.Journaling;
using Orleans.Durable.Tasks;

namespace Spikes.Streaming.Conversation;

[GenerateSerializer, Alias("oagents.spike.s3.entry-kind")]
public enum EntryKind
{
    User = 0,
    Assistant = 1,

    /// <summary>A fragment of a reply, written to a draft and never journaled.</summary>
    Delta = 2,

    /// <summary>Marks the end of a turn, with its status.</summary>
    TurnEnded = 3,
}

[GenerateSerializer, Alias("oagents.spike.s3.turn-status")]
public enum TurnStatus
{
    Completed = 0,
    Failed = 1,
    Cancelled = 2,
}

/// <summary>An entry of the conversation log, or an item of a draft.</summary>
/// <param name="Id">The message ID; for <see cref="EntryKind.TurnEnded"/>, the turn ID; empty for a delta.</param>
/// <param name="TurnId">The turn the entry belongs to: the ID of the user message which started it.</param>
/// <param name="Text">The message text, the delta's fragment, or why the turn ended.</param>
[GenerateSerializer, Immutable, Alias("oagents.spike.s3.conversation-entry.v1")]
public sealed record ConversationEntry(
    [property: Id(0)] EntryKind Kind,
    [property: Id(1)] string Id,
    [property: Id(2)] string TurnId,
    [property: Id(3)] string Text)
{
    [Id(4)]
    public TurnStatus Status { get; init; }

    public static ConversationEntry User(string id, string text) => new(EntryKind.User, id, id, text);

    public static ConversationEntry Assistant(string id, string turnId, string text) => new(EntryKind.Assistant, id, turnId, text);

    public static ConversationEntry Delta(string turnId, string text) => new(EntryKind.Delta, "", turnId, text);

    public static ConversationEntry TurnEnded(string turnId, TurnStatus status, string? reason = null) =>
        new(EntryKind.TurnEnded, turnId, turnId, reason ?? "") { Status = status };

    public bool IsMessage => Kind is EntryKind.User or EntryKind.Assistant;
}

[GenerateSerializer, Immutable, Alias("oagents.spike.s3.user-message.v1")]
public sealed record UserMessage([property: Id(0)] string Id, [property: Id(1)] string Text)
{
    /// <summary>Journal each fragment as a log entry, one write each, instead of drafting it: the alternative drafts replace.</summary>
    [Id(2)]
    public bool JournalEachFragment { get; init; }
}

/// <summary>The result a reply step records: the message which its draft committed.</summary>
[GenerateSerializer, Immutable, Alias("oagents.spike.s3.reply.v1")]
public sealed record ReplyResult([property: Id(0)] string MessageId, [property: Id(1)] long Sequence, [property: Id(2)] int Fragments);

[GenerateSerializer, Immutable, Alias("oagents.spike.s3.turn-result.v1")]
public sealed record TurnResult([property: Id(0)] TurnStatus Status, [property: Id(1)] string? MessageId, [property: Id(2)] string? Reason);

/// <summary>Whether a submitted message started a turn.</summary>
[GenerateSerializer, Immutable, Alias("oagents.spike.s3.submission.v1")]
public sealed record Submission([property: Id(0)] string TurnId, [property: Id(1)] bool Started);

/// <summary>
/// What a read of a conversation yields: an event of its log, or a keep-alive when the log has had nothing new for the read's
/// keep-alive interval, so that a reader can tell a quiet conversation from a read whose silo died.
/// </summary>
[GenerateSerializer, Immutable, Alias("oagents.spike.s3.read.v1")]
public readonly record struct ConversationRead([property: Id(0)] LogEvent<ConversationEntry>? Event)
{
    public static ConversationRead KeepAlive => default;

    public bool IsKeepAlive => Event is null;
}

/// <summary>A conversation: a log of messages, to which each turn streams its reply as a draft.</summary>
[Alias("oagents.spike.s3.conversation")]
public interface IConversationGrain : IGrainWithStringKey
{
    /// <summary>
    /// Appends a user message and starts its turn, in one journal write. A message which the conversation already holds
    /// starts nothing, so a client can resubmit it to attach to its turn.
    /// </summary>
    [Alias("submit"), AlwaysInterleave]
    Task<Submission> SubmitAsync(UserMessage message);

    /// <summary>Runs a turn: streams the model's reply into a draft, and commits it as the turn's message.</summary>
    [Alias("run-turn")]
    DurableTask<TurnResult> RunTurnAsync(UserMessage message);

    /// <summary>
    /// Reads the log from a position, with drafts, as <see cref="IDurableLog{T}.ReadAsync"/> describes; and a keep-alive
    /// whenever the log has had nothing new for <paramref name="keepAlive"/>.
    /// </summary>
    [Alias("read")]
    IAsyncEnumerable<ConversationRead> ReadAsync(
        long epoch, long fromSequence, bool includeDrafts, LogDraftId? resumeDraftId, TimeSpan keepAlive, CancellationToken cancellationToken = default);

    /// <summary>The committed messages, in order.</summary>
    [Alias("messages"), AlwaysInterleave]
    Task<ConversationEntry[]> GetMessagesAsync();

    /// <summary>The silo which hosts the activation.</summary>
    [Alias("host"), AlwaysInterleave]
    Task<string> GetHostAsync();
}
