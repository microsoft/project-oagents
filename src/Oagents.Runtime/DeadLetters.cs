namespace Oagents;

/// <summary>Which side of an event's delivery gave up on it.</summary>
public enum DeadLetterKind
{
    /// <summary>
    /// The agent couldn't handle the event: its handler threw at every attempt its retry policy allows, or threw a
    /// <see cref="PermanentFailureException"/>, or the agent has no handler for it, or its payload doesn't read.
    /// </summary>
    Unhandled = 0,

    /// <summary>The agent couldn't deliver an event it sent to its receiver, before the outbox's retry timeout.</summary>
    Undelivered = 1,
}

/// <summary>An event that the runtime gave up on, which an agent keeps with the reason, to redrive or discard.</summary>
public sealed record DeadLetter
{
    /// <summary>Gets what identifies the dead letter within its agent.</summary>
    public required string Id { get; init; }

    /// <summary>Gets which side of the delivery gave up.</summary>
    public required DeadLetterKind Kind { get; init; }

    /// <summary>Gets the agent that keeps the dead letter: the one that couldn't handle the event, or couldn't deliver it.</summary>
    public required AgentId Agent { get; init; }

    /// <summary>
    /// Gets the agent that an <see cref="DeadLetterKind.Undelivered"/> event was for, or <see langword="null"/> for an
    /// unhandled event, or one whose receiver isn't an agent.
    /// </summary>
    public AgentId? Receiver { get; init; }

    /// <summary>Gets the event, or <see langword="null"/> if the message that carried it isn't an event that reads.</summary>
    public AgentEvent? Event { get; init; }

    /// <summary>Gets why the runtime gave up.</summary>
    public required string Reason { get; init; }

    /// <summary>Gets how many attempts the runtime made: at handling an unhandled event, or at delivering an undelivered one.</summary>
    public int Attempts { get; init; }

    /// <summary>Gets when the runtime gave up.</summary>
    public DateTimeOffset DeadLetteredAt { get; init; }
}

/// <summary>Finds, redrives and discards the events that agents gave up on.</summary>
/// <remarks>
/// <para>
/// Each agent keeps its own dead letters, in its journal: those of the events it couldn't handle, and of the events it
/// couldn't deliver. Durable messaging keeps them for 30 days, and at most 1,000 of each kind, by default; the
/// <c>oagents.events.handled</c> metric counts them as they come, with the outcome <c>dead_lettered</c>.
/// </para>
/// <para>
/// Redriving an unhandled event hands it to the agent again, at once and from its first attempt. Redriving an undelivered one
/// sends it again, as the same message, so a receiver that did get it before handles it once. Each takes the dead letter
/// away, in the same journal write.
/// </para>
/// </remarks>
public interface IDeadLetters
{
    /// <summary>Gets an agent's dead letters.</summary>
    /// <param name="agent">The agent.</param>
    /// <param name="cancellationToken">Stops the wait for the agent's answer.</param>
    /// <returns>The dead letters: unhandled events, then undelivered ones, oldest first.</returns>
    ValueTask<IReadOnlyList<DeadLetter>> GetAsync(AgentId agent, CancellationToken cancellationToken = default);

    /// <summary>Redrives one of an agent's dead letters, and takes it away.</summary>
    /// <param name="agent">The agent.</param>
    /// <param name="id">The dead letter's <see cref="DeadLetter.Id"/>.</param>
    /// <param name="cancellationToken">Stops the wait for the agent's answer.</param>
    /// <returns><see langword="true"/> if the agent had the dead letter, and redrove it.</returns>
    ValueTask<bool> RedriveAsync(AgentId agent, string id, CancellationToken cancellationToken = default);

    /// <summary>Discards one of an agent's dead letters.</summary>
    /// <param name="agent">The agent.</param>
    /// <param name="id">The dead letter's <see cref="DeadLetter.Id"/>.</param>
    /// <param name="cancellationToken">Stops the wait for the agent's answer.</param>
    /// <returns><see langword="true"/> if the agent had the dead letter, and discarded it.</returns>
    ValueTask<bool> DiscardAsync(AgentId agent, string id, CancellationToken cancellationToken = default);
}
