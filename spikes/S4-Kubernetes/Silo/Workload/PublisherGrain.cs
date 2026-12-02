using System.Globalization;
using Orleans.Durable.Journaling;
using Orleans.Durable.Messaging;
using Spikes.Kubernetes.Hosting;

namespace Spikes.Kubernetes.Workload;

/// <summary>
/// Fans each event out through the durable outbox, as spike S2's publisher does: one message per subscriber, staged with
/// the event's sequence number and committed in one journal write. The outbox delivers after the write and retries until
/// each inbox accepts, from whichever silo hosts the publisher then.
/// </summary>
public sealed class PublisherGrain(
    IOutbox outbox,
    [FromKeyedServices("sequence")] IDurableValue<long> sequence,
    [FromKeyedServices(Subjects.FanOutEvent)] MessageType<FanOutEvent> eventType,
    SiloSettings settings,
    SpikeMetrics metrics) : DurableGrain, IPublisherGrain
{
    public async Task<PublishProgress> PublishUpToAsync(PublishPlan plan)
    {
        var publisher = this.GetPrimaryKeyString();
        var receivers = plan.Subscribers.Select(key => (Key: key, Id: GrainFactory.GetGrain<ISubscriberGrain>(key).GetGrainId())).ToArray();
        var payload = new byte[plan.PayloadBytes];
        while (sequence.Value < plan.UpTo)
        {
            sequence.Value++;
            var evt = new FanOutEvent(publisher, sequence.Value, DateTime.UtcNow.Ticks, payload) { WorkMilliseconds = plan.WorkMilliseconds };
            var number = sequence.Value.ToString(CultureInfo.InvariantCulture);
            foreach (var (key, id) in receivers)
            {
                // The ID names the delivery, not the event: an outbox rejects one ID with different receivers.
                outbox.Send(eventType.Create(MessageId.Create(publisher, number, key), id, evt));
            }

            await WriteStateAsync();
            metrics.Published(receivers.Length);
            if (plan.IntervalMilliseconds > 0)
            {
                await Task.Delay(plan.IntervalMilliseconds);
            }
        }

        return new(sequence.Value, settings.PodName);
    }
}
