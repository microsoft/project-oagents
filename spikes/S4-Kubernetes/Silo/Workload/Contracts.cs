using Orleans.Concurrency;

namespace Spikes.Kubernetes.Workload;

public static class Subjects
{
    public const string FanOutEvent = "s4/fan-out-event";
}

/// <summary>An event a publisher fans out to its subscribers.</summary>
/// <param name="PublishedAt">When it was published, in UTC ticks. The pods of a kind cluster share their host's clock.</param>
[GenerateSerializer, Immutable, Alias("oagents.spike.s4.fan-out-event.v1")]
public sealed record FanOutEvent(
    [property: Id(0)] string Publisher,
    [property: Id(1)] long Sequence,
    [property: Id(2)] long PublishedAt,
    [property: Id(3)] byte[] Payload)
{
    /// <summary>How long the subscriber's handler waits before it applies the event, as an agent waits for a model.</summary>
    [Id(4)]
    public int WorkMilliseconds { get; init; }
}

/// <summary>What a publisher publishes in one call: events until its sequence reaches <see cref="UpTo"/>.</summary>
[GenerateSerializer, Immutable, Alias("oagents.spike.s4.publish-plan.v1")]
public sealed record PublishPlan
{
    /// <summary>Every event goes to each of these subscribers; a publisher's calls must name the same ones.</summary>
    [Id(0)]
    public string[] Subscribers { get; init; } = [];

    [Id(1)]
    public long UpTo { get; init; }

    /// <summary>The pause after each event; zero publishes a burst.</summary>
    [Id(2)]
    public int IntervalMilliseconds { get; init; }

    [Id(3)]
    public int PayloadBytes { get; init; } = 256;

    [Id(4)]
    public int WorkMilliseconds { get; init; }
}

[GenerateSerializer, Immutable, Alias("oagents.spike.s4.publish-progress.v1")]
public sealed record PublishProgress([property: Id(0)] long Sequence, [property: Id(1)] string Pod);

/// <summary>
/// What a subscriber applied from one publisher, journaled with each application: each event counts once, whichever
/// activation applied it. Events are numbered from 1, so <c>n</c> events applied once each sum to <c>n(n+1)/2</c>.
/// </summary>
[GenerateSerializer, Immutable, Alias("oagents.spike.s4.pair-stats.v1")]
public sealed record PairStats(
    [property: Id(0)] long Count,
    [property: Id(1)] long Sum,
    [property: Id(2)] double MaxLatencyMs,
    [property: Id(3)] long Late)
{
    /// <summary>An event applied later than this after it was published counts as <see cref="Late"/>.</summary>
    public const double LateAfterMs = 1_000;

    public static PairStats Empty { get; } = new(0, 0, 0, 0);

    public PairStats Add(long sequence, double latencyMs) =>
        new(Count + 1, Sum + sequence, Math.Max(MaxLatencyMs, latencyMs), Late + (latencyMs > LateAfterMs ? 1 : 0));
}

/// <param name="Pod">The pod which hosts the subscriber's activation.</param>
/// <param name="Pairs">The journaled tallies, by publisher.</param>
/// <param name="Latencies">
/// This activation's delivery latencies in milliseconds since its measurements were reset: kept in memory, so complete
/// only if the activation never moved.
/// </param>
/// <param name="FirstPublishedAt">When the earliest event those latencies measure was published, in UTC ticks.</param>
/// <param name="LastAppliedAt">When this activation last applied an event, in UTC ticks.</param>
[GenerateSerializer, Immutable, Alias("oagents.spike.s4.subscriber-stats.v1")]
public sealed record SubscriberStats(
    [property: Id(0)] string Pod,
    [property: Id(1)] Dictionary<string, PairStats> Pairs,
    [property: Id(2)] double[] Latencies,
    [property: Id(3)] long FirstPublishedAt,
    [property: Id(4)] long LastAppliedAt);

/// <summary>Publishes through its durable outbox, one message per subscriber and event, one journal write per event.</summary>
[Alias("oagents.spike.s4.publisher")]
public interface IPublisherGrain : IGrainWithStringKey
{
    /// <summary>
    /// Publishes until the journaled sequence reaches <see cref="PublishPlan.UpTo"/>. Each event and its sequence number
    /// commit in one write, so a call that fails can be repeated: it publishes only the events that are missing.
    /// </summary>
    [Alias("publish-up-to")]
    Task<PublishProgress> PublishUpToAsync(PublishPlan plan);
}

/// <summary>Applies fan-out events from its durable inbox.</summary>
[Alias("oagents.spike.s4.subscriber")]
public interface ISubscriberGrain : IGrainWithStringKey
{
    [Alias("stats"), AlwaysInterleave]
    Task<SubscriberStats> GetStatsAsync();

    /// <summary>Forgets the in-memory measurements, such as after a warm-up; the journaled tallies stay.</summary>
    [Alias("reset-measurements"), AlwaysInterleave]
    Task ResetMeasurementsAsync();
}
