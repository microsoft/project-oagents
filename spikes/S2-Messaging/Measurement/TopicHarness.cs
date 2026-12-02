using Spikes.Messaging.Hosting;

namespace Spikes.Messaging.Measurement;

public enum Transport
{
    /// <summary>Publisher outbox → subscriber inboxes (Orleans durable messaging).</summary>
    Durable,

    /// <summary>Orleans persistent stream on NATS JetStream, with explicit subscriptions.</summary>
    Stream,
}

/// <summary>One topic on a cluster, with its publishers and subscribers on one transport.</summary>
public sealed class TopicHarness
{
    private readonly MessagingCluster _cluster;

    public TopicHarness(MessagingCluster cluster, Transport transport, int publishers, int subscribers, string? name = null)
    {
        _cluster = cluster;
        Transport = transport;
        Topic = name ?? $"topic-{Guid.NewGuid():N}"[..14];
        Publishers = [.. Enumerable.Range(0, publishers).Select(i => $"{Topic}-pub-{i}")];
        Subscribers = [.. Enumerable.Range(0, subscribers).Select(i => $"{Topic}-sub-{i}")];
    }

    public Transport Transport { get; }

    public string Topic { get; }

    public string[] Publishers { get; }

    public string[] Subscribers { get; }

    /// <summary>Activates every grain and, on streams, subscribes every subscriber to the topic.</summary>
    public async Task StartAsync(bool deduplicate = false)
    {
        await Task.WhenAll(Publishers.Select(key => Transport == Transport.Durable
            ? _cluster.Client.GetGrain<IDurablePublisher>(key).PingAsync()
            : _cluster.Client.GetGrain<IStreamPublisher>(key).PingAsync()));
        await Task.WhenAll(Subscribers.Select(key => Transport == Transport.Durable
            ? _cluster.Client.GetGrain<IDurableSubscriber>(key).GetSnapshotAsync()
            : _cluster.Client.GetGrain<IStreamSubscriber>(key).SubscribeAsync(Topic, deduplicate)));
    }

    public PublishPlan Plan(int count) => new(Topic, count) { Subscribers = Transport == Transport.Durable ? Subscribers : [] };

    /// <summary>Every publisher publishes <paramref name="plan"/> concurrently.</summary>
    public Task PublishAsync(PublishPlan plan) => Task.WhenAll(Publishers.Select(key => Transport == Transport.Durable
        ? _cluster.Client.GetGrain<IDurablePublisher>(key).PublishAsync(plan)
        : _cluster.Client.GetGrain<IStreamPublisher>(key).PublishAsync(plan)));

    public IAddressable Subscriber(string key) => Transport == Transport.Durable
        ? _cluster.Client.GetGrain<IDurableSubscriber>(key)
        : _cluster.Client.GetGrain<IStreamSubscriber>(key);

    public IAddressable Publisher(string key) => Transport == Transport.Durable
        ? _cluster.Client.GetGrain<IDurablePublisher>(key)
        : _cluster.Client.GetGrain<IStreamPublisher>(key);

    public Task<SubscriberSnapshot> SnapshotAsync(string subscriber) => Transport == Transport.Durable
        ? _cluster.Client.GetGrain<IDurableSubscriber>(subscriber).GetSnapshotAsync()
        : _cluster.Client.GetGrain<IStreamSubscriber>(subscriber).GetSnapshotAsync();

    public async Task<Dictionary<string, SubscriberSnapshot>> SnapshotsAsync()
    {
        var snapshots = await Task.WhenAll(Subscribers.Select(SnapshotAsync));
        return Subscribers.Zip(snapshots).ToDictionary(pair => pair.First, pair => pair.Second);
    }

    /// <summary>Polls the subscribers' committed state until each one has applied every event in <paramref name="eventIds"/>.</summary>
    public async Task<Dictionary<string, SubscriberSnapshot>> WaitUntilAppliedAsync(
        IReadOnlyCollection<string> eventIds, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            var snapshots = await SnapshotsAsync();
            var missing = snapshots.Sum(snapshot => eventIds.Count(id => !snapshot.Value.Applied.ContainsKey(id)));
            if (missing == 0)
            {
                return snapshots;
            }

            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"{missing} applications are missing after {timeout}.");
            }

            await Task.Delay(50, cancellationToken);
        }
    }

    /// <summary>The IDs of the events every publisher published, given each published <paramref name="count"/> from sequence 1.</summary>
    public IEnumerable<string> EventIds(int count) =>
        Publishers.SelectMany(publisher => Enumerable.Range(1, count).Select(sequence => $"{publisher}/{sequence}"));
}
