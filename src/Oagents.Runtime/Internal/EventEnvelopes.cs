using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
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
}
