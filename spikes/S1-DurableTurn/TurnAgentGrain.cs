using Microsoft.Extensions.AI;
using Orleans.Durable.Journaling;
using Orleans.Durable.Tasks;

namespace Spikes.DurableTurn;

/// <summary>An agent whose turn runs as an Orleans durable task.</summary>
public interface ITurnAgentGrain : IGrainWithStringKey
{
    /// <summary>Runs one turn: model and tool calls until the model answers. Each call is a recorded step.</summary>
    DurableTask<TurnResult> RunTurnAsync(string userMessage);
}

/// <summary>How a turn ended.</summary>
public enum TurnStatus
{
    Completed,
    Cancelled,
    StepLimitReached,
}

/// <summary>The outcome of a turn, journaled as the durable task's result.</summary>
[GenerateSerializer, Immutable]
public sealed record TurnResult(
    [property: Id(0)] TurnStatus Status,
    [property: Id(1)] string? Answer,
    [property: Id(2)] int ModelCalls,
    [property: Id(3)] string? CancellationReason);

/// <summary>
/// The prototype turn engine (ADR-0014): an explicit loop on Microsoft.Extensions.AI types, in which every model call and every
/// tool call is a recorded durable-task step. A replay after a crash returns the recorded results instead of calling again.
/// </summary>
public sealed class TurnAgentGrain(IChatClient chatClient, SpikeTools tools) : DurableGrain, ITurnAgentGrain
{
    public const int MaxModelCalls = 4;

    public async DurableTask<TurnResult> RunTurnAsync(string userMessage)
    {
        List<ChatMessage> messages = [new(ChatRole.User, userMessage)];
        var options = new ChatOptions { Tools = [.. tools.Functions.Values] };
        var modelCalls = 0;
        try
        {
            while (modelCalls < MaxModelCalls)
            {
                modelCalls++;
                var response = await DurableTask.Run<ChatResponse>(CallModelAsync).WithId($"model-{modelCalls}");
                messages.AddRange(response.Messages);

                var calls = response.Messages.SelectMany(message => message.Contents).OfType<FunctionCallContent>().ToList();
                if (calls.Count == 0)
                {
                    return new(TurnStatus.Completed, response.Text, modelCalls, null);
                }

                foreach (var call in calls)
                {
                    // Named after the model's call id, which the recorded response fixes, so a replay maps each result to its call.
                    var result = await DurableTask.Run<string>(InvokeToolAsync).WithId($"tool-{call.CallId}");
                    messages.Add(new(ChatRole.Tool, [new FunctionResultContent(call.CallId, result)]));

                    Task<string> InvokeToolAsync(CancellationToken cancellationToken) => tools.InvokeAsync(call, cancellationToken);
                }
            }

            return new(TurnStatus.StepLimitReached, null, modelCalls, null);
        }
        catch (OperationCanceledException) when (DurableTask.Current.IsTaskCancellationRequested)
        {
            // The turn ends cleanly: its result, journaled like any other, says why it stopped.
            return new(TurnStatus.Cancelled, null, modelCalls, DurableTask.Current.TaskCancellationReason);
        }

        // Steps are local functions rather than lambdas: lambdas here crash the durable task replay analyzer (see FINDINGS.md).
        Task<ChatResponse> CallModelAsync(CancellationToken cancellationToken) => chatClient.GetResponseAsync(messages, options, cancellationToken);
    }
}
