using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Durable.Journaling;
using Orleans.Durable.Tasks;

namespace Spikes.MafParity.Agents;

/// <summary>
/// The S1 turn engine, with the streaming of spike S3: an explicit loop on Microsoft.Extensions.AI types in which every
/// model call and every tool call is a recorded durable-task step. A model step streams its text into a draft of the
/// conversation log and commits the message, in the same journal write as the step's result.
/// </summary>
public sealed class AgentGrain(
    IChatClient model,
    AgentCatalog catalog,
    [FromKeyedServices(AgentGrain.ConversationState)] IDurableLog<ConversationEntry> log) : DurableGrain, IAgentGrain
{
    public const string ConversationState = "conversation";

    /// <summary>The <see cref="ChatOptions.AdditionalProperties"/> through which the model learns what it serves.</summary>
    public const string AgentProperty = "oagents.agent";

    public const string SessionProperty = "oagents.session";

    public const string TurnProperty = "oagents.turn-id";

    public const string StepProperty = "oagents.step";

    public static string KeyOf(string agent, string session) => $"{agent}/{session}";

    private string AgentName => this.GetPrimaryKeyString().Split('/', 2)[0];

    public async Task<Submission> SubmitAsync(UserMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        // Checking and appending have no await between them, so concurrent submissions of one message start one turn.
        if (log.Any(entry => entry.Kind == EntryKind.User && entry.Id == message.Id))
        {
            return new(message.Id, Started: false);
        }

        log.Append(ConversationEntry.User(message.Id, message.Text));

        // The turn's invocation commits with the message, and the turn starts once that write is durable.
        _ = this.AsReference<IAgentGrain>().RunTurnAsync(message).WithId(message.Id).Post();
        await WriteStateAsync();
        return new(message.Id, Started: true);
    }

    public async DurableTask<TurnResult> RunTurnAsync(UserMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var agent = catalog[AgentName];
        var modelCalls = 0;
        try
        {
            // A turn which a workflow or another caller starts directly, rather than SubmitAsync, records what it answers first.
            await DurableTask.Run(RecordUserMessage).WithId("user");
            while (modelCalls < agent.MaxModelCalls)
            {
                modelCalls++;
                var response = (await DurableTask.Run<ModelResponse>(CallModelAsync).WithId($"model-{modelCalls}")).ToChatResponse();
                var calls = response.Messages.SelectMany(item => item.Contents).OfType<FunctionCallContent>().ToList();
                if (calls.Count == 0)
                {
                    return new(TurnStatus.Completed, response.Text, modelCalls, null);
                }

                foreach (var call in calls)
                {
                    // Named after the model's call ID, which the recorded response fixes, so a replay maps each result to its call.
                    var context = new ToolContext(this.GetGrainId(), message.Id, call.CallId, GrainFactory, ServiceProvider);
                    if (agent.Tool(call.Name) is DurableTool durable)
                    {
                        // Shielded: a cancellation which arrives once the tool has completed doesn't lose its result.
                        var result = await durable.InvokeAsync(call, context).WithId($"tool-{call.CallId}");
                        await DurableTask.Run(RecordResult).WithId($"result-{call.CallId}").Shielded();

                        void RecordResult(CancellationToken cancellationToken) =>
                            log.Append(ConversationEntry.ToolResult(message.Id, call.CallId, result));
                    }
                    else
                    {
                        await DurableTask.Run<string>(InvokeStepToolAsync).WithId($"tool-{call.CallId}");
                    }

                    // The result commits with the step's result, in one journal write.
                    async Task<string> InvokeStepToolAsync(CancellationToken cancellationToken)
                    {
                        var result = agent.Tool(call.Name) is StepTool tool
                            ? await tool.InvokeAsync(call, context, cancellationToken)
                            : $"Error: there is no tool named {call.Name}.";
                        log.Append(ConversationEntry.ToolResult(message.Id, call.CallId, result));
                        return result;
                    }
                }
            }

            await DurableTask.Run(EndAtLimit).WithId("end-at-limit");
            return new(TurnStatus.StepLimitReached, null, modelCalls, null);

            void EndAtLimit(CancellationToken cancellationToken) => EndTurn(message, TurnStatus.StepLimitReached, null);
        }
        catch (OperationCanceledException) when (DurableTask.Current.IsTaskCancellationRequested)
        {
            // A cancelled body reaches no further durable operation unless it is shielded.
            var reason = DurableTask.Current.TaskCancellationReason;
            await DurableTask.Run(EndCancelled).WithId("end-cancelled").Shielded();
            return new(TurnStatus.Cancelled, null, modelCalls, reason);

            void EndCancelled(CancellationToken cancellationToken) => EndTurn(message, TurnStatus.Cancelled, reason);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await DurableTask.Run(EndFailed).WithId("end-failed");
            return new(TurnStatus.Failed, null, modelCalls, exception.Message);

            void EndFailed(CancellationToken cancellationToken) => EndTurn(message, TurnStatus.Failed, exception.Message);
        }

        void RecordUserMessage(CancellationToken cancellationToken)
        {
            if (!log.Any(entry => entry.Kind == EntryKind.User && entry.Id == message.Id))
            {
                log.Append(ConversationEntry.User(message.Id, message.Text));
            }
        }

        // A model step which a crash interrupts runs again in the next activation, with a new draft; readers of the lost draft
        // learn that its activation is gone. A completed step's replay returns its result without calling the model again.
        async Task<ModelResponse> CallModelAsync(CancellationToken cancellationToken)
        {
            var step = $"model-{modelCalls}";
            var history = HistoryFor(message.Id);
            var options = new ChatOptions
            {
                Instructions = agent.Instructions,
                Tools = [.. agent.Tools.Select(tool => tool.Declaration)],
                AdditionalProperties = new()
                {
                    [AgentProperty] = agent.Name,
                    [SessionProperty] = this.GetPrimaryKeyString(),
                    [TurnProperty] = message.Id,
                    [StepProperty] = step,
                },
            };

            IDurableLogDraft<ConversationEntry>? draft = null;
            List<ChatResponseUpdate> updates = [];
            try
            {
                await foreach (var update in model.GetStreamingResponseAsync(history, options, cancellationToken))
                {
                    updates.Add(update);
                    if (update.Text is { Length: > 0 } fragment)
                    {
                        // A reply streams; a response which only calls tools opens no draft.
                        draft ??= log.BeginDraft();
                        draft.Write(ConversationEntry.Delta(message.Id, fragment));
                    }
                }
            }
            catch (Exception exception)
            {
                if (draft is { IsOpen: true })
                {
                    draft.Abandon(DescribeFailure(exception));
                }

                throw;
            }

            var response = updates.ToChatResponse();
            List<ConversationEntry> entries = [ConversationEntry.Assistant(draft?.Id.ToString() ?? $"{message.Id}/{step}", message.Id, response)];
            if (!response.Messages.SelectMany(item => item.Contents).OfType<FunctionCallContent>().Any())
            {
                entries.Add(ConversationEntry.TurnEnded(message.Id, TurnStatus.Completed));
            }

            // The final synchronous code: the message, and the turn's end, commit with the step's result in one journal write.
            if (draft is not null)
            {
                draft.Commit(CollectionsMarshal.AsSpan(entries));
            }
            else
            {
                foreach (var entry in entries)
                {
                    log.Append(entry);
                }
            }

            return ModelResponse.From(response);
        }
    }

    public async IAsyncEnumerable<ConversationRead> ReadAsync(
        long epoch, long fromSequence, bool includeDrafts, LogDraftId? resumeDraftId, TimeSpan keepAlive,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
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
        }
    }

    public Task<ConversationEntry[]> GetEntriesAsync() => Task.FromResult(log.ToArray());

    /// <summary>
    /// The conversation as a model call of turn <paramref name="turnId"/> sees it: whole turns, every ended turn in the order the
    /// turns began, then this turn. A parked turn holds no activation, so other turns can run meanwhile; a turn still running
    /// elsewhere has tool calls without results yet, which a model rejects, and its entries would split this turn's.
    /// </summary>
    private List<ChatMessage> HistoryFor(string turnId)
    {
        var ended = log.Where(entry => entry.Kind == EntryKind.TurnEnded).Select(entry => entry.TurnId).ToHashSet(StringComparer.Ordinal);
        return
        [
            .. log.Where(entry => entry.IsHistory && (ended.Contains(entry.TurnId) || entry.TurnId == turnId))
                .GroupBy(entry => entry.TurnId, StringComparer.Ordinal)
                .OrderBy(turn => turn.Key == turnId)
                .SelectMany(turn => turn)
                .Select(entry => entry.ToChatMessage()),
        ];
    }

    /// <summary>
    /// Ends a turn in the log: its user message, if it never got there; a result for each of its tool calls which has none, so
    /// that later turns stay valid for the model; then the end. It runs in a step, which a replay doesn't run again.
    /// </summary>
    private void EndTurn(UserMessage message, TurnStatus status, string? reason)
    {
        if (!log.Any(entry => entry.Kind == EntryKind.User && entry.Id == message.Id))
        {
            log.Append(ConversationEntry.User(message.Id, message.Text));
        }

        var answered = log.Where(entry => entry.Kind == EntryKind.ToolResult && entry.TurnId == message.Id)
            .Select(entry => entry.CallId).ToHashSet(StringComparer.Ordinal);
        var unanswered = log.Where(entry => entry.Kind == EntryKind.Assistant && entry.TurnId == message.Id)
            .SelectMany(entry => entry.ToolCalls ?? []).Where(call => !answered.Contains(call.CallId)).ToList();
        foreach (var call in unanswered)
        {
            log.Append(ConversationEntry.ToolResult(message.Id, call.CallId, $"The call didn't complete: the turn ended {status}{(reason is null ? "" : $" ({reason})")}."));
        }

        log.Append(ConversationEntry.TurnEnded(message.Id, status, reason));
    }

    private static async Task<bool> ArrivesWithinAsync(Task<bool> next, TimeSpan timeout)
    {
        if (!next.IsCompleted)
        {
            await ((Task)next).WaitAsync(timeout).ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
        }

        return next.IsCompleted;
    }

    private static string DescribeFailure(Exception exception) => exception switch
    {
        OperationCanceledException when DurableTask.Current.IsTaskCancellationRequested => $"Cancelled: {DurableTask.Current.TaskCancellationReason}",
        OperationCanceledException => "The activation stopped.",
        _ => $"The model failed: {exception.Message}",
    };
}
