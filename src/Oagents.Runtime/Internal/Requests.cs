using System.Text.Json;
using Orleans.Concurrency;

namespace Oagents.Runtime;

/// <summary>An agent's requests, through the grain extension that every agent installs.</summary>
[Alias("oagents.requests")]
internal interface IAgentRequestsExtension : IGrainExtension
{
    /// <summary>
    /// Has the agent answer a request, an event in the CloudEvents protobuf format. It interleaves with whatever the agent
    /// runs, so that a request waiting for the agent's turn holds up none of its other calls, such as its deliveries.
    /// </summary>
    [Alias("ask"), AlwaysInterleave]
    Task<AgentAnswer> AskAsync(byte[] request, CancellationToken cancellationToken);
}

/// <summary>How an agent answered a request: with a response, or why without one, as <see cref="AgentRequestFailure"/> says.</summary>
internal enum AgentAnswerKind
{
    Answered = 0,
    NoHandler = 1,
    Unreadable = 2,
    Failed = 3,
    Unavailable = 4,
    Denied = 5,
}

/// <summary>An agent's answer on the wire: its response as JSON, or why it has none.</summary>
[GenerateSerializer, Immutable, Alias("oagents.answer.v1")]
internal sealed record AgentAnswer(
    [property: Id(0)] AgentAnswerKind Kind,
    [property: Id(1)] byte[]? Response,
    [property: Id(2)] string? Reason)
{
    public static AgentAnswer Of(byte[] response) => new(AgentAnswerKind.Answered, response, Reason: null);

    public static AgentAnswer Not(AgentAnswerKind kind, string reason) => new(kind, Response: null, reason);
}

/// <summary>An agent's activation answers its requests through this.</summary>
internal sealed class AgentRequestsExtension(AgentContext agent) : IAgentRequestsExtension
{
    public Task<AgentAnswer> AskAsync(byte[] request, CancellationToken cancellationToken) => agent.AnswerAsync(request, cancellationToken);
}

/// <summary>A request that an agent answers: what its handler knows, and the asks it makes, caused by the request.</summary>
internal sealed class AgentRequest(AgentContext agent, AgentEvent envelope, CancellationToken deadline) : AgentRequestContext
{
    public override AgentId Agent => agent.Id;

    public override AgentId? Caller => AgentId.TryParseSource(envelope.Source, out _, out var caller) ? caller : null;

    public override AgentEvent Request => envelope;

    public override CancellationToken CancellationToken => deadline;

    public override ValueTask<TResponse> AskAsync<TRequest, TResponse>(AgentId target, TRequest request, CancellationToken cancellationToken = default) =>
        agent.AskAsync<TRequest, TResponse>(target, request, envelope, deadline, cancellationToken);
}

/// <summary>Asks agents, from agents and clients alike.</summary>
internal static class Asks
{
    /// <summary>Asks an agent, once, and reads its answer.</summary>
    /// <exception cref="AgentRequestException">The agent couldn't answer, or its response doesn't read.</exception>
    public static async ValueTask<TResponse> AskAsync<TRequest, TResponse>(
        IGrainFactory grains,
        AgentRuntime runtime,
        AgentId target,
        AgentEvent request,
        RequestType<TRequest, TResponse> requestType,
        CancellationToken cancellationToken)
        where TRequest : notnull
    {
        var extension = grains.GetGrain<IAgentRequestsExtension>(runtime.Resolver.GetGrainId(target));
        var answer = await extension.AskAsync(AgentEventProtobufFormat.Serialize(request), cancellationToken);
        if (answer.Kind != AgentAnswerKind.Answered)
        {
            throw new AgentRequestException(target, requestType.Name, FailureOf(answer.Kind), answer.Reason ?? $"Agent '{target}' couldn't answer request '{request.Id}': {answer.Kind}.");
        }

        // A response doesn't read when its JSON doesn't, or when its type's own checks reject it.
        try
        {
            return requestType.Read(answer.Response ?? throw new JsonException("The answer has no response."));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw new AgentRequestException(
                target,
                requestType.Name,
                AgentRequestFailure.Unreadable,
                $"Agent '{target}' answered request '{request.Id}' of type '{requestType.Name}' with a response that isn't a {typeof(TResponse).Name}: {exception.Message}",
                exception);
        }
    }

    private static AgentRequestFailure FailureOf(AgentAnswerKind kind) => kind switch
    {
        AgentAnswerKind.NoHandler => AgentRequestFailure.NoHandler,
        AgentAnswerKind.Unreadable => AgentRequestFailure.Unreadable,
        AgentAnswerKind.Unavailable => AgentRequestFailure.Unavailable,
        AgentAnswerKind.Denied => AgentRequestFailure.Denied,
        _ => AgentRequestFailure.Failed,
    };
}
