using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.AI;
using Orleans.Durable.Journaling;
using Orleans.Durable.Tasks;

namespace Spikes.DurableTurn;

/// <summary>An agent whose turn runs as an Orleans durable task.</summary>
/// <remarks>
/// Pending turns journal their invocation. Aliases on the interface and the method, rather than CLR names, identify it,
/// so renaming either doesn't break the recovery of pending turns.
/// </remarks>
[Alias("oagents.spike.turn-agent")]
public interface ITurnAgentGrain : IGrainWithStringKey
{
    /// <summary>Runs one turn: model and tool calls until the model answers. Each call is a recorded step.</summary>
    [Alias("run-turn")]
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
[GenerateSerializer, Immutable, Alias("oagents.spike.turn-result.v1")]
public sealed record TurnResult(
    [property: Id(0)] TurnStatus Status,
    [property: Id(1)] string? Answer,
    [property: Id(2)] int ModelCalls,
    [property: Id(3)] string? CancellationReason);

/// <summary>A model response as a turn journals it: the JSON of Microsoft.Extensions.AI in an Oagents-owned, versioned record.</summary>
/// <remarks>Journaling <see cref="ChatResponse"/> itself would write its CLR type and assembly names into the journal.</remarks>
[GenerateSerializer, Immutable, Alias("oagents.spike.model-response.v1")]
public sealed record ModelResponse([property: Id(0)] string Json)
{
    private static JsonTypeInfo<ChatResponse> TypeInfo =>
        (JsonTypeInfo<ChatResponse>)AIJsonUtilities.DefaultOptions.GetTypeInfo(typeof(ChatResponse));

    public static ModelResponse From(ChatResponse response) => new(JsonSerializer.Serialize(response, TypeInfo));

    public ChatResponse ToChatResponse() => JsonSerializer.Deserialize(Json, TypeInfo)
        ?? throw new InvalidOperationException("A journaled model response is empty.");
}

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
                var response = (await DurableTask.Run<ModelResponse>(CallModelAsync).WithId($"model-{modelCalls}")).ToChatResponse();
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

                    // A step that a crash interrupts runs again under the same identity and run, so it passes the same key.
                    Task<string> InvokeToolAsync(CancellationToken cancellationToken) => tools.InvokeAsync(
                        call, $"{this.GetGrainId()}/{DurableTask.Current.Id}/{DurableTask.Current.Incarnation:N}", cancellationToken);
                }
            }

            return new(TurnStatus.StepLimitReached, null, modelCalls, null);
        }
        catch (OperationCanceledException) when (DurableTask.Current.IsTaskCancellationRequested)
        {
            // The turn ends cleanly: its result, journaled like any other, says why it stopped.
            return new(TurnStatus.Cancelled, null, modelCalls, DurableTask.Current.TaskCancellationReason);
        }

        // Steps are local functions rather than lambdas: lambdas in loops crash the durable task replay analyzer (see FINDINGS.md).
        async Task<ModelResponse> CallModelAsync(CancellationToken cancellationToken) =>
            ModelResponse.From(await chatClient.GetResponseAsync(messages, options, cancellationToken));
    }
}
