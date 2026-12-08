namespace Oagents;

/// <summary>Why an agent couldn't answer a request.</summary>
public enum AgentRequestFailure
{
    /// <summary>The agent has no handler for the request's type: it implements no <see cref="IHandleRequest{TRequest, TResponse}"/> for it.</summary>
    NoHandler,

    /// <summary>
    /// The agent couldn't read the request: its payload isn't its type's JSON, or its type isn't a request type where the
    /// agent runs. Or the asker couldn't read the agent's response, which isn't the response type's JSON.
    /// </summary>
    Unreadable,

    /// <summary>The agent's handler threw, or tried to change the agent's state or stage events, which only event handlers do.</summary>
    Failed,

    /// <summary>
    /// The agent couldn't take the request up, or answer it in time: its activation is stopping, restarting, or failed and
    /// is recovering; or its handlers didn't give it a turn in time, or too many requests wait for one; or its handler didn't
    /// answer before the request's deadline. Ask again later.
    /// </summary>
    Unavailable,

    /// <summary>
    /// An interceptor or a policy where the agent runs denied the request before its handler: asking again meets the same
    /// policy, so an agent's handler that lets this escape dead-letters its event at once. A denial where the asker runs throws
    /// <see cref="OperationDeniedException"/> instead.
    /// </summary>
    Denied,
}

/// <summary>
/// Thrown when an agent couldn't answer a request: it has no handler for it, couldn't read it, its handler failed, it
/// couldn't take the request up in time, or its interceptors or policies denied it.
/// </summary>
/// <remarks>
/// A request is answered at most once and isn't retried, so the asker decides whether to ask again, as
/// <see cref="Failure"/> suggests. Cancellation throws <see cref="OperationCanceledException"/> instead, and a call that
/// gets no answer at all, as when the agent's silo goes away, throws as Orleans does, such as <see cref="TimeoutException"/>.
/// </remarks>
public sealed class AgentRequestException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="AgentRequestException"/> class.</summary>
    public AgentRequestException()
    {
    }

    /// <summary>Initializes a new instance of the <see cref="AgentRequestException"/> class with a message.</summary>
    /// <param name="message">Why the agent couldn't answer.</param>
    public AgentRequestException(string? message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="AgentRequestException"/> class with a message and a cause.</summary>
    /// <param name="message">Why the agent couldn't answer.</param>
    /// <param name="innerException">The exception that shows why.</param>
    public AgentRequestException(string? message, Exception? innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="AgentRequestException"/> class for an agent's answer.</summary>
    /// <param name="agent">The agent that was asked.</param>
    /// <param name="requestType">The request's event type name.</param>
    /// <param name="failure">Why the agent couldn't answer.</param>
    /// <param name="message">Why, in words.</param>
    /// <param name="innerException">The exception that shows why, if any.</param>
    public AgentRequestException(AgentId agent, string requestType, AgentRequestFailure failure, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Agent = agent;
        RequestType = requestType;
        Failure = failure;
    }

    /// <summary>Gets the agent that was asked.</summary>
    public AgentId Agent { get; }

    /// <summary>Gets the request's event type name.</summary>
    public string? RequestType { get; }

    /// <summary>Gets why the agent couldn't answer.</summary>
    public AgentRequestFailure Failure { get; } = AgentRequestFailure.Failed;
}
