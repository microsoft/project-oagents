using Microsoft.Extensions.DependencyInjection;
using Orleans.Durable.Journaling;
using Orleans.Streams;

namespace Spikes.Messaging.Streams;

/// <summary>
/// Subscribes explicitly to a topic stream. Streams deliver at least once, so a subscriber that must not apply an event
/// twice deduplicates itself: it journals each applied event's ID before the provider acknowledges the delivery.
/// </summary>
public sealed class StreamSubscriberGrain(
    DeliveryProbe probe,
    SpikeSettings settings,
    [FromKeyedServices("topic")] IDurableValue<string> topic,
    [FromKeyedServices("deduplicate")] IDurableValue<bool> deduplicate,
    [FromKeyedServices("applied")] IDurableDictionary<string, int> applied) : DurableGrain, IStreamSubscriber
{
    private readonly Dictionary<string, int> _appliedInMemory = [];

    private string Key => this.GetPrimaryKeyString();

    public override async Task OnActivateAsync(CancellationToken cancellationToken)
    {
        probe.Activated(Key);
        if (topic.Value is { } name)
        {
            // The subscription outlives the activation; a new activation reattaches the handler before deliveries resume.
            foreach (var handle in await StreamOf(name).GetAllSubscriptionHandles())
            {
                await handle.ResumeAsync(OnNextAsync);
            }
        }

        await base.OnActivateAsync(cancellationToken);
    }

    public async Task SubscribeAsync(string topicName, bool deduplicateEvents)
    {
        topic.Value = topicName;
        deduplicate.Value = deduplicateEvents;
        await WriteStateAsync();
        var stream = StreamOf(topicName);
        if ((await stream.GetAllSubscriptionHandles()).Count == 0)
        {
            await stream.SubscribeAsync(OnNextAsync);
        }
    }

    public Task<SubscriberSnapshot> GetSnapshotAsync() => Task.FromResult(new SubscriberSnapshot(
        RuntimeIdentity,
        deduplicate.Value ? new Dictionary<string, int>(applied) : new Dictionary<string, int>(_appliedInMemory),
        [],
        0));

    private async Task OnNextAsync(TopicEvent evt, StreamSequenceToken? token)
    {
        probe.Attempted(Key, evt);
        if (evt.Behavior != EventBehavior.Normal)
        {
            // A stream handler can only fail: there's no reject outcome and no dead letter.
            throw new InvalidOperationException($"{Key} can't handle {evt.Id}.");
        }

        if (settings.DelayFor(Key) is { Ticks: > 0 } delay)
        {
            await Task.Delay(delay);
        }

        if (!deduplicate.Value)
        {
            _appliedInMemory[evt.Id] = _appliedInMemory.TryGetValue(evt.Id, out var count) ? count + 1 : 1;
            probe.Applied(Key, evt);
            return;
        }

        if (applied.ContainsKey(evt.Id))
        {
            return;
        }

        applied[evt.Id] = 1;
        probe.Applied(Key, evt);

        // The effect commits before the provider acknowledges the delivery; a crash in between redelivers the event.
        await WriteStateAsync();
    }

    private IAsyncStream<TopicEvent> StreamOf(string name) =>
        this.GetStreamProvider(settings.StreamProvider).GetStream<TopicEvent>(Topics.StreamOf(name));
}
