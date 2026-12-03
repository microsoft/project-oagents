namespace Oagents;

/// <summary>
/// Thrown by a handler for an event it can never handle, such as one that fails validation: the runtime dead-letters the
/// event at once, rather than retrying it.
/// </summary>
/// <remarks>
/// Any other exception from a handler is retried, after a delay, as the agent's retry policy says, and the event is
/// dead-lettered once its attempts run out. Either way, the agent goes on with its other events meanwhile.
/// </remarks>
public sealed class PermanentFailureException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="PermanentFailureException"/> class.</summary>
    public PermanentFailureException()
    {
    }

    /// <summary>Initializes a new instance of the <see cref="PermanentFailureException"/> class with a message.</summary>
    /// <param name="message">Why the event can never be handled: the dead letter's reason.</param>
    public PermanentFailureException(string? message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="PermanentFailureException"/> class with a message and a cause.</summary>
    /// <param name="message">Why the event can never be handled: the dead letter's reason.</param>
    /// <param name="innerException">The exception that shows it can't.</param>
    public PermanentFailureException(string? message, Exception? innerException)
        : base(message, innerException)
    {
    }
}
