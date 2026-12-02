using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Durable.Journaling;
using Orleans.Durable.Tasks;
using Spikes.Streaming.Hosting;

namespace Spikes.Streaming.Conversation;

/// <summary>
/// A conversation whose turns stream their replies through drafts of its durable log. A draft's fragments reach readers
/// which include drafts as they are written and are never journaled; the reply commits as one entry, with the turn's end,
/// in the same journal write as the reply step's recorded result.
/// </summary>
public sealed class ConversationGrain(
    IChatClient chatClient,
    [FromKeyedServices("conversation")] IDurableLog<ConversationEntry> log,
    StreamProbe probe) : DurableGrain, IConversationGrain
{
    public async Task<Submission> SubmitAsync(UserMessage message)
    {
        // Checking and appending have no await between them, so concurrent submissions of one message start one turn.
        if (log.Any(entry => entry.Kind == EntryKind.User && entry.Id == message.Id))
        {
            return new(message.Id, Started: false);
        }

        log.Append(ConversationEntry.User(message.Id, message.Text));

        // The turn's invocation commits with the message, and the turn starts once that write is durable.
        _ = this.AsReference<IConversationGrain>().RunTurnAsync(message).WithId(message.Id).Post();
        await WriteStateAsync();
        return new(message.Id, Started: true);
    }

    public async DurableTask<TurnResult> RunTurnAsync(UserMessage message)
    {
        try
        {
            var reply = await DurableTask.Run<ReplyResult>(StreamReplyAsync).WithId("reply");
            return new(TurnStatus.Completed, reply.MessageId, null);
        }
        catch (OperationCanceledException) when (DurableTask.Current.IsTaskCancellationRequested)
        {
            // A cancelled body reaches no further durable operation unless it is shielded.
            var reason = DurableTask.Current.TaskCancellationReason;
            await DurableTask.Run(EndCancelled).WithId("turn-ended").Shielded();
            return new(TurnStatus.Cancelled, null, reason);

            void EndCancelled(CancellationToken cancellationToken) => log.Append(ConversationEntry.TurnEnded(message.Id, TurnStatus.Cancelled, reason));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await DurableTask.Run(EndFailed).WithId("turn-ended");
            return new(TurnStatus.Failed, null, exception.Message);

            void EndFailed(CancellationToken cancellationToken) => log.Append(ConversationEntry.TurnEnded(message.Id, TurnStatus.Failed, exception.Message));
        }

        // A step which a crash interrupts runs again in the next activation, with a new draft; readers of the lost draft
        // learn that its activation is gone. A completed step's replay returns its result without streaming again.
        async Task<ReplyResult> StreamReplyAsync(CancellationToken cancellationToken)
        {
            List<ChatMessage> history = [.. log.Where(entry => entry.IsMessage).Select(ToChatMessage)];
            var options = new ChatOptions { AdditionalProperties = new() { [StreamingModel.TurnIdProperty] = message.Id } };
            var draft = log.BeginDraft();
            var messageId = draft.Id.ToString();
            var text = new StringBuilder();
            var fragments = 0;
            try
            {
                await foreach (var update in chatClient.GetStreamingResponseAsync(history, options, cancellationToken))
                {
                    if (update.Text is not { Length: > 0 } fragment)
                    {
                        continue;
                    }

                    text.Append(fragment);
                    fragments++;
                    if (message.JournalEachFragment)
                    {
                        log.Append(ConversationEntry.Delta(message.Id, fragment));
                        await WriteStateAsync(cancellationToken);
                    }
                    else
                    {
                        draft.Write(ConversationEntry.Delta(message.Id, fragment));
                    }
                }
            }
            catch (Exception exception)
            {
                if (draft.IsOpen)
                {
                    draft.Abandon(DescribeFailure(exception));
                }

                throw;
            }

            // The final synchronous code: the reply and the turn's end commit with the step's result, in one journal write.
            var sequence = draft.Commit(
                ConversationEntry.Assistant(messageId, message.Id, text.ToString()),
                ConversationEntry.TurnEnded(message.Id, TurnStatus.Completed));
            return new(messageId, sequence, fragments);
        }
    }

    public async IAsyncEnumerable<ConversationRead> ReadAsync(
        long epoch, long fromSequence, bool includeDrafts, LogDraftId? resumeDraftId, TimeSpan keepAlive,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        probe.ReaderStarted();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var events = log.ReadAsync(fromSequence, epoch, includeDrafts, resumeDraftId, stop.Token).GetAsyncEnumerator(stop.Token);
        Task<bool>? next = null;
        try
        {
            while (true)
            {
                next = events.MoveNextAsync().AsTask();
                while (!await ArrivesWithinAsync(next, keepAlive))
                {
                    yield return ConversationRead.KeepAlive;
                }

                if (!await next)
                {
                    yield break;
                }

                yield return new(events.Current);
            }
        }
        finally
        {
            // A reader which stops during a keep-alive leaves the log's read pending: end it before disposing it.
            await stop.CancelAsync();
            if (next is not null)
            {
                await ((Task)next).ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
            }

            await events.DisposeAsync();
            probe.ReaderEnded();
        }
    }

    public Task<ConversationEntry[]> GetMessagesAsync() => Task.FromResult(log.Where(entry => entry.IsMessage).ToArray());

    public Task<string> GetHostAsync() => Task.FromResult(RuntimeIdentity);

    private static async Task<bool> ArrivesWithinAsync(Task<bool> next, TimeSpan timeout)
    {
        if (!next.IsCompleted)
        {
            await ((Task)next).WaitAsync(timeout).ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
        }

        return next.IsCompleted;
    }

    private static ChatMessage ToChatMessage(ConversationEntry entry) =>
        new(entry.Kind == EntryKind.User ? ChatRole.User : ChatRole.Assistant, entry.Text);

    private static string DescribeFailure(Exception exception) => exception switch
    {
        OperationCanceledException when DurableTask.Current.IsTaskCancellationRequested => $"Cancelled: {DurableTask.Current.TaskCancellationReason}",
        OperationCanceledException => "The activation stopped.",
        _ => $"The model failed: {exception.Message}",
    };
}
