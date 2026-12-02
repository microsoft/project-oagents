using System.Globalization;
using Microsoft.Extensions.AI;

namespace Spikes.Declarative.Hosting;

/// <summary>
/// A model that answers with what it was given: the first line of the system instructions, the model, the temperature,
/// the tools and the number of earlier messages. A reply therefore shows which version of a definition produced it.
/// A message that contains <see cref="Fail"/> makes the call fail.
/// </summary>
public sealed class ScriptedChatClient : IChatClient
{
    public const string Fail = "[fail]";

    private int _calls;

    public int Calls => Volatile.Read(ref _calls);

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _calls);
        var list = messages.ToList();
        if (list[^1].Text.Contains(Fail, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The model is unavailable.");
        }

        var instructions = list.FirstOrDefault(message => message.Role == ChatRole.System)?.Text.Split('\n')[0] ?? "";
        var tools = options?.Tools is { Count: > 0 } available ? string.Join(",", available.Select(tool => tool.Name)) : "none";
        var temperature = options?.Temperature?.ToString(CultureInfo.InvariantCulture) ?? "default";
        var text = $"{instructions} [model {options?.ModelId}, temperature {temperature}, tools {tools}, {list.Count - 2} earlier messages] {list[^1].Text}";
        return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, text)));
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The spike's agents don't stream.");

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}
