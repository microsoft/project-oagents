using Oagents;

namespace Oagents.Chaos.Agents;

/// <summary>The chaos test's agent types.</summary>
public static class ChaosAgents
{
    /// <summary>Numbers events and sends each to every sink of its run, and publishes it on its own topic.</summary>
    public const string Source = "chaos-source";

    /// <summary>Tallies the events that the sources of its run send it.</summary>
    public const string Sink = "chaos-sink";

    /// <summary>Tallies the events of one source's topic: the ledger whose key is the source's.</summary>
    public const string Ledger = "chaos-ledger";
}

/// <summary>The chaos test's event and request types.</summary>
public static class ChaosEventTypes
{
    public const string AdvanceRequested = "io.oagents.chaos.advance.requested.v1";

    public const string Ticked = "io.oagents.chaos.ticked.v1";

    public const string ProgressRequested = "io.oagents.chaos.progress.requested.v1";

    public const string TalliesRequested = "io.oagents.chaos.tallies.requested.v1";
}

/// <summary>
/// Asks a source to number events up to <see cref="UpTo"/>. Asking for a number it reached adds no events, so the source
/// also tallies the requests it handles, by the driver's numbers for them: a request handled twice, or never, shows there,
/// though the events that a later request numbers would hide it.
/// </summary>
/// <param name="Request">The driver's number for the request, from 1 for each source.</param>
/// <param name="UpTo">The sequence number to reach.</param>
/// <param name="Sinks">The keys of the run's sinks, which every event goes to; each request of a run names the same.</param>
/// <param name="DataBytes">The size of each event's data.</param>
[EventType(ChaosEventTypes.AdvanceRequested)]
public sealed record AdvanceRequested(long Request, long UpTo, IReadOnlyList<string> Sinks, int DataBytes);

/// <summary>A source's numbered event.</summary>
/// <param name="Source">The source's key.</param>
/// <param name="Sequence">The event's number, from 1, in the source's sequence.</param>
/// <param name="SentAt">When the source's turn staged it. The pods of a kind cluster share their host's clock.</param>
/// <param name="Data">Filler, so that each event carries what a small agent event does.</param>
[EventType(ChaosEventTypes.Ticked)]
public sealed record Ticked(string Source, long Sequence, DateTimeOffset SentAt, string Data);

/// <summary>Asks a source how far it numbered its events.</summary>
[EventType(ChaosEventTypes.ProgressRequested)]
public sealed record ProgressRequested;

/// <summary>A source's sequence number and its tally of the requests it handled, as its state has them, and the pod which answered.</summary>
public sealed record SourceProgress(long Sequence, Tally Requests, string Pod);

/// <summary>Asks a sink or a ledger for its tallies.</summary>
[EventType(ChaosEventTypes.TalliesRequested)]
public sealed record TalliesRequested;

/// <summary>A sink's or a ledger's tallies, by source, and the pod which answered.</summary>
public sealed record Tallies(string Pod, IReadOnlyDictionary<string, Tally> BySource);

/// <summary>
/// What an agent applied of one source's events. It's state, changed by the turn that handles each event, so it commits
/// with the event's delivery: it counts each event once, whichever attempt or activation handled it. A source numbers its
/// events from 1, so n events, each applied once, count n, sum to n(n+1)/2, and their squares to n(n+1)(2n+1)/6: an event
/// missing lowers the count, one applied twice raises it, and both at once change the sums.
/// </summary>
/// <param name="Count">The events applied.</param>
/// <param name="Sum">The sum of their sequence numbers.</param>
/// <param name="SumOfSquares">The sum of their sequence numbers' squares.</param>
/// <param name="MaxLatencyMilliseconds">The longest any took from being sent to being applied.</param>
/// <param name="Late">The events applied more than <see cref="LateAfterMilliseconds"/> after they were sent.</param>
public sealed record Tally(long Count, long Sum, long SumOfSquares, double MaxLatencyMilliseconds, long Late)
{
    /// <summary>An event applied later than this after it was sent counts as <see cref="Late"/>.</summary>
    public const double LateAfterMilliseconds = 1_000;

    public static Tally Empty { get; } = new(0, 0, 0, 0, 0);

    /// <summary>The tally of events 1 to <paramref name="events"/>, each applied once.</summary>
    public static (long Count, long Sum, long SumOfSquares) Expected(long events) =>
        (events, events * (events + 1) / 2, events * (events + 1) * (2 * events + 1) / 6);

    /// <summary>Whether the tally is of events 1 to <paramref name="events"/>, each applied once.</summary>
    public bool IsExactly(long events) => (Count, Sum, SumOfSquares) == Expected(events);

    public Tally Add(long sequence, double latencyMilliseconds) => new(
        Count + 1,
        Sum + sequence,
        SumOfSquares + (sequence * sequence),
        Math.Max(MaxLatencyMilliseconds, latencyMilliseconds),
        Late + (latencyMilliseconds > LateAfterMilliseconds ? 1 : 0));
}
