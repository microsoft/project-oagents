using System.Text.Json;
using System.Text.Json.Serialization;
using Orleans.Durable.Journaling;
using Spikes.Streaming.Conversation;

namespace Spikes.Streaming.Gateway;

/// <summary>
/// A log event as the native SSE endpoint sends it. The SSE event type is <see cref="Kind"/> and the SSE event ID is the
/// <see cref="ResumePosition"/> after the event, so a client resumes by sending its last event ID.
/// </summary>
public sealed record NativeEvent(string Kind, long Sequence)
{
    public long Epoch { get; init; }

    public string? DraftId { get; init; }

    public ConversationEntry? Item { get; init; }

    public int Count { get; init; }

    public string? Reason { get; init; }

    public string? Message { get; init; }

    /// <summary>When the client received the event, as a <see cref="System.Diagnostics.Stopwatch"/> timestamp. Never sent.</summary>
    [JsonIgnore]
    public long ReceivedAt { get; init; }

    public static NativeEvent From(LogEvent<ConversationEntry> logEvent) => new(KindOf(logEvent.Kind), logEvent.Sequence)
    {
        Epoch = logEvent.Epoch,
        DraftId = logEvent.DraftId?.ToString(),
        Item = logEvent.Item,
        Count = logEvent.Count,
        Reason = logEvent.Kind == LogEventKind.DraftAbandoned ? logEvent.AbandonReason.ToString() : null,
        Message = logEvent.Message,
    };

    public static string KindOf(LogEventKind kind) => kind switch
    {
        LogEventKind.Entry => "entry",
        LogEventKind.Reset => "reset",
        LogEventKind.DraftItem => "draft-item",
        LogEventKind.DraftCommitted => "draft-committed",
        LogEventKind.DraftAbandoned => "draft-abandoned",
        LogEventKind.Trimmed => "trimmed",
        LogEventKind.CaughtUp => "caught-up",
        LogEventKind.Sealed => "sealed",
        _ => kind.ToString(),
    };
}

public static class GatewayJson
{
    /// <summary>The native endpoints' JSON: web defaults, enums as names, no nulls.</summary>
    public static JsonSerializerOptions Options { get; } = Configure(new(JsonSerializerDefaults.Web));

    public static JsonSerializerOptions Configure(JsonSerializerOptions options)
    {
        options.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }
}
