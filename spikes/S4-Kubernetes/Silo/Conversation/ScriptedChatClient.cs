using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Spikes.Streaming.Hosting;

namespace Spikes.Kubernetes.Conversation;

/// <summary>
/// A model whose reply the user's message scripts, such as <c>fragments=600 delay=20</c>: the pod that runs a turn isn't
/// the test's process, so the script travels with the message. The reply is spike S3's: <c>w0 w1 …</c>.
/// </summary>
public sealed partial class ScriptedChatClient : IChatClient
{
    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var script = ScriptOf(messages.LastOrDefault(message => message.Role == ChatRole.User)?.Text ?? "");
        for (var index = 0; index < script.Fragments; index++)
        {
            await Task.Delay(script.Delay, cancellationToken);
            yield return new ChatResponseUpdate(ChatRole.Assistant, ModelScript.Fragment(index));
        }
    }

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        GetStreamingResponseAsync(messages, options, cancellationToken).ToChatResponseAsync(cancellationToken);

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }

    private static ModelScript ScriptOf(string text) => new(
        Number(Fragments().Match(text)) ?? 20,
        TimeSpan.FromMilliseconds(Number(Delay().Match(text)) ?? 20));

    private static int? Number(Match match) => match.Success ? int.Parse(match.Groups[1].ValueSpan, CultureInfo.InvariantCulture) : null;

    [GeneratedRegex(@"fragments=(\d+)")]
    private static partial Regex Fragments();

    [GeneratedRegex(@"delay=(\d+)")]
    private static partial Regex Delay();
}
