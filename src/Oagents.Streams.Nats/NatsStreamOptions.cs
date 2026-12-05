namespace Oagents.Streams.Nats;

/// <summary>
/// How Oagents' stream transport and journal tap use NATS JetStream, and its ephemeral transport core NATS: one set of options,
/// which <c>AddNatsStreams</c>, <c>AddNatsJournalTap</c> and <c>AddNatsEphemeralTopics</c> all configure.
/// </summary>
public sealed class NatsStreamOptions
{
    /// <summary>Gets or sets the NATS server's URL: <c>nats://localhost:4222</c> by default.</summary>
    public string Url { get; set; } = "nats://localhost:4222";

    /// <summary>
    /// Gets or sets whether the silos and clients create the cluster's stream and its quarantine, the silos the dispatch consumer,
    /// and the silos with a journal tap its stream, when they're missing, as they do unless set: the silos when they start, and
    /// whichever publishes first. They never change ones that exist, so whatever manages them, such as NACK in Kubernetes, owns
    /// their settings; and with this off, they only use them.
    /// </summary>
    public bool Provision { get; set; } = true;

    /// <summary>
    /// Gets or sets how long the cluster's stream and its quarantine, when Oagents creates them, keep an event: 7 days unless set;
    /// the journal tap's is <see cref="JournalTapMaxAge"/>. An event that no silo has dispatched by then, as when the silos are
    /// down that long, is lost.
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

    /// <summary>
    /// Gets or sets how many of the stream's events each silo hands to dispatchers at once, and how many ephemeral topics' events
    /// it delivers to subscribers' inboxes at once: 32 unless set.
    /// </summary>
    public int Concurrency { get; set; } = 32;

    /// <summary>
    /// Gets or sets how long a publish waits for NATS to take a message before it fails, for its caller, such as an outbox, to
    /// try again later: 10 seconds unless set, and a day at most. On silos, it's shorter than Orleans' response timeout,
    /// <c>SiloMessagingOptions.ResponseTimeout</c>, within which an outbox expects a publisher's answer. While the connection
    /// to NATS is lost, a publish fails at once.
    /// </summary>
    public TimeSpan PublishTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Gets or sets how long the journal tap's stream, when Oagents creates it, keeps an event: 30 days unless set. Readers
    /// that fall further behind miss the events that it no longer has.
    /// </summary>
    public TimeSpan JournalTapMaxAge { get; set; } = TimeSpan.FromDays(30);
}
