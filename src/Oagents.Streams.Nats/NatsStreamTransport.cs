using NATS.Client.Core;
using Oagents.Runtime;

namespace Oagents.Streams.Nats;

/// <summary>Publishes stream topics' events to the cluster's stream, each on its event type's subject, in CloudEvents' protobuf format.</summary>
internal sealed class NatsStreamTransport(NatsStreams streams) : IStreamTransport
{
    public ValueTask PublishAsync(AgentEvent @event, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(@event);
        return PublishAsync(@event, AgentEventProtobufFormat.Serialize(@event), cancellationToken);
    }

    /// <summary>Publishes an event that's written already: its identity is its id in the stream, so it's kept once.</summary>
    public ValueTask PublishAsync(AgentEvent @event, ReadOnlyMemory<byte> protobuf, CancellationToken cancellationToken) =>
        streams.PublishAsync(
            streams.Names.Stream,
            streams.Names.SubjectOf(@event.Type),
            protobuf,
            new NatsHeaders { [NatsStreams.ContentTypeHeader] = AgentEventProtobufFormat.MediaType },
            EventEnvelopes.EventKeyOf(@event),
            cancellationToken);
}
