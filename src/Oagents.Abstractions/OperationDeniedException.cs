namespace Oagents;

/// <summary>
/// Thrown where a publish, a send, an ask or a subscription is denied: by an interceptor, or a policy whose rule doesn't
/// hold, or can't be evaluated on what it reads, since policies fail closed.
/// </summary>
/// <remarks>
/// <para>
/// Nothing of the denied operation took place. An agent's handler can catch it and go on: its other events and state
/// changes commit as ever. A denial that escapes the handler dead-letters the event that it handles at once, without
/// retrying it, since retrying meets the same policy; a redrive handles the event again, once the policy allows it.
/// </para>
/// <para>
/// An event or a request that an agent receives can be denied too, before its handler: the event is dead-lettered, with
/// the denial as its reason, and the request fails with <see cref="AgentRequestFailure.Denied"/>.
/// </para>
/// </remarks>
public sealed class OperationDeniedException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="OperationDeniedException"/> class.</summary>
    public OperationDeniedException()
    {
    }

    /// <summary>Initializes a new instance of the <see cref="OperationDeniedException"/> class with a message.</summary>
    /// <param name="message">Why the operation is denied.</param>
    public OperationDeniedException(string? message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="OperationDeniedException"/> class with a message and a cause.</summary>
    /// <param name="message">Why the operation is denied.</param>
    /// <param name="innerException">The exception that shows why.</param>
    public OperationDeniedException(string? message, Exception? innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="OperationDeniedException"/> class for what denied it.</summary>
    /// <param name="message">Why the operation is denied.</param>
    /// <param name="deniedBy">What denied it: a policy's name, or an interceptor's type.</param>
    public OperationDeniedException(string message, string deniedBy)
        : base(message)
    {
        DeniedBy = deniedBy;
    }

    /// <summary>Gets what denied the operation: a policy's name, or an interceptor's type; null when it isn't known.</summary>
    public string? DeniedBy { get; }
}
