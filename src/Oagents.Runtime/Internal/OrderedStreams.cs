using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Orleans.Durable.Journaling;
using Orleans.Durable.Messaging;
using Orleans.Durable.Messaging.Configuration;

namespace Oagents.Runtime;

/// <summary>Where an agent is in one sender's sequence of ordered events.</summary>
/// <param name="Next">The number of the next event the agent handles: it's done with every one before it.</param>
/// <param name="Arrived">Whether the next event reached the agent, which is retrying it.</param>
/// <param name="Waiting">Since when the agent holds later events while the next hasn't arrived: its gap times out after the policy's timeout.</param>
[GenerateSerializer, Immutable, Alias("oagents.ordered-stream.v1")]
internal sealed record OrderedStream(
    [property: Id(0)] long Next,
    [property: Id(1)] bool Arrived,
    [property: Id(2)] DateTimeOffset? Waiting);

/// <summary>An event that an agent holds until the ones its sender numbered before it are done.</summary>
[GenerateSerializer, Immutable, Alias("oagents.held-event.v1")]
internal sealed record HeldEvent(
    [property: Id(0)] string MessageId,
    [property: Id(1)] byte[] Payload);

/// <summary>Numbers in a sender's sequence whose events never arrived: the agent gave up on them when their gap timed out.</summary>
[GenerateSerializer, Immutable, Alias("oagents.missed-events.v1")]
internal sealed record MissedEvents(
    [property: Id(0)] string Sender,
    [property: Id(1)] long First,
    [property: Id(2)] long Last,
    [property: Id(3)] DateTimeOffset MissedAt);

/// <summary>What the dispatcher does with a delivery, for ordered topics.</summary>
internal enum Admission
{
    /// <summary>The delivery isn't numbered: the agent handles it.</summary>
    Unordered,

    /// <summary>The delivery is its sender's next: the agent handles it, and then the event it holds after it.</summary>
    Next,

    /// <summary>The delivery came early: the agent holds it.</summary>
    Held,

    /// <summary>The agent was done with the delivery's number before it arrived.</summary>
    Late,
}

/// <summary>
/// An agent's reorder buffer for ordered topics (ADR-0015): it hands each sender's numbered events to the agent's handlers in
/// order, holding back those that arrive early.
/// </summary>
/// <remarks>
/// <para>
/// Every change commits in a journal write of the inbox's. The dispatcher hands the agent its sender's next event and, once
/// the agent is done with it, sends the agent the event it holds after that one, which the inbox takes like any other. So the
/// agent handles one event of each sender at a time, its retries included, and containment applies to each.
/// </para>
/// <para>
/// An early delivery is held by an inbox sink, which journals its event once, in the buffer, rather than in the inbox and then
/// in the buffer. Only the dispatcher can start a gap's timer, though, a message the agent sends itself, due when the gap
/// times out: so the sink lets the first early delivery of a gap through, for the dispatcher to hold and start the timer
/// with, and holds the later ones. Beyond the policy's bound, the sink turns early deliveries away, for their senders to
/// retry; the next one always gets through. So the agent holds at most the bound, and the first early event of each gap.
/// </para>
/// </remarks>
internal sealed partial class OrderedStreams : IInboxMessageSink, IInboxHandler
{
    /// <summary>The subject of the message that checks a gap when it times out.</summary>
    public const string GapCheckSubject = "oagents-gap-check";

    /// <summary>The name of the state of the ordered streams that the agent receives: <c>oagents.ordered.streams</c>.</summary>
    internal const string StreamsName = "oagents.ordered.streams";

    /// <summary>The name of the state of the events that it holds until the ones before them arrive: <c>oagents.ordered.held</c>.</summary>
    internal const string HeldName = "oagents.ordered.held";

    /// <summary>The name of the state of the events that it gave up waiting for: <c>oagents.ordered.missed</c>.</summary>
    internal const string MissedName = "oagents.ordered.missed";

    private readonly AgentId _agent;
    private readonly GrainId _grain;
    private readonly AgentRuntime _runtime;
    private readonly IOutbox _outbox;
    private readonly ILogger _logger;
    private readonly DurableMessagingOptions _messaging;
    private readonly IDurableDictionary<string, OrderedStream> _streams;
    private readonly IDurableDictionary<string, HeldEvent> _held;
    private readonly IDurableDictionary<string, MissedEvents> _missed;

    // The numbers each sender's held events have, and since when each sender's gap waits: rebuilt from the journal's state
    // when first needed.
    private Dictionary<string, SortedSet<long>>? _index;
    private Dictionary<string, DateTimeOffset>? _gaps;

    // The event the agent is handling, which is its sender's next: the sink holds the sender's later events meanwhile.
    private (string Sender, long Sequence)? _handling;

    // The first early event of each sender's gap that the sink let through, for the dispatcher to hold and start the gap's
    // timer with: the sink holds the sender's later early events meanwhile, so that a burst can't pass the bound. If the
    // inbox turns that event away, while full, its sender retries it, and the sink lets it through again, since the inbox
    // answers an event it took as a duplicate before any sink sees it. Admitting any of the sender's events forgets its
    // entry, before the agent handles its next event or starts its gap's timer, and while the agent handles that event,
    // the sink lets none through. A restart forgets these too: the sink then lets through the next early event that comes.
    private readonly Dictionary<string, MessageId> _starting = new(StringComparer.Ordinal);

    // What the metrics read, from another thread: how many events the agent holds, and since when its oldest gap waits.
    private int _heldCount;
    private long _oldestGap;

    public OrderedStreams(
        AgentId agent,
        GrainId grain,
        AgentRuntime runtime,
        IOutbox outbox,
        IDurableStateManager state,
        DurableMessagingOptions messaging,
        ILogger logger)
    {
        _agent = agent;
        _grain = grain;
        _runtime = runtime;
        _outbox = outbox;
        _messaging = messaging;
        _logger = logger;
        _streams = state.GetOrAddDictionary<string, OrderedStream>(StreamsName);
        _held = state.GetOrAddDictionary<string, HeldEvent>(HeldName);
        _missed = state.GetOrAddDictionary<string, MissedEvents>(MissedName);
    }


    /// <summary>Gets the agent's type, which the metrics carry.</summary>
    public string AgentType => _agent.Type;

    /// <summary>Gets how many events the agent holds.</summary>
    public int HeldCount => Volatile.Read(ref _heldCount);

    /// <summary>Gets how long the agent's oldest gap has waited for its event, or <see langword="null"/> if none does.</summary>
    public TimeSpan? OldestGapAge => Volatile.Read(ref _oldestGap) is var ticks and > 0
        ? _runtime.Time.GetUtcNow() - new DateTimeOffset(ticks, TimeSpan.Zero)
        : null;

    /// <summary>Gets the numbers the agent gave up on, oldest first.</summary>
    public IEnumerable<(string Id, MissedEvents Missed)> Missed =>
        _missed.OrderBy(entry => entry.Value.MissedAt).Select(entry => (entry.Key, entry.Value));

    private Dictionary<string, SortedSet<long>> Index => _index ??= BuildIndex();

    private Dictionary<string, DateTimeOffset> Gaps => _gaps ??= _streams
        .Where(entry => entry.Value is { Waiting: not null, Arrived: false })
        .ToDictionary(entry => entry.Key, entry => entry.Value.Waiting!.Value, StringComparer.Ordinal);

    /// <summary>Takes the recovered state into the metrics, once the agent activates.</summary>
    public void Activated() => Publish();

    /// <summary>Takes the agent out of the metrics when it deactivates.</summary>
    public void Deactivated() => _runtime.Instruments.Untrack(this);

    /// <summary>Discards a dead letter of numbers the agent gave up on.</summary>
    public bool RemoveMissed(string id) => _missed.Remove(id);

    /// <summary>
    /// Decides what the agent does with a delivery: hold it, if it came early, in this journal write; handle it; or
    /// dead-letter it as late. For its sender's next event, the agent must then call <see cref="Done"/> or
    /// <see cref="Retrying"/> with the delivery's outcome.
    /// </summary>
    public Admission Admit(InboxMessage delivery, out string? sender, out long sequence)
    {
        if (!EventEnvelopes.TryGetSequence(delivery.Envelope, out sender, out sequence))
        {
            return Admission.Unordered;
        }

        _starting.Remove(sender);
        var stream = StreamOf(sender);
        if (sequence < stream.Next)
        {
            return Admission.Late;
        }

        if (sequence > stream.Next)
        {
            Hold(sender, sequence, delivery.Envelope);
            if (!stream.Arrived && stream.Waiting is null)
            {
                StartGap(sender, stream.Next);
            }

            Publish();
            return Admission.Held;
        }

        // The gap's event arrived: if the agent then fails and restarts, it waits again, from the journal's state.
        if (Gaps.Remove(sender))
        {
            _runtime.Instruments.Gap(_agent.Type, "filled");
        }

        _handling = (sender, sequence);
        Publish();
        return Admission.Next;
    }

    /// <summary>Ends the handling of a sender's next event, whatever came of it.</summary>
    public void Handled() => _handling = null;


    /// <summary>
    /// Moves a sender's sequence on, once the agent is done with its next event, handled or dead-lettered: in the same journal
    /// write, it sends the agent the event it holds after that one, or starts the timer of the gap before the ones it holds.
    /// </summary>
    public void Done(string sender, long sequence)
    {
        var stream = StreamOf(sender);
        if (sequence != stream.Next)
        {
            return;
        }

        var next = sequence + 1;
        var held = Index.GetValueOrDefault(sender);
        Gaps.Remove(sender);
        if (held?.Contains(next) == true)
        {
            // The sequence moves on first: the agent's own inbox offers the released event to the sink, which lets it through.
            _streams[sender] = new OrderedStream(next, Arrived: true, Waiting: null);
            Release(sender, next);
        }
        else
        {
            _streams[sender] = new OrderedStream(next, Arrived: false, Waiting: null);
            if (held is { Count: > 0 })
            {
                StartGap(sender, next);
            }
        }

        _handling = null;
        Publish();
    }

    /// <summary>Records that a sender's next event is with the agent, which retries it: its later events wait, but no gap does.</summary>
    public void Retrying(string sender, long sequence)
    {
        var stream = StreamOf(sender);
        if (sequence == stream.Next && (!stream.Arrived || stream.Waiting is not null))
        {
            _streams[sender] = stream with { Arrived = true, Waiting = null };
            Gaps.Remove(sender);
        }

        Publish();
    }

    public bool TryAccept(InboxMessage message, out DeliveryResult result)
    {
        result = default;
        var envelope = message.Envelope;
        if (!string.Equals(envelope.Subject, EventEnvelopes.Subject, StringComparison.Ordinal)
            || envelope.DeliverAt is not null
            || !EventEnvelopes.TryGetSequence(envelope, out var sender, out var sequence))
        {
            return false;
        }

        // The next event and a late one go to the dispatcher, as does the first early one, which starts the gap's timer.
        var stream = StreamOf(sender);
        if (sequence <= stream.Next)
        {
            return false;
        }

        if (_starting.TryGetValue(sender, out var through) && through == envelope.MessageId)
        {
            return false;
        }

        if (!(stream.Arrived || stream.Waiting is not null || _handling == (sender, stream.Next) || _starting.ContainsKey(sender)))
        {
            _starting[sender] = envelope.MessageId;
            return false;
        }

        if (Index.GetValueOrDefault(sender)?.Contains(sequence) == true)
        {
            result = DeliveryResult.Duplicate.Instance;
            return true;
        }

        if (_held.Count >= _runtime.Ordering.MaxHeldEvents)
        {
            result = DeliveryResult.Backpressured.Instance;
            return true;
        }

        Hold(sender, sequence, envelope);
        Publish();
        result = DeliveryResult.Accepted.Instance;
        return true;
    }

    public bool CanHandle(InboxMessage message) => string.Equals(message.Envelope.Subject, GapCheckSubject, StringComparison.Ordinal);

    /// <summary>
    /// Checks a gap when it times out: if its event still hasn't arrived, the agent gives up on it, and on any others missing
    /// before the first it holds, which it then handles.
    /// </summary>
    public ValueTask HandleAsync(IInboxHandlerContext context, CancellationToken cancellationToken)
    {
        if (EventEnvelopes.TryGetSequence(context.Message.Envelope, out var sender, out var sequence)
            && _streams.TryGetValue(sender, out var stream)
            && stream.Next == sequence
            && stream.Waiting is { } waiting
            && !stream.Arrived)
        {
            Gaps.Remove(sender);
            if (Index.GetValueOrDefault(sender) is { Count: > 0 } held)
            {
                var first = held.Min;
                var now = _runtime.Time.GetUtcNow();
                AddMissed(sender, sequence, first - 1, now);
                _streams[sender] = new OrderedStream(first, Arrived: true, Waiting: null);
                Release(sender, first);
                _runtime.Instruments.Gap(_agent.Type, "timed_out");
                LogGapTimedOut(_logger, _agent, sender, sequence, first - 1, now - waiting);
            }
            else
            {
                _streams[sender] = stream with { Waiting = null };
            }

            Publish();
        }

        context.Complete();
        return ValueTask.CompletedTask;
    }

    private OrderedStream StreamOf(string sender) => _streams.TryGetValue(sender, out var stream) ? stream : new OrderedStream(1, Arrived: false, Waiting: null);

    private void Hold(string sender, long sequence, Envelope envelope)
    {
        _held[HeldKey(sender, sequence)] = new HeldEvent(envelope.MessageId.ToString(), envelope.Payload);
        if (!Index.TryGetValue(sender, out var held))
        {
            Index[sender] = held = [];
        }

        held.Add(sequence);
    }

    // The send comes first, so that one that throws leaves the event held.
    private void Release(string sender, long sequence)
    {
        var key = HeldKey(sender, sequence);
        var held = _held[key];
        _outbox.Send(EventEnvelopes.ReleaseOf(MessageId.Parse(held.MessageId), held.Payload, Encoding.UTF8.GetBytes(sender), sequence, _grain));
        _held.Remove(key);
        if (Index.TryGetValue(sender, out var numbers) && numbers.Remove(sequence) && numbers.Count == 0)
        {
            Index.Remove(sender);
        }
    }

    // The timer is a message the agent sends itself, due when the gap times out, which the inbox keeps across restarts. The
    // send comes first, so that one that throws leaves no gap without its timer.
    private void StartGap(string sender, long next)
    {
        var now = _runtime.Time.GetUtcNow();
        _outbox.Send(new OutboxMessage
        {
            Envelope = new Envelope
            {
                MessageId = MessageId.Create(
                    "oagents-gap",
                    Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(sender))),
                    next.ToString(CultureInfo.InvariantCulture),
                    now.UtcTicks.ToString(CultureInfo.InvariantCulture)),
                Subject = GapCheckSubject,
                Payload = [],
                Headers = EventEnvelopes.SequenceHeaders(Encoding.UTF8.GetBytes(sender), next),
                DeliverAt = now + _runtime.Ordering.GapTimeout,
            },
            ReceiverId = _grain,
        });
        _streams[sender] = StreamOf(sender) with { Waiting = now };
        Gaps[sender] = now;
    }

    // Dead letters of missing events follow durable messaging's retention: 30 days, and 1,000 at most, by default.
    private void AddMissed(string sender, long first, long last, DateTimeOffset now)
    {
        foreach (var expired in _missed.Where(entry => now - entry.Value.MissedAt > _messaging.DeadLetterRetentionPeriod).Select(entry => entry.Key).ToList())
        {
            _missed.Remove(expired);
        }

        foreach (var oldest in _missed.OrderBy(entry => entry.Value.MissedAt).Take(_missed.Count - _messaging.MaxRetainedDeadLetters + 1).Select(entry => entry.Key).ToList())
        {
            _missed.Remove(oldest);
        }

        _missed[string.Create(CultureInfo.InvariantCulture, $"missed:{sender}:{first}")] = new MissedEvents(sender, first, last, now);
    }

    // The metrics' snapshot, which a gauge reads on another thread: the agent counts while it holds an event or waits.
    private void Publish()
    {
        var oldest = Gaps.Count == 0 ? 0 : Gaps.Values.Min().UtcTicks;
        Volatile.Write(ref _heldCount, _held.Count);
        Volatile.Write(ref _oldestGap, oldest);
        if (_held.Count > 0 || oldest > 0)
        {
            _runtime.Instruments.Track(this);
        }
        else
        {
            _runtime.Instruments.Untrack(this);
        }
    }

    private Dictionary<string, SortedSet<long>> BuildIndex()
    {
        var index = new Dictionary<string, SortedSet<long>>(StringComparer.Ordinal);
        foreach (var key in _held.Keys)
        {
            var colon = key.IndexOf(':', StringComparison.Ordinal);
            var sender = key[(colon + 1)..];
            if (!index.TryGetValue(sender, out var held))
            {
                index[sender] = held = [];
            }

            held.Add(long.Parse(key.AsSpan(0, colon), NumberStyles.None, CultureInfo.InvariantCulture));
        }

        return index;
    }

    // The number first, which has no colon, so the first one separates it from the sender.
    private static string HeldKey(string sender, long sequence) => string.Create(CultureInfo.InvariantCulture, $"{sequence}:{sender}");

    [LoggerMessage(1005, LogLevel.Warning, "Agent '{Agent}' gave up on events {First} to {Last} of '{Sender}', which didn't arrive within {Waited}, and goes on with the events it holds after them.")]
    private static partial void LogGapTimedOut(ILogger logger, AgentId agent, string sender, long first, long last, TimeSpan waited);
}
