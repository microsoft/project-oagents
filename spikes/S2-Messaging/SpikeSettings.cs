using System.Collections.Immutable;

namespace Spikes.Messaging;

/// <summary>Settings that every silo shares; tests change them between runs.</summary>
public sealed class SpikeSettings
{
    /// <summary>The NATS stream provider's name, unique per cluster: JetStream rejects streams whose subjects overlap.</summary>
    public required string StreamProvider { get; init; }

    /// <summary>How long a handler works on an event before it applies it, to simulate a slow subscriber.</summary>
    public TimeSpan HandlerDelay { get; set; }

    /// <summary>Subscribers whose handlers take <see cref="HandlerDelay"/>; empty means every subscriber.</summary>
    public ImmutableHashSet<string> SlowSubscribers { get; set; } = [];

    /// <summary>Handlers wait for this before they start, so a test can let deliveries pile up in an inbox.</summary>
    public Task HandlersMayStart { get; set; } = Task.CompletedTask;

    /// <summary>
    /// Catch handler exceptions, as an Oagents dispatcher would: complete the delivery and send a copy to the subscriber
    /// itself for later, in one journal write, and dead-letter the event alone after <see cref="MaxAttempts"/> attempts.
    /// Otherwise the exception escapes to the inbox.
    /// </summary>
    public bool ContainHandlerFailures { get; set; }

    public int MaxAttempts { get; set; } = 3;

    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromMilliseconds(100);

    public TimeSpan DelayFor(string subscriber) =>
        SlowSubscribers.Count == 0 || SlowSubscribers.Contains(subscriber) ? HandlerDelay : TimeSpan.Zero;
}
