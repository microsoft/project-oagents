namespace Oagents;

/// <summary>
/// How agents keep the events of ordered topics in order: how long an agent waits for a missing event, and how many later
/// ones it holds meanwhile (ADR-0015).
/// </summary>
/// <remarks>
/// <para>
/// An agent sending an event of an ordered topic to another agent numbers it in its sequence for that receiver. The receiver
/// handles each sender's numbered events in that order, whatever order they arrive in: it holds an event that arrives early
/// until the ones before it are handled, or dead-lettered once their attempts run out.
/// </para>
/// <para>
/// When an event doesn't arrive, as when its sender's outbox gave up on it, the receiver waits <see cref="GapTimeout"/>,
/// from when it first held a later one, then gives up on it: it records its number as a dead letter of the kind
/// <see cref="DeadLetterKind.Missing"/>, and goes on with the events it holds. If the event arrives after all, it's
/// dead-lettered as late, to redrive, which handles it out of order. An agent holds at most <see cref="MaxHeldEvents"/>
/// events: beyond that, it turns away early events, whose senders retry them later, as when an inbox is full.
/// </para>
/// </remarks>
public sealed record OrderingPolicy
{
    private readonly TimeSpan _gapTimeout = TimeSpan.FromMinutes(5);
    private readonly int _maxHeldEvents = 1000;

    /// <summary>Gets the default policy: a gap times out after 5 minutes, and an agent holds 1,000 events at most.</summary>
    public static OrderingPolicy Default { get; } = new();

    /// <summary>
    /// Gets how long an agent waits for a missing event before it gives up on it: at least 1 second, and 5 minutes by default,
    /// so that a sender's outbox can retry it a few times, a minute apart at most.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is less than <see cref="RetryPolicy.ShortestDelay"/>.</exception>
    public TimeSpan GapTimeout
    {
        get => _gapTimeout;
        init => _gapTimeout = value >= RetryPolicy.ShortestDelay
            ? value
            : throw new ArgumentOutOfRangeException(nameof(GapTimeout), value, "A gap times out after a second at least, as every scheduled delivery waits.");
    }

    /// <summary>Gets how many early events an agent holds at most, for all its senders: at least 1, and 1,000 by default.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is less than 1.</exception>
    public int MaxHeldEvents
    {
        get => _maxHeldEvents;
        init => _maxHeldEvents = value >= 1 ? value : throw new ArgumentOutOfRangeException(nameof(MaxHeldEvents), value, "An agent holds one event at least.");
    }
}
