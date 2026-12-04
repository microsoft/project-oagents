using NATS.Client.Core;
using NATS.Client.JetStream;
using Oagents.Runtime;
using Orleans.Durable.Messaging;

namespace Oagents.Streams.Nats;

/// <summary>
/// Publishes the events that agents' turns commit to the journal tap's stream, each on its type's subject, as structured JSON,
/// which any language reads: or, for an event that JSON can't write, or that's too large as JSON, as the protobuf that the
/// turn committed; and for one too large for NATS even so, without its data, which a header says.
/// </summary>
internal sealed class NatsJournalTap(NatsStreams streams) : IJournalTap
{
    /// <summary>The header that has the size of the data that the tap left out of an event too large for NATS.</summary>
    public const string DataOmittedHeader = "Oagents-Tap-Data-Omitted";

    /// <summary>The subject's last token for event types that can't be subjects' tokens, such as one with a space.</summary>
    public const string OtherTypes = "_";

    /// <summary>Publishes an event to the tap, and returns once the tap's stream has it.</summary>
    /// <exception cref="NatsJSException">The stream refused the event, even without its data, or NATS didn't answer.</exception>
    public async ValueTask PublishAsync(AgentEvent @event, ReadOnlyMemory<byte> protobuf, CancellationToken cancellationToken)
    {
        // Event type names are subjects' tokens; others go under one token, with their type in the event.
        var subject = EventTypeName.IsValid(@event.Type) ? streams.Names.TapSubjectOf(@event.Type) : streams.Names.TapPrefix + OtherTypes;
        var id = EventEnvelopes.EventKeyOf(@event);
        if (TryWriteJson(@event) is { } json && await TryPublishAsync(subject, json, AgentEventJsonFormat.MediaType, id, omitted: null, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        if (await TryPublishAsync(subject, protobuf, AgentEventProtobufFormat.MediaType, id, omitted: null, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        var bare = AgentEventJsonFormat.Serialize(@event with { Data = null });
        if (!await TryPublishAsync(subject, bare, AgentEventJsonFormat.MediaType, id, omitted: @event.Data?.Length ?? 0, cancellationToken).ConfigureAwait(false))
        {
            throw new NatsJSException($"Event '{@event.Id}' from '{@event.Source}' is too large for the journal tap's stream, '{streams.Names.TapStream}', even without its data.");
        }
    }

    // JSON can't write data that its content type says is JSON, but isn't, or that nests deeper than it reads back.
    private static byte[]? TryWriteJson(AgentEvent @event)
    {
        try
        {
            return AgentEventJsonFormat.Serialize(@event);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    // Whether the stream has the event: false when NATS or the stream refuses it as too large, which a smaller form can pass.
    private async ValueTask<bool> TryPublishAsync(string subject, ReadOnlyMemory<byte> payload, string contentType, string id, int? omitted, CancellationToken cancellationToken)
    {
        var headers = new NatsHeaders { [NatsStreams.ContentTypeHeader] = contentType };
        if (omitted is { } size)
        {
            headers[DataOmittedHeader] = size.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        try
        {
            await streams.PublishAsync(streams.Names.TapStream, subject, payload, headers, id, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is NatsPayloadTooLargeException or NatsJSApiException { Error.ErrCode: 10054 })
        {
            return false;
        }
    }
}

/// <summary>
/// The journal tap's publisher, to which an agent's outbox hands each event that the agent's turns commit. It isn't an agent:
/// in place of an inbox, it publishes each event that it's handed to the tap, and answers once the tap's stream has it, so the
/// outbox hands it over again until then, as to any receiver, and dead-letters it once the outbox gives up.
/// </summary>
[GrainType(AgentGrainTypes.CodeDefinedPrefix + StreamAgents.TapType)]
internal sealed class NatsJournalTapGrain : Grain, IGrainWithStringKey
{
    public NatsJournalTapGrain(IGrainContext context, NatsJournalTap tap) =>
        context.SetComponent<IMessagingExtension>(new Publisher(tap));

    // Deliveries interleave, so a publisher has as many publishes in flight as outboxes hand it events.
    private sealed class Publisher(NatsJournalTap tap) : IMessagingExtension
    {
        public async ValueTask<DeliveryResult> DeliverAsync(InboxMessage message, CancellationToken cancellationToken = default)
        {
            var payload = message.Envelope.Payload;
            await tap.PublishAsync(AgentEventProtobufFormat.Deserialize(payload), payload, cancellationToken).ConfigureAwait(true);
            return DeliveryResult.Accepted.Instance;
        }
    }
}
