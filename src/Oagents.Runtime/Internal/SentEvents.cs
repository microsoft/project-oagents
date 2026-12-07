using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using Orleans.Durable.Journaling;
using Orleans.Durable.Messaging;

namespace Oagents.Runtime;

/// <summary>An event that an agent sent to several receivers at once, journaled once for all of them.</summary>
[GenerateSerializer, Immutable, Alias("oagents.sent-event.v1")]
internal sealed record SentEvent(
    [property: Id(0)] byte[] Payload,
    [property: Id(1), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] DateTimeOffset? DeliverAt);

/// <summary>
/// One delivery of an event that an agent sent, until its outbox retires it: the event's key, the receiving agent, and the
/// event itself, unless the delivery shares it with others.
/// </summary>
[GenerateSerializer, Immutable, Alias("oagents.sent-delivery.v1")]
internal sealed record SentDelivery(
    [property: Id(0)] string Event,
    [property: Id(1)] string Receiver,
    [property: Id(2), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] byte[]? Payload,
    [property: Id(3), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] DateTimeOffset? DeliverAt,
    [property: Id(4), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] long Sequence);

/// <summary>A delivery for <see cref="SentEvents.Send"/> to stage: an event for another agent.</summary>
internal readonly record struct OutgoingDelivery(
    MessageId Id,
    string EventKey,
    AgentId Receiver,
    byte[] Payload,
    DateTimeOffset? DeliverAt,
    bool Ordered);

/// <summary>
/// The events an agent sends other agents, which its outbox delivers: the outbox journals a reference to each delivery, and
/// this source the event, once for all its receivers (spike S2 measured a fan-out journaling each receiver's copy).
/// </summary>
/// <remarks>
/// <para>
/// Since the outbox tells the source when each delivery retires, the source knows which events the agent sent that aren't
/// delivered yet: a turn checks a new event against them where the handler stages it, which can catch the refusal, rather
/// than where the turn commits, where only restarting the agent discards the turn.
/// </para>
/// <para>
/// An event for an ordered topic gets the next number of its receiver's sequence, which the delivery carries in headers
/// with its sender, for the receiver's reorder buffer (<see cref="OrderedStreams"/>). Events an agent sends itself don't
/// come here: its own inbox takes them in the sending write.
/// </para>
/// </remarks>
internal sealed class SentEvents : IOutboxMessageSource
{
    /// <summary>The name of the state of the events that the agent sent and published: <c>oagents.sent.events</c>.</summary>
    internal const string EventsName = "oagents.sent.events";

    /// <summary>The name of the state of those events' deliveries: <c>oagents.sent.deliveries</c>.</summary>
    internal const string DeliveriesName = "oagents.sent.deliveries";

    /// <summary>The name of the state of the agent's next sequence number on each ordered stream: <c>oagents.ordered.sequences</c>.</summary>
    internal const string SequencesName = "oagents.ordered.sequences";

    private readonly AgentId _agent;
    private readonly IAgentIdResolver _resolver;
    private readonly byte[] _sender;
    private readonly IDurableDictionary<string, SentEvent> _events;
    private readonly IDurableDictionary<string, SentDelivery> _deliveries;
    private readonly IDurableDictionary<string, long> _sequences;
    private readonly Dictionary<MessageId, OutboxMessage> _messages = [];

    // The events with a pending delivery, by key, and how many: rebuilt from the journal's state when first needed.
    private Dictionary<string, (byte[] Payload, int Deliveries)>? _pending;

    public SentEvents(AgentId agent, IAgentIdResolver resolver, IDurableStateManager state)
    {
        _agent = agent;
        _resolver = resolver;
        _sender = Encoding.UTF8.GetBytes(agent.ToString());
        _events = state.GetOrAddDictionary<string, SentEvent>(EventsName);
        _deliveries = state.GetOrAddDictionary<string, SentDelivery>(DeliveriesName);
        _sequences = state.GetOrAddDictionary<string, long>(SequencesName);
    }


    private Dictionary<string, (byte[] Payload, int Deliveries)> PendingEvents => _pending ??= Index();

    /// <summary>Gets the event with a key that the agent sent and isn't delivered to every receiver yet.</summary>
    public bool TryGetPending(string eventKey, [NotNullWhen(true)] out byte[]? payload)
    {
        if (PendingEvents.TryGetValue(eventKey, out var pending))
        {
            payload = pending.Payload;
            return true;
        }

        payload = null;
        return false;
    }

    /// <summary>
    /// Stages deliveries for the outbox, in the agent's next journal write. A delivery that's pending already, the same event
    /// for the same receiver, is sent once: the outbox delivers the first, and the new one takes no sequence number.
    /// </summary>
    /// <exception cref="InvalidOperationException">An event has the identity of a different one that isn't delivered yet.</exception>
    public void Send(IOutbox outbox, IReadOnlyList<OutgoingDelivery> deliveries)
    {
        var shared = deliveries
            .Where(delivery => !_deliveries.ContainsKey(delivery.Id.ToString()))
            .GroupBy(delivery => delivery.EventKey, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var delivery in deliveries)
        {
            var key = delivery.Id.ToString();
            if (_deliveries.TryGetValue(key, out var pending))
            {
                if (pending.Event != delivery.EventKey || pending.Receiver != delivery.Receiver.ToString() || !PayloadOf(pending).AsSpan().SequenceEqual(delivery.Payload))
                {
                    throw Conflict(delivery);
                }

                continue;
            }

            if (PendingEvents.TryGetValue(delivery.EventKey, out var sent) && !sent.Payload.AsSpan().SequenceEqual(delivery.Payload))
            {
                throw Conflict(delivery);
            }

            // The outbox reads the delivery, its number included, as it takes it: the sequence moves on once it did.
            var sequence = delivery.Ordered ? LastSequence(delivery.Receiver) + 1 : 0;
            var newEvent = false;
            if (_events.ContainsKey(delivery.EventKey) || shared.Contains(delivery.EventKey))
            {
                newEvent = _events.TryAdd(delivery.EventKey, new SentEvent(delivery.Payload, delivery.DeliverAt));
                _deliveries.Add(key, new SentDelivery(delivery.EventKey, delivery.Receiver.ToString(), Payload: null, DeliverAt: null, sequence));
            }
            else
            {
                _deliveries.Add(key, new SentDelivery(delivery.EventKey, delivery.Receiver.ToString(), delivery.Payload, delivery.DeliverAt, sequence));
            }

            try
            {
                outbox.Send(delivery.Id);
            }
            catch
            {
                // Nothing of the delivery stays staged, for a caller that goes on, as a redrive does.
                _deliveries.Remove(key);
                _messages.Remove(delivery.Id);
                if (newEvent)
                {
                    _events.Remove(delivery.EventKey);
                }

                throw;
            }

            if (delivery.Ordered)
            {
                _sequences[delivery.Receiver.ToString()] = sequence;
            }

            PendingEvents[delivery.EventKey] = (sent.Payload ?? delivery.Payload, sent.Deliveries + 1);
        }
    }

    /// <summary>
    /// Stages a dead letter's message for the outbox to deliver again, as the same message: its receiver's inbox recognizes
    /// it, if an attempt that the outbox gave up on reached it. It's no longer ordered, since its receiver moved on without it.
    /// </summary>
    /// <exception cref="InvalidOperationException">The event isn't one, or has the identity of a different one that isn't delivered yet.</exception>
    public void Redrive(IOutbox outbox, OutboxMessage message, AgentId receiver)
    {
        if (!EventEnvelopes.TryDecode(message.Envelope, out var @event, out var error))
        {
            throw new InvalidOperationException(error);
        }

        Send(outbox, [new OutgoingDelivery(
            message.Envelope.MessageId,
            EventEnvelopes.EventKeyOf(@event),
            receiver,
            message.Envelope.Payload,
            message.Envelope.DeliverAt,
            Ordered: false)]);
    }

    public bool TryGetMessage(MessageId messageId, out OutboxMessage message)
    {
        if (_messages.TryGetValue(messageId, out message))
        {
            return true;
        }

        if (!_deliveries.TryGetValue(messageId.ToString(), out var delivery))
        {
            message = default;
            return false;
        }

        // A shared event the journal lost would be a bug: the outbox dead-letters the delivery alone.
        var (payload, deliverAt) = delivery.Payload is { } inline
            ? (inline, delivery.DeliverAt)
            : _events.TryGetValue(delivery.Event, out var shared)
                ? (shared.Payload, shared.DeliverAt)
                : throw new InvalidOperationException($"The event of message '{messageId}' is missing from agent '{_agent}'s journal.");
        message = new OutboxMessage
        {
            Envelope = new Envelope
            {
                MessageId = messageId,
                Subject = EventEnvelopes.Subject,
                Payload = payload,
                DeliverAt = deliverAt,
                Headers = delivery.Sequence > 0 ? EventEnvelopes.SequenceHeaders(_sender, delivery.Sequence) : null,
            },
            ReceiverId = AgentId.TryParse(delivery.Receiver, out var receiver)
                ? _resolver.GetGrainId(receiver)
                : throw new InvalidOperationException($"Message '{messageId}' of agent '{_agent}' is for '{delivery.Receiver}', which isn't an agent."),
        };
        _messages[messageId] = message;
        return true;
    }

    public void OnRetired(MessageId messageId, OutboxMessageRetirement retirement)
    {
        // The index counts the deliveries that the journal holds, so it's built before one goes.
        var pending = PendingEvents;
        _messages.Remove(messageId);
        if (!_deliveries.TryGetValue(messageId.ToString(), out var delivery))
        {
            return;
        }

        _deliveries.Remove(messageId.ToString());
        if (pending.TryGetValue(delivery.Event, out var sent) && sent.Deliveries > 1)
        {
            pending[delivery.Event] = (sent.Payload, sent.Deliveries - 1);
            return;
        }

        pending.Remove(delivery.Event);
        _events.Remove(delivery.Event);
    }

    private long LastSequence(AgentId receiver) => _sequences.TryGetValue(receiver.ToString(), out var last) ? last : 0;

    private byte[] PayloadOf(SentDelivery delivery) =>
        delivery.Payload ?? (_events.TryGetValue(delivery.Event, out var shared) ? shared.Payload : []);

    private Dictionary<string, (byte[] Payload, int Deliveries)> Index()
    {
        var index = new Dictionary<string, (byte[] Payload, int Deliveries)>(StringComparer.Ordinal);
        foreach (var delivery in _deliveries.Values)
        {
            index[delivery.Event] = index.TryGetValue(delivery.Event, out var pending)
                ? (pending.Payload, pending.Deliveries + 1)
                : (PayloadOf(delivery), 1);
        }

        return index;
    }

    private InvalidOperationException Conflict(OutgoingDelivery delivery) => new(string.Create(
        CultureInfo.InvariantCulture,
        $"Agent '{_agent}' can't send message '{delivery.Id}' to '{delivery.Receiver}': a different event with that identity, which it sent before, isn't delivered yet."));
}
