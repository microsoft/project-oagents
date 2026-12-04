using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.AI;

namespace Oagents.Testing;

/// <summary>An answer that a <see cref="FakeChatClient"/>'s script gives a request.</summary>
public sealed class ScriptedResponse
{
    private readonly Func<RecordedChatRequest, ChatResponse> _answer;

    private ScriptedResponse(Func<RecordedChatRequest, ChatResponse> answer) => _answer = answer;

    /// <summary>Answers with text, from the assistant.</summary>
    /// <param name="text">The text.</param>
    /// <returns>The answer.</returns>
    public static ScriptedResponse Text(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return new(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, text)));
    }

    /// <summary>Answers with a call of a tool, for the caller to run and send its result back.</summary>
    /// <param name="name">The tool's name.</param>
    /// <param name="arguments">The call's arguments, if it has any.</param>
    /// <param name="callId">
    /// The call's id, which its result refers to: unless given, <c>call-</c>, the number of messages in the request, and a digest
    /// of their roles, text, and the ids of the calls and results in them. It's the same whichever client answers the request,
    /// and different for requests whose messages differ in those: such as a conversation's later ones, even when the provider
    /// keeps the conversation, and gets only its new messages. Two requests alike in those, such as the same message sent twice
    /// in a conversation that the provider keeps, get the same id.
    /// </param>
    /// <returns>The answer.</returns>
    public static ScriptedResponse ToolCall(string name, IDictionary<string, object?>? arguments = null, string? callId = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        return new(request => new ChatResponse(
            new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(callId ?? CallIdOf(request), name, arguments)])));
    }

    /// <summary>Answers with a response: such as one that calls several tools, or that says how many tokens it used.</summary>
    /// <param name="response">The response.</param>
    /// <returns>The answer.</returns>
    public static ScriptedResponse From(ChatResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        return new(_ => response);
    }

    /// <summary>Answers with the response that a function makes of the request.</summary>
    /// <param name="answer">Makes the response.</param>
    /// <returns>The answer.</returns>
    public static ScriptedResponse From(Func<RecordedChatRequest, ChatResponse> answer)
    {
        ArgumentNullException.ThrowIfNull(answer);
        return new(answer);
    }

    /// <summary>Fails the request, as a model that's unavailable, or throttles its callers, does.</summary>
    /// <param name="exception">What the call throws.</param>
    /// <returns>The answer.</returns>
    public static ScriptedResponse Fail(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return new(_ => throw exception);
    }

    /// <summary>Answers with text, from the assistant; or, for no text, is no answer.</summary>
    /// <param name="text">The text.</param>
    [return: NotNullIfNotNull(nameof(text))]
    public static implicit operator ScriptedResponse?(string? text) => text is null ? null : Text(text);

    /// <summary>Answers with a response; or, for no response, is no answer.</summary>
    /// <param name="response">The response.</param>
    [return: NotNullIfNotNull(nameof(response))]
    public static implicit operator ScriptedResponse?(ChatResponse? response) => response is null ? null : From(response);

    internal ChatResponse Answer(RecordedChatRequest request) => _answer(request);

    // A digest of the request's messages, with the ids of the calls and results in them: a provider that keeps the conversation
    // gets only the messages that are new to it, so their number alone can repeat.
    private static string CallIdOf(RecordedChatRequest request)
    {
        var identity = new StringBuilder();
        foreach (var message in request.Messages)
        {
            identity.Append('\0').Append(message.Role.Value).Append('\0').Append(message.Text);
            foreach (var content in message.Contents)
            {
                if (content is FunctionCallContent call)
                {
                    identity.Append("\0call\0").Append(call.CallId);
                }
                else if (content is FunctionResultContent result)
                {
                    identity.Append("\0result\0").Append(result.CallId);
                }
            }
        }

        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(identity.ToString()));
        return $"call-{request.Messages.Count}-{Convert.ToHexStringLower(digest.AsSpan(0, 4))}";
    }
}

/// <summary>A request that a <see cref="FakeChatClient"/> got.</summary>
/// <param name="Messages">The conversation it sent: a copy of the list, as it was then.</param>
/// <param name="Options">A copy of its options, as they were then, or <see langword="null"/> if it had none.</param>
/// <param name="Streaming">Whether it asked for a streamed answer.</param>
public sealed record RecordedChatRequest(IReadOnlyList<ChatMessage> Messages, ChatOptions? Options, bool Streaming);
