using System.Globalization;
using Orleans.Durable.Journaling;
using Spikes.Streaming.Conversation;

namespace Spikes.Streaming.Gateway;

/// <summary>
/// A reader's position in a conversation log: the history (epoch), the sequence after the last entry it received and,
/// while it views a draft, the draft and the position of the last item it received. Clients carry it as the SSE event ID
/// and send it back as <c>Last-Event-ID</c>.
/// </summary>
/// <remarks>The position tracks one draft at a time; a conversation streams one reply at a time.</remarks>
public readonly record struct ResumePosition(long Epoch, long Sequence, LogDraftId? DraftId, long DraftPosition)
{
    public static readonly ResumePosition Start = new(0, 0, null, -1);

    /// <summary>The position after <paramref name="logEvent"/>.</summary>
    public ResumePosition Advance(LogEvent<ConversationEntry> logEvent)
    {
        // Draft events carry no epoch.
        var epoch = logEvent.Epoch != 0 ? logEvent.Epoch : Epoch;
        return logEvent.Kind switch
        {
            LogEventKind.Entry => this with { Epoch = epoch, Sequence = logEvent.Sequence + 1 },
            LogEventKind.Reset => new(epoch, logEvent.Sequence, null, -1),
            LogEventKind.Trimmed or LogEventKind.CaughtUp or LogEventKind.Sealed => this with { Epoch = epoch, Sequence = Math.Max(Sequence, logEvent.Sequence) },
            LogEventKind.DraftItem => this with { DraftId = logEvent.DraftId, DraftPosition = logEvent.Sequence },
            LogEventKind.DraftCommitted or LogEventKind.DraftAbandoned when logEvent.DraftId == DraftId => this with { Epoch = epoch, DraftId = null, DraftPosition = -1 },
            _ => this with { Epoch = epoch },
        };
    }

    /// <summary>Whether a resumed read repeats a draft item which this position has already received.</summary>
    public bool HasReceived(LogEvent<ConversationEntry> logEvent) =>
        logEvent.Kind == LogEventKind.DraftItem && logEvent.DraftId == DraftId && logEvent.Sequence <= DraftPosition;

    public override string ToString() => DraftId is { } draftId
        ? string.Create(CultureInfo.InvariantCulture, $"{Epoch}:{Sequence}:{draftId}:{DraftPosition}")
        : string.Create(CultureInfo.InvariantCulture, $"{Epoch}:{Sequence}");

    public static bool TryParse(string? text, out ResumePosition position)
    {
        position = Start;
        var parts = text?.Split(':');
        if (parts is not { Length: 2 or 4 }
            || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var epoch)
            || !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var sequence))
        {
            return false;
        }

        if (parts.Length == 2)
        {
            position = new(epoch, sequence, null, -1);
            return true;
        }

        if (!LogDraftId.TryParse(parts[2], out var draftId) || !long.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var draftPosition))
        {
            return false;
        }

        position = new(epoch, sequence, draftId, draftPosition);
        return true;
    }
}
