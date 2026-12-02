using Microsoft.Extensions.AI;

namespace Spikes.DurableTurn;

/// <summary>A deterministic <see cref="IChatClient"/> that answers from a script and counts its calls.</summary>
/// <remarks>Every silo gets the same instance, so the count survives a silo crash.</remarks>
public sealed class ScriptedChatClient(IReadOnlyList<Func<IReadOnlyList<ChatMessage>, ChatResponse>> script) : IChatClient
{
    private int _calls;

    /// <summary>How often the model was called.</summary>
    public int Calls => Volatile.Read(ref _calls);

    /// <inheritdoc />
    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var call = Interlocked.Increment(ref _calls);
        if (call > script.Count)
        {
            throw new InvalidOperationException($"The script holds {script.Count} model responses; call {call} is unexpected.");
        }

        return Task.FromResult(script[call - 1]([.. messages]));
    }

    /// <inheritdoc />
    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Spike S1 doesn't stream; spike S3 covers streaming.");

    /// <inheritdoc />
    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    /// <inheritdoc />
    public void Dispose()
    {
    }
}
