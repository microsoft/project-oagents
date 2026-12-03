using Orleans.Durable.Journaling;
using Orleans.Durable.Messaging;

namespace Oagents.Runtime.Tests;

/// <summary>
/// An agent's sent events: each journaled once for all its receivers, each delivery until the outbox retires it, and an
/// ordered topic's deliveries numbered per receiver.
/// </summary>
public sealed class SentEventsTests
{
    private static readonly AgentId Sender = new("billing", "acme");
    private static readonly AgentId Ledger = new("ledger", "acme");
    private static readonly AgentId Audit = new("audit", "acme");

    private readonly MemoryState _state = new();
    private readonly FakeOutbox _outbox = new();
    private readonly SentEvents _sent;

    public SentEventsTests()
    {
        _sent = new SentEvents(Sender, new FakeResolver(), _state);
        _outbox.Source = _sent;
    }

    [Fact]
    public void AnEventForSeveralReceiversIsJournaledOnceAndOneForOneReceiverWithItsDelivery()
    {
        var shared = Event("e-1", "shared");
        var single = Event("e-2", "single");
        _sent.Send(_outbox, [Delivery(shared, Ledger), Delivery(shared, Audit), Delivery(single, Ledger)]);

        var events = _state.Dictionary<SentEvent>("oagents.sent.events");
        var deliveries = _state.Dictionary<SentDelivery>("oagents.sent.deliveries");
        Assert.Equal(AgentEventProtobufFormat.Serialize(shared), Assert.Single(events).Value.Payload);
        Assert.Equal(3, deliveries.Count);
        Assert.Equal(2, deliveries.Values.Count(delivery => delivery.Payload is null));
        Assert.Equal(AgentEventProtobufFormat.Serialize(single), Assert.Single(deliveries.Values, delivery => delivery.Payload is not null).Payload);
        Assert.Equal(3, _outbox.Sent.Count);
    }

    [Fact]
    public void TheOutboxGetsEachDeliveryAsItsEventForItsReceiverAndAnOrderedOneNumbered()
    {
        var scheduled = Event("e-1", "later") with { DeliverAt = DateTimeOffset.UnixEpoch.AddDays(1) };
        var ordered = Event("e-2", "next");
        _sent.Send(_outbox, [Delivery(scheduled, Ledger), Delivery(ordered, Ledger, ordered: true), Delivery(Event("e-3", "then"), Ledger, ordered: true)]);

        Assert.True(_sent.TryGetMessage(EventEnvelopes.MessageIdOf(scheduled, Ledger), out var message));
        Assert.Equal((FakeResolver.GrainOf(Ledger), scheduled.DeliverAt, EventEnvelopes.Subject), (message.ReceiverId, message.Envelope.DeliverAt, message.Envelope.Subject));
        Assert.Equal(AgentEventProtobufFormat.Serialize(scheduled), message.Envelope.Payload);
        Assert.Null(message.Envelope.Headers);

        Assert.True(_sent.TryGetMessage(EventEnvelopes.MessageIdOf(ordered, Ledger), out message));
        Assert.True(EventEnvelopes.TryGetSequence(message.Envelope, out var sender, out var sequence));
        Assert.Equal((Sender.ToString(), 1L), (sender, sequence));
        Assert.True(_sent.TryGetMessage(EventEnvelopes.MessageIdOf(Event("e-3", "then"), Ledger), out message));
        Assert.True(EventEnvelopes.TryGetSequence(message.Envelope, out _, out sequence));
        Assert.Equal(2, sequence);

        // Each receiver has a sequence of its own.
        _sent.Send(_outbox, [Delivery(Event("e-4", "elsewhere"), Audit, ordered: true)]);
        Assert.True(_sent.TryGetMessage(EventEnvelopes.MessageIdOf(Event("e-4", "elsewhere"), Audit), out message));
        Assert.True(EventEnvelopes.TryGetSequence(message.Envelope, out _, out sequence));
        Assert.Equal(1, sequence);
        Assert.False(_sent.TryGetMessage(MessageId.Create("someone-elses"), out _));
    }

    [Fact]
    public void ADeliveryGoesWhenTheOutboxRetiresItAndASharedEventWithItsLastOne()
    {
        var shared = Event("e-1", "first");
        _sent.Send(_outbox, [Delivery(shared, Ledger), Delivery(shared, Audit)]);
        var events = _state.Dictionary<SentEvent>("oagents.sent.events");
        var deliveries = _state.Dictionary<SentDelivery>("oagents.sent.deliveries");

        _sent.OnRetired(EventEnvelopes.MessageIdOf(shared, Ledger), OutboxMessageRetirement.Delivered.Instance);
        Assert.Single(events);
        Assert.Single(deliveries);
        Assert.True(_sent.TryGetPending(EventEnvelopes.EventKeyOf(shared), out _));
        _sent.OnRetired(EventEnvelopes.MessageIdOf(shared, Audit), new OutboxMessageRetirement.DeadLettered("gone"));
        Assert.Empty(events);
        Assert.Empty(deliveries);
        Assert.False(_sent.TryGetPending(EventEnvelopes.EventKeyOf(shared), out _));

        // Once the event is delivered, its identity is free: a different event with it goes out with its own payload.
        var other = Event("e-1", "second");
        _sent.Send(_outbox, [Delivery(other, Ledger), Delivery(other, Audit)]);
        Assert.True(_sent.TryGetMessage(EventEnvelopes.MessageIdOf(other, Audit), out var message));
        Assert.Equal(AgentEventProtobufFormat.Serialize(other), message.Envelope.Payload);
    }

    [Fact]
    public void TheSameDeliveryAgainIsSentOnceAndKeepsItsNumber()
    {
        var ordered = Event("e-1", "once");
        _sent.Send(_outbox, [Delivery(ordered, Ledger, ordered: true)]);
        _sent.Send(_outbox, [Delivery(ordered, Ledger, ordered: true), Delivery(ordered, Audit)]);

        Assert.Equal(2, _outbox.Sent.Count);
        Assert.Equal(1, _state.Dictionary<long>("oagents.ordered.sequences")[Ledger.ToString()]);
        Assert.True(_sent.TryGetPending(EventEnvelopes.EventKeyOf(ordered), out var payload));
        Assert.Equal(AgentEventProtobufFormat.Serialize(ordered), payload);
    }

    [Fact]
    public void ADifferentEventWithAPendingOnesIdentityIsRefusedAndNothingOfItStaged()
    {
        _sent.Send(_outbox, [Delivery(Event("e-1", "first"), Ledger)]);

        Assert.Throws<InvalidOperationException>(() => _sent.Send(_outbox, [Delivery(Event("e-1", "second"), Audit, ordered: true)]));
        Assert.Throws<InvalidOperationException>(() => _sent.Send(_outbox, [Delivery(Event("e-1", "second"), Ledger)]));
        Assert.Single(_state.Dictionary<SentDelivery>("oagents.sent.deliveries"));
        Assert.Empty(_state.Dictionary<long>("oagents.ordered.sequences"));
        Assert.Single(_outbox.Sent);
    }

    [Fact]
    public void ADeliveryThatTheOutboxRefusesLeavesNothingStaged()
    {
        _outbox.Refuse = true;
        var shared = Event("e-1", "refused");
        Assert.Throws<InvalidOperationException>(() => _sent.Send(_outbox, [Delivery(shared, Ledger, ordered: true), Delivery(shared, Audit, ordered: true)]));

        Assert.Empty(_state.Dictionary<SentEvent>("oagents.sent.events"));
        Assert.Empty(_state.Dictionary<SentDelivery>("oagents.sent.deliveries"));
        Assert.Empty(_state.Dictionary<long>("oagents.ordered.sequences"));
        Assert.False(_sent.TryGetPending(EventEnvelopes.EventKeyOf(shared), out _));
        Assert.False(_sent.TryGetMessage(EventEnvelopes.MessageIdOf(shared, Ledger), out _));
    }

    [Fact]
    public void APendingEventIsKnownAgainAfterARestart()
    {
        var shared = Event("e-1", "kept");
        _sent.Send(_outbox, [Delivery(shared, Ledger), Delivery(shared, Audit), Delivery(Event("e-2", "inline"), Ledger)]);

        // A new activation finds the journal's state: the pending events, and how many deliveries each has, even when a
        // retirement comes first.
        var recovered = new SentEvents(Sender, new FakeResolver(), _state);
        recovered.OnRetired(EventEnvelopes.MessageIdOf(shared, Ledger), OutboxMessageRetirement.Delivered.Instance);
        Assert.Single(_state.Dictionary<SentEvent>("oagents.sent.events"));
        Assert.True(recovered.TryGetPending(EventEnvelopes.EventKeyOf(shared), out var payload));
        Assert.Equal(AgentEventProtobufFormat.Serialize(shared), payload);
        Assert.True(recovered.TryGetMessage(EventEnvelopes.MessageIdOf(shared, Audit), out var message));
        Assert.Equal(payload, message.Envelope.Payload);
        Assert.True(recovered.TryGetPending(EventEnvelopes.EventKeyOf(Event("e-2", "inline")), out _));
        recovered.OnRetired(EventEnvelopes.MessageIdOf(shared, Audit), OutboxMessageRetirement.Delivered.Instance);
        Assert.Empty(_state.Dictionary<SentEvent>("oagents.sent.events"));
        Assert.False(recovered.TryGetPending(EventEnvelopes.EventKeyOf(shared), out _));
    }

    private static AgentEvent Event(string id, string text) => new()
    {
        Id = id,
        Source = Sender.ToSource("test"),
        Type = "com.contoso.tests.text-written.v1",
        DataContentType = "text/plain",
        Data = System.Text.Encoding.UTF8.GetBytes(text),
    };

    private static OutgoingDelivery Delivery(AgentEvent @event, AgentId receiver, bool ordered = false) => new(
        EventEnvelopes.MessageIdOf(@event, receiver),
        EventEnvelopes.EventKeyOf(@event),
        receiver,
        AgentEventProtobufFormat.Serialize(@event),
        @event.DeliverAt,
        ordered);

    private sealed class MemoryState : IDurableStateManager
    {
        private readonly Dictionary<string, object> _states = new(StringComparer.Ordinal);

        public Dictionary<string, T> Dictionary<T>(string name) => (MemoryDictionary<T>)_states[name];

        public TState GetOrAddState<TState>(string name)
            where TState : class
        {
            if (!_states.TryGetValue(name, out var state))
            {
                _states[name] = state = Activator.CreateInstance(typeof(MemoryDictionary<>).MakeGenericType(typeof(TState).GetGenericArguments()[1]))!;
            }

            return (TState)state;
        }

        public bool TryGetState<TState>(string name, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out TState? state)
            where TState : class
        {
            state = _states.GetValueOrDefault(name) as TState;
            return state is not null;
        }

        public ValueTask WriteStateAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }

    private sealed class MemoryDictionary<T> : Dictionary<string, T>, IDurableDictionary<string, T>
    {
        public MemoryDictionary()
            : base(StringComparer.Ordinal)
        {
        }
    }

    // Validates a reference as the outbox does, by asking its source for the message.
    private sealed class FakeOutbox : IOutbox
    {
        public IOutboxMessageSource? Source { get; set; }

        public bool Refuse { get; set; }

        public List<MessageId> Sent { get; } = [];

        public void Send(OutboxMessage message) => throw new NotSupportedException();

        public void Send(MessageId messageId)
        {
            if (Source?.TryGetMessage(messageId, out _) != true)
            {
                throw new InvalidOperationException($"No source provides message '{messageId}'.");
            }

            if (Refuse)
            {
                throw new InvalidOperationException("The outbox is unavailable.");
            }

            Sent.Add(messageId);
        }

        public bool Withdraw(MessageId messageId) => throw new NotSupportedException();

        public IOutbox Register(IOutboxMessageSource source) => throw new NotSupportedException();
    }

    private sealed class FakeResolver : IAgentIdResolver
    {
        public static GrainId GrainOf(AgentId agent) => GrainId.Create("agent", agent.ToString());

        public GrainId GetGrainId(AgentId agent) => GrainOf(agent);

        public bool TryGetAgentId(GrainId grainId, out AgentId agent) => throw new NotSupportedException();
    }
}
