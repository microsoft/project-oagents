using System.Diagnostics;
using Orleans.Streams;

namespace Spikes.Messaging.Streams;

public static class Topics
{
    public static StreamId StreamOf(string topic) => StreamId.Create("s2-topic", topic);
}

/// <summary>
/// Publishes to a topic stream on the NATS JetStream provider. Publishing isn't atomic with grain state: the sequence
/// counter lives in memory, and a publish that fails after JetStream stored the event can't be told from one that didn't.
/// </summary>
public sealed class StreamPublisherGrain(SpikeSettings settings) : Grain, IStreamPublisher
{
    private long _sequence;

    public async Task PublishAsync(PublishPlan plan)
    {
        var stream = this.GetStreamProvider(settings.StreamProvider).GetStream<TopicEvent>(Topics.StreamOf(plan.Topic));
        var payload = new byte[plan.PayloadBytes];
        for (var i = 0; i < plan.Count; i++)
        {
            _sequence++;
            await stream.OnNextAsync(new TopicEvent(this.GetPrimaryKeyString(), _sequence, Stopwatch.GetTimestamp(), payload, plan.BehaviorOf(_sequence)));
            if (plan.Interval > TimeSpan.Zero)
            {
                await Task.Delay(plan.Interval);
            }
        }
    }

    public Task<string> PingAsync() => Task.FromResult(RuntimeIdentity);
}
