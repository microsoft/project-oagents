using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orleans.Durable.Journaling;

namespace Oagents.Runtime;

/// <summary>
/// An event of an ephemeral topic as its transport carries it: written when it's published, so that it goes as it was then,
/// whatever becomes of the memory that its data was given in.
/// </summary>
/// <param name="EventType">The event's type.</param>
/// <param name="Payload">The event, in the transport's format.</param>
/// <param name="ContentType">The format's media type.</param>
internal sealed record EphemeralMessage(string EventType, ReadOnlyMemory<byte> Payload, string ContentType);

/// <summary>
/// Carries ephemeral topics' events, best effort: to the processes that watch them, and once to each of their subscribers'
/// inboxes. It keeps no event, and tries none again.
/// </summary>
internal interface IEphemeralTransport
{
    /// <summary>Writes an event as the transport carries it.</summary>
    EphemeralMessage Write(AgentEvent @event);

    /// <summary>Publishes an event, and returns once the transport has taken it, without waiting for anyone to have it.</summary>
    /// <exception cref="TimeoutException">The transport didn't take the event in time.</exception>
    ValueTask PublishAsync(EphemeralMessage message, CancellationToken cancellationToken);

    /// <summary>Publishes an event as <see cref="PublishAsync"/> does, and says why the transport didn't take it, if it didn't.</summary>
    /// <returns><see langword="null"/> once the transport has taken the event, or the reason that it didn't, as a metric reports it.</returns>
    ValueTask<string?> TryPublishAsync(EphemeralMessage message, CancellationToken cancellationToken);

    /// <summary>
    /// Watches the events of an ephemeral topic, or of the ephemeral topics that a prefix begins: once the task completes, the
    /// watch gets the events that its transport carries from then on, best effort.
    /// </summary>
    ValueTask<IEventWatch> WatchAsync(string eventType, CancellationToken cancellationToken);
}

/// <summary>An agent's events of ephemeral topics, which go out once the journal write of the turn that published them is durable.</summary>
internal interface IEphemeralOutbox
{
    /// <summary>Adds a turn's events, which the agent's next journal write releases.</summary>
    void Stage(IReadOnlyList<EphemeralMessage> messages);
}

/// <summary>
/// Holds an agent's events of ephemeral topics, without journaling them, until a journal write captures them, and hands them
/// to the silo's publisher once that write is durable: so the events of a turn that fails, or whose write fails, go nowhere.
/// </summary>
/// <remarks>
/// The journal's manager captures every state for each write, whether it has changes or not, calls each back once the write
/// is durable, and resets them all when a write fails. So the events staged while a write is in progress, as by a turn that
/// interleaves with it, wait for the next one; and the agent's next activation starts with none.
/// </remarks>
internal sealed class EphemeralOutbox(EphemeralPublisher publisher) : IEphemeralOutbox, IStateMachine
{
    /// <summary>The state's name, which the journal's directory lists, though it journals nothing under it.</summary>
    public const string StateName = "oagents.ephemeral";

    private readonly List<EphemeralMessage> _pending = [];
    private List<EphemeralMessage> _captured = [];

    public void Stage(IReadOnlyList<EphemeralMessage> messages) => _pending.AddRange(messages);

    public ValueTask PrepareWriteAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

    public void WritePendingEntries(JournalStreamWriter writer) => Capture();

    public void WriteSnapshot(JournalStreamWriter writer) => Capture();

    public void OnWriteCompleted()
    {
        if (_captured.Count == 0)
        {
            return;
        }

        // The journal's manager calls back under its lock: the publisher only queues the events.
        var released = _captured;
        _captured = [];
        publisher.Enqueue(released);
    }

    public void Reset(JournalStreamWriter writer)
    {
        _pending.Clear();
        _captured.Clear();
    }

    // The state journals nothing, so there's nothing to replay.
    public void ReplayEntry(Orleans.Durable.Journaling.JournalEntry entry, JournalReplayContext context)
    {
    }

    public void OnRecoveryCompleted()
    {
    }

    private void Capture()
    {
        if (_pending.Count > 0)
        {
            _captured.AddRange(_pending);
            _pending.Clear();
        }
    }
}

/// <summary>
/// Publishes the silo's agents' events of ephemeral topics, which their journal writes release, through the ephemeral
/// transport: one at a time, in the order released, from a queue that holds 10,000 events and 64 MiB at most, so that a
/// transport that's slow or away never holds up an agent, nor fills the silo's memory. What doesn't fit is dropped.
/// </summary>
internal sealed partial class EphemeralPublisher(
    IEnumerable<IEphemeralTransport> transports,
    OagentsInstruments instruments,
    ILogger<EphemeralPublisher> logger) : BackgroundService
{
    /// <summary>The most events that the queue holds.</summary>
    public const int Capacity = 10_000;

    /// <summary>The most bytes that the queue's events take.</summary>
    public const long CapacityBytes = 64L * 1024 * 1024;

    private readonly IEphemeralTransport? _transport = transports.LastOrDefault();
    private readonly Channel<EphemeralMessage> _queue = Channel.CreateUnbounded<EphemeralMessage>(new UnboundedChannelOptions { SingleReader = true });
    private int _count;
    private long _bytes;

    /// <summary>Gets or sets how many events the queue holds at most: <see cref="Capacity"/> unless a test sets it.</summary>
    internal int MaxCount { get; set; } = Capacity;

    /// <summary>Gets or sets how many bytes the queue's events take at most: <see cref="CapacityBytes"/> unless a test sets it.</summary>
    internal long MaxBytes { get; set; } = CapacityBytes;

    /// <summary>Queues events to publish, in order, and drops those that don't fit: it never waits.</summary>
    public void Enqueue(IReadOnlyList<EphemeralMessage> messages)
    {
        foreach (var message in messages)
        {
            var count = Interlocked.Increment(ref _count);
            var bytes = Interlocked.Add(ref _bytes, message.Payload.Length);
            if (count > MaxCount || bytes > MaxBytes)
            {
                Release(message);
                instruments.EphemeralDropped(OagentsInstruments.PublishStage, "overflow", message.EventType);
                continue;
            }

            if (!_queue.Writer.TryWrite(message))
            {
                // The silo is stopping.
                Release(message);
                instruments.EphemeralDropped(OagentsInstruments.PublishStage, "stopped", message.EventType);
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var message in _queue.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
            {
                Release(message);
                string? dropped;
                try
                {
                    dropped = _transport is null ? "unavailable" : await _transport.TryPublishAsync(message, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    instruments.EphemeralDropped(OagentsInstruments.PublishStage, "stopped", message.EventType);
                    break;
                }
                catch (Exception exception)
                {
                    // A transport says why it didn't take an event: one that throws instead mustn't stop the silo's publishing.
                    dropped = "failed";
                    Failed(logger, exception, message.EventType);
                }

                if (dropped is null)
                {
                    instruments.EphemeralPublished(message.EventType);
                }
                else
                {
                    instruments.EphemeralDropped(OagentsInstruments.PublishStage, dropped, message.EventType);
                    Dropped(logger, message.EventType, dropped);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            // What's left when the silo stops goes nowhere, as in a silo that went away.
            _queue.Writer.TryComplete();
            while (_queue.Reader.TryRead(out var left))
            {
                Release(left);
                instruments.EphemeralDropped(OagentsInstruments.PublishStage, "stopped", left.EventType);
            }
        }
    }

    private void Release(EphemeralMessage message)
    {
        Interlocked.Decrement(ref _count);
        Interlocked.Add(ref _bytes, -message.Payload.Length);
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "An event of ephemeral topic '{EventType}' is dropped: {Reason}.")]
    private static partial void Dropped(ILogger logger, string eventType, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The ephemeral transport failed to publish an event of ephemeral topic '{EventType}', which is dropped.")]
    private static partial void Failed(ILogger logger, Exception exception, string eventType);
}
