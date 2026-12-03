using System.Globalization;
using System.Runtime.CompilerServices;
using Orleans.Durable.Journaling;
using Spikes.MafParity.Agents;

namespace Spikes.MafParity.Hosting;

/// <summary>
/// A reader's position in a conversation log, spike S3's resume token: the epoch, the sequence after the last entry it
/// received and, while it views a draft, the draft and the position of the last item it received. It plays the part of the
/// Redis stream entry ID in MAF's sample 07.
/// </summary>
public readonly record struct StreamCursor(long Epoch, long Sequence, LogDraftId? DraftId, long DraftPosition)
{
    public static readonly StreamCursor Start = new(0, 0, null, -1);

    /// <summary>The position after <paramref name="logEvent"/>.</summary>
    public StreamCursor Advance(LogEvent<ConversationEntry> logEvent)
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
}

/// <summary>
/// Reads an agent's conversation from a cursor and keeps reading through failures, as spike S3's gateway does: a read which
/// fails, ends without <see cref="LogEventKind.Sealed"/>, or stays silent past <see cref="SilenceLimit"/> is read again from
/// the cursor, which reactivates the agent, and the draft items which the new read repeats are dropped.
/// </summary>
public sealed class ConversationReader(IGrainFactory grains)
{
    /// <summary>How long the grain waits for something new to send before it sends a keep-alive.</summary>
    public TimeSpan KeepAlive { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>How long a read may stay silent before the reader takes its silo for dead and reads again.</summary>
    public TimeSpan SilenceLimit { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>How long the reader keeps trying without receiving anything before it gives up.</summary>
    public TimeSpan GiveUpAfter { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>How often the reader read again.</summary>
    public int Rereads { get; private set; }

    public async IAsyncEnumerable<(LogEvent<ConversationEntry> Event, StreamCursor Cursor)> ReadAsync(
        string agentKey, StreamCursor from, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var agent = grains.GetGrain<IAgentGrain>(agentKey);
        var cursor = from;
        var lastProgress = DateTime.UtcNow;
        while (true)
        {
            var read = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var enumerator = agent.ReadAsync(cursor.Epoch, cursor.Sequence, includeDrafts: true, cursor.DraftId, KeepAlive, read.Token)
                .GetAsyncEnumerator(read.Token);
            Task<bool>? next = null;
            try
            {
                while (true)
                {
                    next = enumerator.MoveNextAsync().AsTask();
                    if (!await ArrivesAsync(next, cancellationToken))
                    {
                        break;
                    }

                    lastProgress = DateTime.UtcNow;
                    if (enumerator.Current.Event is not { } logEvent || cursor.HasReceived(logEvent))
                    {
                        continue;
                    }

                    cursor = cursor.Advance(logEvent);
                    yield return (logEvent, cursor);
                    if (logEvent.Kind == LogEventKind.Sealed)
                    {
                        yield break;
                    }
                }
            }
            finally
            {
                // Ending an enumeration awaits a call to its silo, which may be dead: finish it in the background.
                read.Cancel();
                _ = ReleaseAsync(enumerator, next, read);
            }

            if (DateTime.UtcNow - lastProgress > GiveUpAfter)
            {
                throw new TimeoutException($"Agent {agentKey} has not answered for {GiveUpAfter}.");
            }

            Rereads++;
            await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken);
        }
    }

    /// <summary>Waits for the read's next item: false when the reader must read again.</summary>
    private async Task<bool> ArrivesAsync(Task<bool> next, CancellationToken cancellationToken)
    {
        try
        {
            return await next.WaitAsync(SilenceLimit, cancellationToken);
        }
        catch (TimeoutException) when (!next.IsCompleted)
        {
            return false;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private static async Task ReleaseAsync(IAsyncEnumerator<ConversationRead> enumerator, Task<bool>? next, CancellationTokenSource read)
    {
        try
        {
            if (next is not null)
            {
                await next;
            }
        }
        catch (Exception)
        {
            // The read was cancelled, or its silo is gone.
        }

        try
        {
            await enumerator.DisposeAsync();
        }
        catch (Exception)
        {
            // The enumeration's activation may be gone with its silo.
        }

        read.Dispose();
    }
}

/// <summary>What a client makes of one turn's stream: the fragments it showed, the drafts it saw abandoned, and the turn's messages.</summary>
public sealed class TurnTranscript(string turnId)
{
    /// <summary>The draft items the client showed, in order.</summary>
    public List<(LogDraftId Draft, long Position, string Text)> Shown { get; } = [];

    /// <summary>The drafts the client saw abandoned.</summary>
    public List<LogEvent<ConversationEntry>> Abandoned { get; } = [];

    /// <summary>The turn's committed entries.</summary>
    public List<ConversationEntry> Entries { get; } = [];

    public TurnStatus? Ended { get; private set; }

    public StreamCursor Cursor { get; private set; } = StreamCursor.Start;

    /// <summary>The reply as the client shows it in the end: the committed message, which replaces its draft's fragments.</summary>
    public string? Reply => Entries.LastOrDefault(entry => entry.Kind == EntryKind.Assistant && entry.Text.Length > 0)?.Text;

    /// <summary>Applies an event read at <paramref name="cursor"/>, and returns whether the turn has ended.</summary>
    public bool Apply(LogEvent<ConversationEntry> logEvent, StreamCursor cursor)
    {
        Cursor = cursor;
        switch (logEvent.Kind)
        {
            case LogEventKind.DraftItem when logEvent.Item?.TurnId == turnId:
                Shown.Add((logEvent.DraftId!.Value, logEvent.Sequence, logEvent.Item.Text));
                break;
            case LogEventKind.DraftAbandoned:
                Abandoned.Add(logEvent);
                break;
            case LogEventKind.Entry when logEvent.Item?.TurnId == turnId:
                Entries.Add(logEvent.Item);
                if (logEvent.Item.Kind == EntryKind.TurnEnded)
                {
                    Ended = logEvent.Item.Status;
                    return true;
                }

                break;
        }

        return false;
    }
}
