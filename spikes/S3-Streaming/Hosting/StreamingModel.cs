using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Spikes.Streaming.Hosting;

/// <summary>How the model streams one turn's reply.</summary>
/// <param name="Fragments">How many fragments the reply has.</param>
/// <param name="Delay">The pause before each fragment; zero streams as fast as the caller reads, yielding between fragments.</param>
public sealed record ModelScript(int Fragments, TimeSpan Delay)
{
    /// <summary>The model's first attempt waits before this fragment until the test releases it.</summary>
    public int? HoldBefore { get; init; }

    /// <summary>The model's second attempt, after a crash or a failure, waits before this fragment until the test releases it.</summary>
    public int? RetryHoldBefore { get; init; }

    /// <summary>The model's first <see cref="FailAttempts"/> attempts throw before this fragment.</summary>
    public int? FailBefore { get; init; }

    public int FailAttempts { get; init; } = int.MaxValue;

    public static string Fragment(int index) => $"w{index} ";

    public string Text => string.Concat(Enumerable.Range(0, Fragments).Select(Fragment));
}

/// <summary>A point where a model attempt waits, so a test can disconnect or kill a silo mid-stream.</summary>
public sealed class Hold
{
    private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Reached => _reached.Task;

    public Task Released => _released.Task;

    public void Reach() => _reached.TrySetResult();

    public void Release() => _released.TrySetResult();
}

/// <summary>A scripted streaming model. The turn's ID, which the conversation passes in the options, selects the script.</summary>
public sealed class StreamingModel(StreamProbe probe) : IChatClient
{
    public const string TurnIdProperty = "oagents.turn-id";

    private readonly ConcurrentDictionary<string, ModelScript> _scripts = new();
    private readonly ConcurrentDictionary<string, int> _calls = new();
    private readonly ConcurrentDictionary<(string TurnId, int Attempt), Hold> _holds = new();

    public ModelScript Default { get; set; } = new(Fragments: 20, Delay: TimeSpan.FromMilliseconds(1));

    public void Script(string turnId, ModelScript script) => _scripts[turnId] = script;

    public ModelScript ScriptOf(string turnId) => _scripts.GetValueOrDefault(turnId) ?? Default;

    /// <summary>How many times the model was asked for the turn's reply.</summary>
    public int CallsFor(string turnId) => _calls.GetValueOrDefault(turnId);

    public Hold HoldOf(string turnId, int attempt = 1) => _holds.GetOrAdd((turnId, attempt), static _ => new Hold());

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var turnId = options?.AdditionalProperties?.TryGetValue(TurnIdProperty, out var value) is true && value is string id ? id : "";
        var script = ScriptOf(turnId);
        var attempt = _calls.AddOrUpdate(turnId, 1, static (_, calls) => calls + 1);
        for (var index = 0; index < script.Fragments; index++)
        {
            if (index == (attempt switch { 1 => script.HoldBefore, 2 => script.RetryHoldBefore, _ => null }))
            {
                var hold = HoldOf(turnId, attempt);
                hold.Reach();
                await hold.Released.WaitAsync(cancellationToken);
            }

            if (index == script.FailBefore && attempt <= script.FailAttempts)
            {
                throw new InvalidOperationException($"injected failure before fragment {index}");
            }

            if (script.Delay > TimeSpan.Zero)
            {
                await Task.Delay(script.Delay, cancellationToken);
            }
            else
            {
                // Without a pause the stream would complete synchronously, and readers would see nothing until it ended.
                await Task.Yield();
            }

            probe.Produced(turnId, index);
            yield return new ChatResponseUpdate(ChatRole.Assistant, ModelScript.Fragment(index));
        }
    }

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        GetStreamingResponseAsync(messages, options, cancellationToken).ToChatResponseAsync(cancellationToken);

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}
