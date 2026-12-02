using System.Buffers.Binary;
using Orleans.Durable.Messaging;

namespace Spikes.Messaging.Durable;

/// <summary>The spike's message subject, and the headers of ordered topics and contained retries.</summary>
public static class Subjects
{
    public const string TopicEvent = "s2/topic-event";

    /// <summary>The header which carries a message's sequence number for its publisher and subscriber pair (ordered topics).</summary>
    public const string SequenceHeader = "oagents-seq";

    /// <summary>The header which numbers a handler's attempts at an event, when the subscriber retries it.</summary>
    public const string AttemptHeader = "oagents-attempt";

    public static long? SequenceOf(InboxMessage message) =>
        message.Envelope.Headers?.TryGetValue(SequenceHeader, out var bytes) is true ? BinaryPrimitives.ReadInt64LittleEndian(bytes) : null;

    public static int AttemptOf(InboxMessage message) =>
        message.Envelope.Headers?.TryGetValue(AttemptHeader, out var bytes) is true ? BinaryPrimitives.ReadInt32LittleEndian(bytes) : 1;
}
