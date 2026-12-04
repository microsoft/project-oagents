namespace Oagents.Streams.Nats;

/// <summary>How Oagents' stream transport uses NATS JetStream.</summary>
public sealed class NatsStreamOptions
{
    /// <summary>Gets or sets the NATS server's URL: <c>nats://localhost:4222</c> by default.</summary>
    public string Url { get; set; } = "nats://localhost:4222";

    /// <summary>
    /// Gets or sets whether the silos and clients create the cluster's stream and its quarantine, and the silos the dispatch
    /// consumer, when they're missing, as they do unless set: the silos when they start, and whichever publishes first. They never
    /// change ones that exist, so whatever manages them, such as NACK in Kubernetes, owns their settings; and with this off, they
    /// only use them.
    /// </summary>
    public bool Provision { get; set; } = true;

    /// <summary>
    /// Gets or sets how long the streams that Oagents creates keep an event: 7 days unless set. An event that no silo has
    /// dispatched by then, as when the silos are down that long, is lost.
    /// </summary>
    public TimeSpan MaxAge { get; set; } = TimeSpan.FromDays(7);

    /// <summary>
    /// Gets or sets how many copies of each event the streams that Oagents creates keep, on as many NATS servers: 1 unless set;
    /// 3, say, for a stream that outlives a server.
    /// </summary>
    public int Replicas { get; set; } = 1;

    /// <summary>
    /// Gets or sets for how long the streams that Oagents creates recognize an event published again, by its identity, and keep
    /// it once: 2 minutes unless set.
    /// </summary>
    public TimeSpan DuplicateWindow { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Gets or sets how long the stream waits for a silo to hand an event to a dispatcher, before it delivers the event again, as
    /// when the silo went away: 30 seconds unless set, for the dispatch consumer that the silos create.
    /// </summary>
    public TimeSpan AckWait { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets or sets how many events the cluster's silos hold at once, in all, before they've handed them to dispatchers: 1,000
    /// unless set, for the dispatch consumer that the silos create.
    /// </summary>
    public int MaxAckPending { get; set; } = 1_000;

    /// <summary>Gets or sets how many events each silo hands to dispatchers at once: 32 unless set.</summary>
    public int Concurrency { get; set; } = 32;
}
