using System.Runtime.CompilerServices;
using Orleans.Durable.Journaling;
using Spikes.Streaming.Conversation;
using Spikes.Streaming.Hosting;

namespace Spikes.Streaming.Gateway;

/// <summary>
/// Reads a conversation for the gateway, from a position, and keeps reading through failures. A read ends without
/// <see cref="LogEventKind.Sealed"/> when the grain's activation stops, and fails or falls silent when its silo dies; either
/// way the reader reads again from its position, which activates the grain, and drops the draft items that the new read
/// repeats. A client therefore sees one uninterrupted stream, which reports a draft that died with its activation as abandoned.
/// </summary>
/// <remarks>
/// A call to a silo which died fails only once the cluster declares the silo dead, and only for a caller inside the cluster,
/// or once the call times out; an enumeration's long polls are invisible to its caller. The grain therefore sends a keep-alive
/// whenever its log has had nothing new for <see cref="KeepAlive"/>, and the reader takes a read which stays silent for
/// <see cref="SilenceLimit"/> for one whose silo died. It leaves such a read to finish in the background, because ending an
/// enumeration, even by cancelling it, awaits a call to its silo.
/// </remarks>
public sealed class ConversationReader(IGrainFactory grains, StreamProbe probe)
{
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(2);

    /// <summary>How long the grain waits for something new to send before it sends a keep-alive.</summary>
    public TimeSpan KeepAlive { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>How long a read may stay silent before the reader takes its silo for dead and reads again.</summary>
    public TimeSpan SilenceLimit { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>How long the reader keeps trying to read again without receiving anything before it gives up.</summary>
    public TimeSpan GiveUpAfter { get; init; } = TimeSpan.FromMinutes(2);

    public async IAsyncEnumerable<(LogEvent<ConversationEntry> Event, ResumePosition Position)> ReadAsync(
        string conversationId, ResumePosition from, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var grain = grains.GetGrain<IConversationGrain>(conversationId);
        var position = from;
        var failures = 0;
        var lastProgress = DateTime.UtcNow;
        while (true)
        {
            var read = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var enumerator = grain.ReadAsync(position.Epoch, position.Sequence, includeDrafts: true, position.DraftId, KeepAlive, read.Token)
                .GetAsyncEnumerator(read.Token);
            Task<bool>? next = null;
            try
            {
                while (true)
                {
                    next = enumerator.MoveNextAsync().AsTask();
                    if (await WhyReadAgainAsync(next, cancellationToken) is { } reason)
                    {
                        probe.Reattached($"{reason} after {(DateTime.UtcNow - lastProgress).TotalSeconds:F1} s");
                        break;
                    }

                    failures = 0;
                    lastProgress = DateTime.UtcNow;
                    if (enumerator.Current.Event is not { } logEvent || position.HasReceived(logEvent))
                    {
                        continue;
                    }

                    position = position.Advance(logEvent);
                    yield return (logEvent, position);
                    if (logEvent.Kind == LogEventKind.Sealed)
                    {
                        yield break;
                    }
                }
            }
            finally
            {
                read.Cancel();
                _ = ReleaseAsync(enumerator, next, read);
            }

            if (DateTime.UtcNow - lastProgress > GiveUpAfter)
            {
                throw new TimeoutException($"Conversation {conversationId} has not answered for {GiveUpAfter}.");
            }

            failures++;
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(MaxRetryDelay.TotalMilliseconds, 50 * Math.Pow(2, Math.Min(failures, 6)))), cancellationToken);
        }
    }

    /// <summary>Waits for the read's next item: null when it arrived, otherwise why the reader must read again.</summary>
    private async Task<string?> WhyReadAgainAsync(Task<bool> next, CancellationToken cancellationToken)
    {
        try
        {
            return await next.WaitAsync(SilenceLimit, cancellationToken) ? null : "ended";
        }
        catch (TimeoutException) when (!next.IsCompleted)
        {
            return "silent";
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            return $"{exception.GetType().Name}: {exception.Message.Split('.')[0].Trim()}";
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
