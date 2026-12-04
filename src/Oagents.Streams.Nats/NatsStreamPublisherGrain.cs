using Oagents.Runtime;
using Orleans.Durable.Messaging;

namespace Oagents.Streams.Nats;

/// <summary>
/// The stream transport's publisher, to which an agent's outbox hands each event of a stream topic that the agent publishes. It
/// isn't an agent: in place of an inbox, it publishes each event that it's handed to the stream, and answers once the stream has
/// it, so the outbox hands it over again until then, as to any receiver, and dead-letters it once the outbox gives up.
/// </summary>
[GrainType(AgentGrainTypes.CodeDefinedPrefix + StreamAgents.PublisherType)]
internal sealed class NatsStreamPublisherGrain : Grain, IGrainWithStringKey
{
    public NatsStreamPublisherGrain(IGrainContext context, NatsStreamTransport stream) =>
        context.SetComponent<IMessagingExtension>(new Publisher(stream));

    // Deliveries interleave, so a publisher has as many publishes in flight as outboxes hand it events.
    private sealed class Publisher(NatsStreamTransport stream) : IMessagingExtension
    {
        public async ValueTask<DeliveryResult> DeliverAsync(InboxMessage message, CancellationToken cancellationToken = default)
        {
            var payload = message.Envelope.Payload;
            await stream.PublishAsync(AgentEventProtobufFormat.Deserialize(payload), payload, cancellationToken).ConfigureAwait(true);
            return DeliveryResult.Accepted.Instance;
        }
    }
}
