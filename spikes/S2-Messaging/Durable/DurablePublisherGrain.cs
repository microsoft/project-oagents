using System.Buffers.Binary;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Durable.Journaling;
using Orleans.Durable.Messaging;

namespace Spikes.Messaging.Durable;

/// <summary>
/// Fans each event out through the durable outbox: one message per subscriber, staged with the publisher's sequence number
/// and committed in one journal write. The outbox delivers after the write and retries until each inbox accepts.
/// </summary>
public sealed class DurablePublisherGrain(
    IOutbox outbox,
    [FromKeyedServices("sequence")] IDurableValue<long> sequence,
    [FromKeyedServices("ordered-sequences")] IDurableDictionary<string, long> orderedSequences,
    [FromKeyedServices(Subjects.TopicEvent)] MessageType<TopicEvent> eventType) : DurableGrain, IDurablePublisher
{
    public async Task PublishAsync(PublishPlan plan)
    {
        var payload = new byte[plan.PayloadBytes];
        var receivers = plan.Subscribers.ToDictionary(key => key, key => GrainFactory.GetGrain<IDurableSubscriber>(key).GetGrainId());
        for (var i = 0; i < plan.Count; i++)
        {
            sequence.Value++;
            var evt = new TopicEvent(this.GetPrimaryKeyString(), sequence.Value, Stopwatch.GetTimestamp(), payload, plan.BehaviorOf(sequence.Value));
            foreach (var (subscriber, receiver) in receivers)
            {
                // The ID names the delivery, not the event: an outbox rejects one ID with different receivers.
                var message = eventType.Create(MessageId.Create(evt.Publisher, evt.Sequence.ToString(), subscriber), receiver, evt);
                outbox.Send(plan.Ordered ? WithNextSequence(message, subscriber) : message);
            }

            await WriteStateAsync();
            if (plan.Interval > TimeSpan.Zero)
            {
                await Task.Delay(plan.Interval);
            }
        }
    }

    public Task<string> PingAsync() => Task.FromResult(RuntimeIdentity);

    private OutboxMessage WithNextSequence(OutboxMessage message, string subscriber)
    {
        var next = orderedSequences.TryGetValue(subscriber, out var last) ? last + 1 : 1;
        orderedSequences[subscriber] = next;
        var bytes = new byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, next);
        return message with { Envelope = message.Envelope with { Headers = new() { [Subjects.SequenceHeader] = bytes } } };
    }
}
