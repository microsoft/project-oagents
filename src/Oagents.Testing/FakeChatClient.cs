using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace Oagents.Testing;

/// <summary>
/// A chat client that answers from scripts, and records the requests it gets: a model for tests, and for an application's
/// deterministic mode, which runs without one.
/// </summary>
/// <remarks>
/// <para>
/// A script answers requests in order, an answer each. A script for the requests that match a condition, such as an agent's,
/// answers before the client's own script, which answers the rest: the first script, in the order they were added, that
/// matches a request and has an answer left answers it. A request that no script answers gets the answer of the function
/// that the client was created with, if it has one; otherwise it fails, saying which request it was.
/// </para>
/// <para>
/// A script is the client's state, which suits a test whose silos share one client, and whose model calls each happen once.
/// A function answers from the request alone, so a request gets the same answer whichever client, process or attempt it comes
/// to: as an application's deterministic mode needs, where each silo has a client of its own and an agent can move, and a
/// test whose handlers can run again.
/// </para>
/// <para>
/// It answers as a model does: asynchronously, each request with a copy of its answer, whose response, messages, text, tool
/// calls and usage the caller can change; a streamed answer a word at a time, among its other contents; and a conversation
/// that a model provider would reject fails: one with a tool call that the call's result doesn't follow.
/// </para>
/// <para>It's safe to share, such as one instance for every silo of a test cluster.</para>
/// </remarks>
public sealed partial class FakeChatClient : IChatClient
{
    private static readonly ChatClientMetadata Metadata = new("fake");

    private readonly Func<RecordedChatRequest, ScriptedResponse?>? _answer;
    private readonly Lock _lock = new();
    private readonly List<(Func<RecordedChatRequest, bool> Match, Queue<ScriptedResponse> Answers)> _scripts = [];
    private readonly Queue<ScriptedResponse> _answers = new();
    private readonly List<RecordedChatRequest> _requests = [];
    private int _count;

    /// <summary>Creates a client without scripts, which fails each request until a script answers it.</summary>
    public FakeChatClient()
    {
    }

    /// <summary>Creates a client whose function answers the requests that no script does, from the request alone.</summary>
    /// <param name="answer">Answers a request: text, or a <see cref="ScriptedResponse"/>; or <see langword="null"/>, which fails it.</param>
    public FakeChatClient(Func<RecordedChatRequest, ScriptedResponse?> answer)
    {
        ArgumentNullException.ThrowIfNull(answer);
        _answer = answer;
    }

    /// <summary>
    /// Gets whether the client records the requests it gets, as it does unless set: an application's deterministic mode, whose
    /// requests nobody reads, can turn it off, since they add up.
    /// </summary>
    public bool RecordsRequests { get; init; } = true;

    /// <summary>Gets the requests the client got, in order, whether it answered them or not.</summary>
    public IReadOnlyList<RecordedChatRequest> Requests
    {
        get
        {
            lock (_lock)
            {
                return [.. _requests];
            }
        }
    }

    /// <summary>Scripts the answers to the requests that no script for a condition answers, after those scripted already.</summary>
    /// <param name="answers">The answers, in order: text, or a <see cref="ScriptedResponse"/>.</param>
    /// <returns>The client.</returns>
    public FakeChatClient Script(params IEnumerable<ScriptedResponse> answers)
    {
        var scripted = Checked(answers);
        lock (_lock)
        {
            foreach (var answer in scripted)
            {
                _answers.Enqueue(answer);
            }
        }

        return this;
    }

    /// <summary>Scripts the answers to the requests that match a condition, such as the requests of one agent.</summary>
    /// <param name="match">Whether the script answers a request. It runs as the client picks a script, so it should be quick.</param>
    /// <param name="answers">The answers, in order: text, or a <see cref="ScriptedResponse"/>.</param>
    /// <returns>The client.</returns>
    public FakeChatClient Script(Func<RecordedChatRequest, bool> match, params IEnumerable<ScriptedResponse> answers)
    {
        ArgumentNullException.ThrowIfNull(match);
        var queue = new Queue<ScriptedResponse>(Checked(answers));
        lock (_lock)
        {
            _scripts.Add((match, queue));
        }

        return this;
    }

    /// <inheritdoc />
    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var (request, number, answer) = Take(messages, options, streaming: false, cancellationToken);
        await Task.Yield();
        return Answer(request, number, answer);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var (request, number, answer) = Take(messages, options, streaming: true, cancellationToken);
        foreach (var update in Fragments(Answer(request, number, answer)))
        {
            // Each fragment comes on its own, so that a reader sees the answer as it streams, rather than once it's done.
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            yield return update;
        }
    }

    /// <inheritdoc />
    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        return serviceKey is not null ? null
            : serviceType == typeof(ChatClientMetadata) ? Metadata
            : serviceType.IsInstanceOfType(this) ? this
            : null;
    }

    /// <summary>Does nothing: the client holds nothing to release.</summary>
    public void Dispose()
    {
    }

    private static ScriptedResponse[] Checked(IEnumerable<ScriptedResponse> answers)
    {
        ArgumentNullException.ThrowIfNull(answers);
        ScriptedResponse[] checkedAnswers = [.. answers];
        return checkedAnswers.Contains(null) ? throw new ArgumentException("A script has no null answers.", nameof(answers)) : checkedAnswers;
    }

    // Records the request, and takes the answer that a script has for it, in one step, so that each answer goes to one request.
    private (RecordedChatRequest Request, int Number, ScriptedResponse? Answer) Take(
        IEnumerable<ChatMessage> messages, ChatOptions? options, bool streaming, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(messages);
        cancellationToken.ThrowIfCancellationRequested();
        var request = new RecordedChatRequest([.. messages], options?.Clone(), streaming);
        lock (_lock)
        {
            var number = ++_count;
            if (RecordsRequests)
            {
                _requests.Add(request);
            }

            RejectInvalid(request, number);
            foreach (var (match, answers) in _scripts)
            {
                if (answers.Count > 0 && match(request))
                {
                    return (request, number, answers.Dequeue());
                }
            }

            return (request, number, _answers.TryDequeue(out var answer) ? answer : null);
        }
    }

    private ChatResponse Answer(RecordedChatRequest request, int number, ScriptedResponse? answer)
    {
        answer ??= _answer?.Invoke(request);
        if (answer is null)
        {
            throw new InvalidOperationException(
                $"No script answers request {number}, whose last message is {Describe(request.Messages)}. Script an answer for it, or give the client a function that answers it.");
        }

        return Copy(answer.Answer(request) ?? throw new InvalidOperationException($"Request {number}'s answer is null."));
    }

    // A copy of an answer for each request, with the values that the script holds: callers change the answers they get, as
    // M.E.AI's tool loop marks the calls that it ran, and adds their usage up. The response, its messages, their text, tool
    // calls and usage are the copy's own; other contents, and the values of properties, are the script's.
    private static ChatResponse Copy(ChatResponse response) => new([.. response.Messages.Select(Copy)])
    {
        AdditionalProperties = response.AdditionalProperties?.Clone(),
        ContinuationToken = response.ContinuationToken,
        ConversationId = response.ConversationId,
        CreatedAt = response.CreatedAt,
        FinishReason = response.FinishReason,
        ModelId = response.ModelId,
        RawRepresentation = response.RawRepresentation,
        ResponseId = response.ResponseId,
        Usage = Copy(response.Usage),
    };

    private static ChatMessage Copy(ChatMessage message)
    {
        var copy = message.Clone();
        copy.AdditionalProperties = message.AdditionalProperties?.Clone();
        copy.Contents = [.. message.Contents.Select(Copy)];
        return copy;
    }

    private static AIContent Copy(AIContent content)
    {
        AIContent? copy = content.GetType() == typeof(FunctionCallContent) && content is FunctionCallContent call
            ? new FunctionCallContent(call.CallId, call.Name, call.Arguments is null ? null : new Dictionary<string, object?>(call.Arguments))
            {
                Exception = call.Exception,
                InformationalOnly = call.InformationalOnly,
            }
            : content.GetType() == typeof(UsageContent) && content is UsageContent usage ? new UsageContent(Copy(usage.Details))
            : content.GetType() == typeof(TextContent) && content is TextContent text ? new TextContent(text.Text)
            : content.GetType() == typeof(TextReasoningContent) && content is TextReasoningContent reasoning
                ? new TextReasoningContent(reasoning.Text) { ProtectedData = reasoning.ProtectedData }
            : null;
        if (copy is null)
        {
            return content;
        }

        copy.AdditionalProperties = content.AdditionalProperties?.Clone();
        copy.Annotations = content.Annotations is null ? null : [.. content.Annotations];
        copy.RawRepresentation = content.RawRepresentation;
        return copy;
    }

    [return: NotNullIfNotNull(nameof(usage))]
    private static UsageDetails? Copy(UsageDetails? usage)
    {
        if (usage is null)
        {
            return null;
        }

        var copy = new UsageDetails();
        copy.Add(usage);
        return copy;
    }

    /// <summary>
    /// Rejects a conversation as model providers do, with a bad request: each tool call needs its result, in the tool messages that
    /// follow the assistant message that made it, before any other message, or after it in that message, for a call that the
    /// provider ran itself. A call that a tool loop ran, and marked informational, still needs its result.
    /// </summary>
    private static void RejectInvalid(RecordedChatRequest request, int number)
    {
        // A provider that keeps the conversation gets only the messages that are new to it, such as the results of its calls.
        if (request.Options?.ConversationId is not null)
        {
            return;
        }

        HashSet<string> pending = new(StringComparer.Ordinal);
        foreach (var message in request.Messages)
        {
            if (pending.Count > 0 && message.Role != ChatRole.Tool)
            {
                break;
            }

            foreach (var content in message.Contents)
            {
                if (content is FunctionCallContent call)
                {
                    pending.Add(call.CallId);
                }
                else if (content is FunctionResultContent result && !pending.Remove(result.CallId))
                {
                    throw Invalid($"a result for tool call '{result.CallId}', which no call before it made, or another result answered");
                }
            }
        }

        if (pending.Count > 0)
        {
            throw Invalid($"tool calls that their results don't follow: {string.Join(", ", pending.Select(id => $"'{id}'"))}");
        }

        InvalidOperationException Invalid(string reason) =>
            new($"Request {number}'s conversation is one that a model provider would reject: {reason}.");
    }

    // A streamed answer: its plain text a word at a time, as a model streams tokens, and its other contents as they come in
    // turn, whole: such as text with citations, whose places in the text a word wouldn't keep.
    private static IEnumerable<ChatResponseUpdate> Fragments(ChatResponse response)
    {
        foreach (var update in response.ToChatResponseUpdates())
        {
            List<AIContent> others = [];
            foreach (var content in update.Contents)
            {
                if (content is not TextContent { Text.Length: > 0, Annotations: null or [], AdditionalProperties: null or { Count: 0 } } text
                    || content.GetType() != typeof(TextContent))
                {
                    others.Add(content);
                    continue;
                }

                if (others.Count > 0)
                {
                    yield return Fragment(update, others);
                    others = [];
                }

                foreach (Match word in Word().Matches(text.Text))
                {
                    yield return Fragment(update, [new TextContent(word.Value)]);
                }
            }

            if (others.Count > 0 || update.Contents.Count == 0)
            {
                yield return Fragment(update, others);
            }
        }
    }

    private static ChatResponseUpdate Fragment(ChatResponseUpdate update, IList<AIContent> contents)
    {
        var fragment = update.Clone();
        fragment.Contents = contents;
        return fragment;
    }

    private static string Describe(IReadOnlyList<ChatMessage> messages)
    {
        if (messages.Count == 0)
        {
            return "none";
        }

        var text = messages[^1].Text;
        return $"{messages[^1].Role}'s '{(text.Length <= 100 ? text : $"{text[..100]}…")}'";
    }

    [GeneratedRegex(@"\S+\s*|\s+")]
    private static partial Regex Word();
}
