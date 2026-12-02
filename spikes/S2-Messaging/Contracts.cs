namespace Spikes.Messaging;

/// <summary>What a subscriber does with an event.</summary>
[GenerateSerializer, Alias("oagents.spike.s2.event-behavior")]
public enum EventBehavior
{
    Normal,

    /// <summary>The handler rejects the event: durable messaging dead-letters it at once.</summary>
    Reject,

    /// <summary>The handler throws on every attempt.</summary>
    Throw,
}

/// <summary>An event published to a topic.</summary>
/// <param name="PublishedAt">A <see cref="System.Diagnostics.Stopwatch"/> timestamp. The silos of an in-process cluster share the clock.</param>
[GenerateSerializer, Immutable, Alias("oagents.spike.s2.topic-event.v1")]
public sealed record TopicEvent(
    [property: Id(0)] string Publisher,
    [property: Id(1)] long Sequence,
    [property: Id(2)] long PublishedAt,
    [property: Id(3)] byte[] Payload,
    [property: Id(4)] EventBehavior Behavior = EventBehavior.Normal)
{
    public string Id => $"{Publisher}/{Sequence}";
}

/// <summary>What a publisher publishes in one call.</summary>
[GenerateSerializer, Immutable, Alias("oagents.spike.s2.publish-plan.v1")]
public sealed record PublishPlan([property: Id(0)] string Topic, [property: Id(1)] int Count, [property: Id(2)] int PayloadBytes = 256)
{
    /// <summary>The durable transport's targets: what the routing table would resolve the topic to.</summary>
    [Id(3)]
    public string[] Subscribers { get; init; } = [];

    /// <summary>Per publisher and subscriber sequence numbers in a header, for ordered topics (durable transport).</summary>
    [Id(4)]
    public bool Ordered { get; init; }

    /// <summary>The pause between events; zero publishes a burst.</summary>
    [Id(5)]
    public TimeSpan Interval { get; init; }

    /// <summary>Sequence numbers (per publisher) of events whose handlers reject them.</summary>
    [Id(6)]
    public long[] Reject { get; init; } = [];

    /// <summary>Sequence numbers (per publisher) of events whose handlers throw.</summary>
    [Id(7)]
    public long[] Throw { get; init; } = [];

    public EventBehavior BehaviorOf(long sequence) =>
        Reject.Contains(sequence) ? EventBehavior.Reject : Throw.Contains(sequence) ? EventBehavior.Throw : EventBehavior.Normal;
}

[GenerateSerializer, Immutable, Alias("oagents.spike.s2.dead-letter.v1")]
public sealed record DeadLetter([property: Id(0)] string MessageId, [property: Id(1)] string Reason, [property: Id(2)] int Attempts);

/// <summary>A subscriber's committed view: the journaled effects, not the attempts.</summary>
[GenerateSerializer, Immutable, Alias("oagents.spike.s2.subscriber-snapshot.v1")]
public sealed record SubscriberSnapshot(
    [property: Id(0)] string Silo,
    [property: Id(1)] Dictionary<string, int> Applied,
    [property: Id(2)] DeadLetter[] DeadLetters,
    [property: Id(3)] int Held);

/// <summary>Publishes through its durable outbox, one message per subscriber.</summary>
[Alias("oagents.spike.s2.durable-publisher")]
public interface IDurablePublisher : IGrainWithStringKey
{
    [Alias("publish")]
    Task PublishAsync(PublishPlan plan);

    [Alias("ping")]
    Task<string> PingAsync();
}

/// <summary>Receives through its durable inbox.</summary>
[Alias("oagents.spike.s2.durable-subscriber")]
public interface IDurableSubscriber : IGrainWithStringKey
{
    [Alias("snapshot")]
    Task<SubscriberSnapshot> GetSnapshotAsync();
}

/// <summary>Publishes to a NATS JetStream topic stream.</summary>
[Alias("oagents.spike.s2.stream-publisher")]
public interface IStreamPublisher : IGrainWithStringKey
{
    [Alias("publish")]
    Task PublishAsync(PublishPlan plan);

    [Alias("ping")]
    Task<string> PingAsync();
}

/// <summary>Subscribes explicitly to a topic stream.</summary>
[Alias("oagents.spike.s2.stream-subscriber")]
public interface IStreamSubscriber : IGrainWithStringKey
{
    /// <param name="deduplicate">Journal the IDs of applied events and skip redeliveries: one journal write per event.</param>
    [Alias("subscribe")]
    Task SubscribeAsync(string topic, bool deduplicate);

    [Alias("snapshot")]
    Task<SubscriberSnapshot> GetSnapshotAsync();
}
