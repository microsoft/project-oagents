using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Spikes.MafParity.Agents;

namespace Spikes.MafParity.Hosting;

/// <summary>One call of the scripted model.</summary>
/// <param name="Agent">The agent the call serves.</param>
/// <param name="Session">The agent session's grain key.</param>
/// <param name="TurnId">The turn the call belongs to.</param>
/// <param name="Step">The turn's step, such as <c>model-2</c>.</param>
/// <param name="Attempt">The attempt of the step: more than 1 when a crash or a re-execution called the model again.</param>
/// <param name="Messages">The conversation the model saw.</param>
public sealed record ModelCall(string Agent, string Session, string TurnId, string Step, int Attempt, IReadOnlyList<ChatMessage> Messages)
{
    /// <summary>The text of the last user message.</summary>
    public string LastUserText => Messages.LastOrDefault(message => message.Role == ChatRole.User)?.Text ?? "";

    /// <summary>The tool results in the conversation, by call ID.</summary>
    public IReadOnlyDictionary<string, string> ToolResults => Messages
        .SelectMany(message => message.Contents).OfType<FunctionResultContent>()
        .ToDictionary(result => result.CallId, result => result.Result?.ToString() ?? "", StringComparer.Ordinal);
}

/// <summary>What the scripted model answers: text, which it streams as fragments, then tool calls.</summary>
public sealed partial record ModelReply
{
    public IReadOnlyList<string> Fragments { get; init; } = [];

    public IReadOnlyList<FunctionCallContent> ToolCalls { get; init; } = [];

    /// <summary>The pause before each fragment; zero yields between fragments.</summary>
    public TimeSpan FragmentDelay { get; init; }

    public string Text => string.Concat(Fragments);

    /// <summary>Text streamed a word at a time, as a model streams tokens.</summary>
    public static ModelReply Words(string text) => new() { Fragments = [.. Word().Matches(text).Select(match => match.Value)] };

    public static ModelReply Calls(params FunctionCallContent[] calls) => new() { ToolCalls = calls };

    public static FunctionCallContent Call(string callId, string tool, params (string Name, object? Value)[] arguments) =>
        new(callId, tool, arguments.ToDictionary(argument => argument.Name, argument => argument.Value));

    [GeneratedRegex(@"\S+\s*|\s+")]
    private static partial Regex Word();
}

/// <summary>
/// A deterministic streaming <see cref="IChatClient"/> that answers each agent from its script and records every call. A
/// test can hold any attempt of any step before any fragment, to crash a silo or cancel a turn mid-stream.
/// </summary>
/// <remarks>Every silo gets the same instance, so its records survive a silo crash.</remarks>
public sealed class ScriptedModel : IChatClient
{
    private readonly ConcurrentDictionary<string, Func<ModelCall, ModelReply>> _scripts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string Session, string TurnId, string Step), int> _attempts = new();
    private readonly ConcurrentDictionary<(string Session, string TurnId, string Step, int Attempt, int Fragment), Hold> _holds = new();
    private readonly ConcurrentQueue<ModelCall> _calls = new();

    /// <summary>Every call so far, in order.</summary>
    public IReadOnlyList<ModelCall> Calls => [.. _calls];

    public void Script(string agent, Func<ModelCall, ModelReply> script) => _scripts[agent] = script;

    /// <summary>
    /// Holds attempt <paramref name="attempt"/> of a step before fragment <paramref name="fragment"/>. A fragment index equal to
    /// the reply's fragment count holds it after its text, before its tool calls and its end.
    /// </summary>
    public Hold HoldAt(string session, string turnId, string step, int fragment = 0, int attempt = 1) =>
        _holds.GetOrAdd((session, turnId, step, attempt, fragment), static _ => new Hold());

    /// <summary>How many calls served a session.</summary>
    public int CallsOf(string session) => _calls.Count(call => call.Session == session);

    /// <summary>How many times a step called the model.</summary>
    public int AttemptsOf(string session, string turnId, string step) => _attempts.GetValueOrDefault((session, turnId, step));

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var (agent, session, turnId, step) = (Property(AgentGrain.AgentProperty), Property(AgentGrain.SessionProperty),
            Property(AgentGrain.TurnProperty), Property(AgentGrain.StepProperty));
        var attempt = _attempts.AddOrUpdate((session, turnId, step), 1, static (_, attempts) => attempts + 1);
        var call = new ModelCall(agent, session, turnId, step, attempt, [.. messages]);
        _calls.Enqueue(call);
        RejectInvalidHistory(call.Messages);
        var reply = _scripts.TryGetValue(agent, out var script) ? script(call) : throw new InvalidOperationException($"No script for {agent}.");
        for (var index = 0; index <= reply.Fragments.Count; index++)
        {
            if (_holds.TryGetValue((session, turnId, step, attempt, index), out var hold))
            {
                await hold.WaitAsync(cancellationToken);
            }

            if (index == reply.Fragments.Count)
            {
                break;
            }

            if (reply.FragmentDelay > TimeSpan.Zero)
            {
                await Task.Delay(reply.FragmentDelay, cancellationToken);
            }
            else
            {
                // Without a pause the stream would complete synchronously, and readers would see nothing until it ended.
                await Task.Yield();
            }

            yield return new ChatResponseUpdate(ChatRole.Assistant, reply.Fragments[index]);
        }

        if (reply.ToolCalls.Count > 0)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, [.. reply.ToolCalls]);
        }

        string Property(string name) => options?.AdditionalProperties?.TryGetValue(name, out var value) is true && value is string text
            ? text
            : throw new InvalidOperationException($"The model call lacks {name}.");
    }

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        GetStreamingResponseAsync(messages, options, cancellationToken).ToChatResponseAsync(cancellationToken);

    /// <summary>
    /// Rejects a conversation as model providers do, with a 400: every tool call needs its result, in the tool messages which
    /// follow the assistant message that made it, before any other message.
    /// </summary>
    private static void RejectInvalidHistory(IReadOnlyList<ChatMessage> messages)
    {
        HashSet<string> pending = new(StringComparer.Ordinal);
        foreach (var message in messages)
        {
            if (message.Role == ChatRole.Tool)
            {
                foreach (var result in message.Contents.OfType<FunctionResultContent>())
                {
                    if (!pending.Remove(result.CallId))
                    {
                        throw new InvalidOperationException($"Invalid conversation: a result for call {result.CallId}, which isn't pending.");
                    }
                }

                continue;
            }

            if (pending.Count > 0)
            {
                throw new InvalidOperationException($"Invalid conversation: tool calls without results: {string.Join(", ", pending)}.");
            }

            foreach (var call in message.Contents.OfType<FunctionCallContent>())
            {
                pending.Add(call.CallId);
            }
        }

        if (pending.Count > 0)
        {
            throw new InvalidOperationException($"Invalid conversation: tool calls without results: {string.Join(", ", pending)}.");
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}
