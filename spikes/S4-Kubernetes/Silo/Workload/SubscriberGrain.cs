using Orleans.Durable.Journaling;
using Orleans.Durable.Messaging;
using Spikes.Kubernetes.Hosting;

namespace Spikes.Kubernetes.Workload;

/// <summary>
/// Applies events from its durable inbox. The tally for the event's publisher commits with the inbox's completion record
/// in one journal write, so an event redelivered or recovered after a crash, a drain or a move is applied at most once.
/// </summary>
public sealed class SubscriberGrain : DurableGrain, ISubscriberGrain
{
    private readonly IDurableDictionary<string, PairStats> _pairs;
    private readonly SiloSettings _settings;
    private readonly SpikeMetrics _metrics;
    private readonly List<double> _latencies = [];
    private long _firstPublishedAt = long.MaxValue;
    private long _lastAppliedAt;

    public SubscriberGrain(
        IInbox inbox,
        [FromKeyedServices(Subjects.FanOutEvent)] MessageType<FanOutEvent> eventType,
        [FromKeyedServices("pairs")] IDurableDictionary<string, PairStats> pairs,
        SiloSettings settings,
        SpikeMetrics metrics)
    {
        _pairs = pairs;
        _settings = settings;
        _metrics = metrics;

        // Registered during construction, so messages recovered from the journal find the handler.
        inbox.Register(eventType, this, static (evt, grain, context, cancellationToken) => grain.HandleAsync(evt, context, cancellationToken));
    }

    public Task<SubscriberStats> GetStatsAsync() => Task.FromResult(new SubscriberStats(
        _settings.PodName, new Dictionary<string, PairStats>(_pairs), [.. _latencies], _firstPublishedAt, _lastAppliedAt));

    public Task ResetMeasurementsAsync()
    {
        _latencies.Clear();
        (_firstPublishedAt, _lastAppliedAt) = (long.MaxValue, 0);
        return Task.CompletedTask;
    }

    private async ValueTask HandleAsync(FanOutEvent evt, IInboxHandlerContext context, CancellationToken cancellationToken)
    {
        // The work comes first and stages nothing; then the effect is staged and the delivery completed, with no await between.
        if (evt.WorkMilliseconds > 0)
        {
            await Task.Delay(evt.WorkMilliseconds, cancellationToken);
        }

        var now = DateTime.UtcNow.Ticks;
        var latency = TimeSpan.FromTicks(now - evt.PublishedAt).TotalMilliseconds;
        _pairs[evt.Publisher] = (_pairs.TryGetValue(evt.Publisher, out var pair) ? pair : PairStats.Empty).Add(evt.Sequence, latency);
        _latencies.Add(latency);
        (_firstPublishedAt, _lastAppliedAt) = (Math.Min(_firstPublishedAt, evt.PublishedAt), now);
        _metrics.Applied(latency);
        context.Complete();
    }
}
