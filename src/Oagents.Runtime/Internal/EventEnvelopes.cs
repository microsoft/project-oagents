using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Orleans.Durable.Messaging;

namespace Oagents.Runtime;

/// <summary>How events travel in durable messages: each delivery of an event to an agent is one message.</summary>
internal static class EventEnvelopes
{
    /// <summary>
    /// The messages' subject, which names their payload's format: the CloudEvents protobuf format, which keeps every
    /// attribute's type and, in the JSON journal, takes 4/3 of its size as base64, whatever language its text is in.
    /// </summary>
    public const string Subject = AgentEventProtobufFormat.MediaType;

    /// <summary>The header that counts a retried event's attempts, in decimal: an event without it is at its first attempt.</summary>
    public const string AttemptHeader = "oagents-attempt";

    /// <summary>The header that names the agent that sent an event of an ordered topic: its <see cref="AgentId"/>.</summary>
    public const string SenderHeader = "oagents-sender";

    /// <summary>The header that numbers an event of an ordered topic in its sender's sequence for its receiver, in decimal.</summary>
    public const string SequenceHeader = "oagents-sequence";

    /// <summary>
    /// The header that marks an event that an agent's turn sent the agent itself, which interceptors and policies don't see,
    /// where it's sent nor where it's received; its retries' and redrives' copies keep it, and a schedule's occurrence's
    /// redrive has it.
    /// </summary>
    public const string SelfHeader = "oagents-self";

    private const string AttemptSegment = "attempt-";
    private const string RedriveSegment = "redrive-";
    private const string ReleaseSegment = "release";

    /// <summary>
    /// The identity of a delivery: the event's source and id, which identify it, and the receiving agent, since an outbox
    /// holds one message for each identity. It's a digest, so that the deduplication record an inbox keeps for each message
    /// it processed has the same small size for every event.
    /// </summary>
    public static MessageId MessageIdOf(AgentEvent @event, AgentId receiver)
    {
        // CloudEvents strings and agent ids have no NUL, so the separator keeps the three apart.
        var identity = Encoding.UTF8.GetBytes($"{@event.Source}\0{@event.Id}\0{receiver}");
        return MessageId.Create(Base64Url.EncodeToString(SHA256.HashData(identity)));
    }

    /// <summary>
    /// The key of an event, whatever its receivers: a digest of its source and id, which identify it, cut to 128 bits, which
    /// is plenty for the events one agent has pending. While an agent has an event that isn't delivered yet, the key stands
    /// for that event, and for no different one.
    /// </summary>
    public static string EventKeyOf(AgentEvent @event) =>
        Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes($"{@event.Source}\0{@event.Id}")).AsSpan(0, 16));

    /// <summary>
    /// An event, or a request, that the runtime created from a payload while an agent handled <paramref name="cause"/>: it
    /// records what caused it, and carries over the context, starting a correlation with the cause's id if it has none.
    /// </summary>
    public static AgentEvent CausedBy(AgentEvent outgoing, AgentEvent cause) => outgoing with
    {
        CausationId = cause.Id,
        CorrelationId = cause.CorrelationId ?? cause.Id,
        TenantId = cause.TenantId,
        SessionId = cause.SessionId,
        Actor = cause.Actor,
        TraceParent = cause.TraceParent,
        TraceState = cause.TraceState,
    };

    public static Envelope ToEnvelope(AgentEvent @event, AgentId receiver) => new()
    {
        MessageId = MessageIdOf(@event, receiver),
        Subject = Subject,
        Payload = AgentEventProtobufFormat.Serialize(@event),
        DeliverAt = @event.DeliverAt,
    };

    public static OutboxMessage ToOutboxMessage(AgentEvent @event, AgentId receiver, GrainId receiverGrain) => new()
    {
        Envelope = ToEnvelope(@event, receiver),
        ReceiverId = receiverGrain,
    };

    /// <summary>The message of an event that an agent's turn sends the agent itself, marked so.</summary>
    public static OutboxMessage ToSelf(OutboxMessage message) => new()
    {
        Envelope = message.Envelope with { Headers = new Dictionary<string, byte[]>(StringComparer.Ordinal) { [SelfHeader] = "1"u8.ToArray() } },
        ReceiverId = message.ReceiverId,
    };

    /// <summary>Whether a delivery is of an event that the agent's turn sent it itself.</summary>
    public static bool IsToSelf(Envelope envelope) => envelope.Headers?.ContainsKey(SelfHeader) == true;

    /// <summary>Which attempt at handling its event a delivery is.</summary>
    public static int AttemptOf(Envelope envelope) =>
        envelope.Headers?.GetValueOrDefault(AttemptHeader) is { } value
        && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var attempt)
        && attempt >= 1
            ? attempt
            : 1;

    /// <summary>
    /// The copy of a delivery that an agent sends itself to handle its event again, at an attempt and a time. Its id is the
    /// delivery's, or the first delivery's of a retried one, with <c>attempt-{n}</c> added, so it's new to the agent's inbox.
    /// </summary>
    public static OutboxMessage RetryOf(InboxMessage delivery, GrainId agent, int attempt, DateTimeOffset at)
    {
        var envelope = delivery.Envelope;
        var headers = envelope.Headers is { } existing ? new Dictionary<string, byte[]>(existing, StringComparer.Ordinal) : new(StringComparer.Ordinal);
        headers[AttemptHeader] = Encoding.ASCII.GetBytes(attempt.ToString(CultureInfo.InvariantCulture));
        return new OutboxMessage
        {
            Envelope = envelope with
            {
                MessageId = new MessageId(WithoutSegment(envelope.MessageId.Key, AttemptSegment).CreateChildKey($"{AttemptSegment}{attempt}")),
                Headers = headers,
                DeliverAt = at,
            },
            ReceiverId = agent,
        };
    }

    /// <summary>
    /// The copy of a dead-lettered delivery that an agent sends itself to handle its event again, at once, from its first
    /// attempt, and out of any ordered sequence, which moved on without it. Its id is the first delivery's with
    /// <c>redrive-{ticks}</c> added, so each redrive is new to the agent's inbox. A schedule's occurrence comes back as an
    /// event that the agent sends itself, which no later setting of its schedule discards, and no interceptor sees, as the
    /// occurrence wasn't.
    /// </summary>
    public static OutboxMessage RedriveOf(InboxMessage deadLetter, GrainId agent, DateTimeOffset now)
    {
        var envelope = deadLetter.Envelope;
        Dictionary<string, byte[]>? headers = null;
        if (envelope.Headers is { } existing)
        {
            headers = new Dictionary<string, byte[]>(existing, StringComparer.Ordinal);
            headers.Remove(AttemptHeader);
            headers.Remove(SenderHeader);
            headers.Remove(SequenceHeader);
            if (headers.Remove(ScheduleTable.OccurrenceHeader))
            {
                headers[SelfHeader] = "1"u8.ToArray();
            }
        }

        var first = WithoutSegment(WithoutSegment(envelope.MessageId.Key, AttemptSegment), RedriveSegment);
        return new OutboxMessage
        {
            Envelope = envelope with
            {
                MessageId = new MessageId(first.CreateChildKey($"{RedriveSegment}{now.UtcTicks.ToString(CultureInfo.InvariantCulture)}")),
                Headers = headers is { Count: > 0 } ? headers : null,
                DeliverAt = null,
            },
            ReceiverId = agent,
        };
    }

    /// <summary>
    /// The copy of an event of an ordered topic that an agent held back, which it sends itself to handle once the event before
    /// it is: its id is the held delivery's with <c>release</c> added, since the inbox took the held delivery already.
    /// </summary>
    public static OutboxMessage ReleaseOf(MessageId held, byte[] payload, byte[] sender, long sequence, GrainId agent) => new()
    {
        Envelope = new Envelope
        {
            MessageId = new MessageId(held.Key.CreateChildKey(ReleaseSegment)),
            Subject = Subject,
            Payload = payload,
            Headers = SequenceHeaders(sender, sequence),
        },
        ReceiverId = agent,
    };

    /// <summary>The headers of an event of an ordered topic: its sender, and its number in the sender's sequence for its receiver.</summary>
    public static Dictionary<string, byte[]> SequenceHeaders(byte[] sender, long sequence) => new(StringComparer.Ordinal)
    {
        [SenderHeader] = sender,
        [SequenceHeader] = Encoding.ASCII.GetBytes(sequence.ToString(CultureInfo.InvariantCulture)),
    };

    /// <summary>
    /// Reads an event's place in an ordered topic: its sender, and its number in the sender's sequence. An event without both
    /// headers, or with a header that doesn't read, isn't ordered.
    /// </summary>
    public static bool TryGetSequence(Envelope envelope, [NotNullWhen(true)] out string? sender, out long sequence)
    {
        sender = null;
        sequence = 0;
        if (envelope.Headers is not { } headers
            || !headers.TryGetValue(SenderHeader, out var senderBytes)
            || !headers.TryGetValue(SequenceHeader, out var sequenceBytes)
            || !long.TryParse(sequenceBytes, NumberStyles.None, CultureInfo.InvariantCulture, out sequence)
            || sequence < 1)
        {
            sequence = 0;
            return false;
        }

        try
        {
            sender = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(senderBytes);
        }
        catch (DecoderFallbackException)
        {
            sequence = 0;
            return false;
        }

        if (!AgentId.TryParse(sender, out _))
        {
            sender = null;
            sequence = 0;
            return false;
        }

        return true;
    }

    public static bool TryDecode(Envelope envelope, [NotNullWhen(true)] out AgentEvent? @event, [NotNullWhen(false)] out string? error)
    {
        try
        {
            @event = AgentEventProtobufFormat.Deserialize(envelope.Payload);
            error = null;
            return true;
        }
        catch (FormatException exception)
        {
            @event = null;
            error = $"Message '{envelope.MessageId}' isn't an event in the CloudEvents protobuf format: {exception.Message}";
            return false;
        }
    }

    // A key without its last segment, if the runtime added that segment: our segments need no escaping.
    private static HierarchicalKey WithoutSegment(HierarchicalKey key, string segment)
    {
        if (key.GetParent() is not { } parent)
        {
            return key;
        }

        var text = key.ToString();
        return text.AsSpan(parent.ToString().Length + 1).StartsWith(segment, StringComparison.Ordinal) ? parent : key;
    }
}
