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

    private const string AttemptSegment = "attempt-";
    private const string RedriveSegment = "redrive-";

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
    /// The copy of a dead-lettered delivery that an agent sends itself to handle its event again, at once and from its first
    /// attempt. Its id is the first delivery's with <c>redrive-{ticks}</c> added, so each redrive is new to the agent's inbox.
    /// </summary>
    public static OutboxMessage RedriveOf(InboxMessage deadLetter, GrainId agent, DateTimeOffset now)
    {
        var envelope = deadLetter.Envelope;
        Dictionary<string, byte[]>? headers = null;
        if (envelope.Headers is { } existing)
        {
            headers = new Dictionary<string, byte[]>(existing, StringComparer.Ordinal);
            headers.Remove(AttemptHeader);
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
