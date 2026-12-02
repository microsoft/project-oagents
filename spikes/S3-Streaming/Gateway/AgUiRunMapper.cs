using System.Text;
using System.Text.Json;
using Orleans.Durable.Journaling;
using Spikes.Streaming.Conversation;

namespace Spikes.Streaming.Gateway;

/// <summary>
/// Maps a conversation's log, read from the start, to one AG-UI 1.0 run which follows one turn.
/// </summary>
/// <remarks>
/// <para>
/// The HTTP + SSE binding has no resumption: a client whose stream broke starts a new run. So every run restates the
/// history the log held when the read began as a <c>MESSAGES_SNAPSHOT</c>. A snapshot is the complete set of the producer's
/// messages, so it replaces each message the consumer holds with the committed one and drops a partial message which a
/// broken run left behind. Messages committed later, and drafts, are new material and stream as text-message triads.
/// </para>
/// <para>
/// Closing a draft releases its items, so a reader can miss the fragments written just before the commit: the committed
/// entry carries the full text. A committed message therefore stays open until its entry arrives, which sends the missing
/// tail as the last content. An abandoned draft has no AG-UI event: its message is closed, a fresh snapshot drops it, and
/// a <c>CUSTOM</c> event says why.
/// </para>
/// </remarks>
public sealed class AgUiRunMapper(string threadId, string runId, string? turnId)
{
    public const string DraftAbandonedEvent = "io.oagents.draft.abandoned";

    private readonly List<AgUiMessage> _committed = [];
    private readonly Dictionary<string, StringBuilder> _streamed = [];
    private readonly List<string> _open = [];
    private ConversationEntry? _endedBeforeCatchUp;
    private bool _caughtUp;

    public bool Finished { get; private set; }

    public IEnumerable<AgUiEvent> Map(LogEvent<ConversationEntry> logEvent)
    {
        List<AgUiEvent> events = [];
        switch (logEvent.Kind)
        {
            case LogEventKind.Entry when logEvent.Item is { } entry:
                MapEntry(entry, events);
                break;
            case LogEventKind.CaughtUp when !_caughtUp:
                _caughtUp = true;
                events.Add(Snapshot());
                if (turnId is null)
                {
                    End(TurnStatus.Completed, "", events);
                }
                else if (_endedBeforeCatchUp is { } ended)
                {
                    End(ended.Status, ended.Text, events);
                }

                break;
            case LogEventKind.DraftItem when logEvent.Item is { } item:
                var messageId = logEvent.DraftId!.Value.ToString();
                if (!_streamed.TryGetValue(messageId, out var streamed))
                {
                    _streamed[messageId] = streamed = new();
                    _open.Add(messageId);
                    events.Add(new TextMessageStart(messageId, "assistant"));
                }

                streamed.Append(item.Text);
                events.Add(new TextMessageContent(messageId, item.Text));
                break;
            case LogEventKind.DraftCommitted when logEvent.Count == 0:
                // A draft which closed without entries leaves no message: drop what was streamed.
                var empty = logEvent.DraftId!.Value.ToString();
                if (_streamed.Remove(empty))
                {
                    Close(empty, events);
                    events.Add(Snapshot());
                }

                break;
            case LogEventKind.DraftAbandoned:
                var abandoned = logEvent.DraftId!.Value.ToString();
                if (_streamed.Remove(abandoned))
                {
                    Close(abandoned, events);
                    events.Add(Snapshot());
                    events.Add(new Custom(DraftAbandonedEvent, JsonSerializer.SerializeToElement(
                        new { messageId = abandoned, reason = logEvent.AbandonReason.ToString(), message = logEvent.Message }, AgUiJson.Options)));
                }

                break;
            case LogEventKind.Reset:
                events.AddRange(Fail("The conversation's history was replaced.", "history_reset"));
                break;
            case LogEventKind.Sealed when !Finished:
                End(TurnStatus.Completed, "", events);
                break;
        }

        return events;
    }

    /// <summary>Ends the run with <c>RUN_ERROR</c>, which also ends whatever the run left open.</summary>
    public IEnumerable<AgUiEvent> Fail(string message, string code)
    {
        Finished = true;
        _open.Clear();
        return [new RunError(message, code)];
    }

    private void MapEntry(ConversationEntry entry, List<AgUiEvent> events)
    {
        if (entry.IsMessage)
        {
            var message = new AgUiMessage(entry.Id, entry.Kind == EntryKind.User ? "user" : "assistant", entry.Text);
            var index = _committed.FindIndex(committed => committed.Id == entry.Id);
            if (index >= 0)
            {
                _committed[index] = message;
            }
            else
            {
                _committed.Add(message);
            }

            if (!_caughtUp)
            {
                return;
            }

            if (_streamed.TryGetValue(entry.Id, out var streamed))
            {
                // The consumer built the message from the fragments it received; send the tail it missed, or restate the
                // message if the committed text doesn't extend them.
                var received = streamed.ToString();
                var extends = entry.Text.StartsWith(received, StringComparison.Ordinal);
                if (extends && entry.Text.Length > received.Length && _open.Contains(entry.Id))
                {
                    events.Add(new TextMessageContent(entry.Id, entry.Text[received.Length..]));
                }

                Close(entry.Id, events);
                if (!extends)
                {
                    events.Add(Snapshot());
                }

                return;
            }

            events.Add(new TextMessageStart(message.Id, message.Role));
            if (message.Content.Length > 0)
            {
                events.Add(new TextMessageContent(message.Id, message.Content));
            }

            events.Add(new TextMessageEnd(message.Id));
            return;
        }

        if (entry.Kind == EntryKind.TurnEnded && entry.TurnId == turnId)
        {
            if (_caughtUp)
            {
                End(entry.Status, entry.Text, events);
            }
            else
            {
                _endedBeforeCatchUp = entry;
            }
        }
    }

    private void End(TurnStatus status, string reason, List<AgUiEvent> events)
    {
        // A run closes everything it opened before it finishes.
        foreach (var messageId in _open.ToList())
        {
            Close(messageId, events);
        }

        Finished = true;
        events.Add(status switch
        {
            TurnStatus.Completed => new RunFinished(threadId, runId, RunOutcome.Success),
            TurnStatus.Cancelled => new RunFinished(threadId, runId, RunOutcome.Cancelled),
            _ => new RunError(reason, "turn_failed"),
        });
    }

    private void Close(string messageId, List<AgUiEvent> events)
    {
        if (_open.Remove(messageId))
        {
            events.Add(new TextMessageEnd(messageId));
        }
    }

    private MessagesSnapshot Snapshot() => new([.. _committed]);
}
