using System.Collections.Concurrent;
using System.Diagnostics;

namespace Spikes.Messaging;

/// <summary>One subscriber observing one event.</summary>
public readonly record struct Observation(string Subscriber, string Publisher, long Sequence, long PublishedAt, long ObservedAt)
{
    public double LatencyMilliseconds => Stopwatch.GetElapsedTime(PublishedAt, ObservedAt).TotalMilliseconds;
}

/// <summary>Records what the subscribers of every silo observe. The silos of an in-process cluster share one instance.</summary>
public sealed class DeliveryProbe
{
    private readonly ConcurrentDictionary<(string Subscriber, string EventId), int> _attempts = new();
    private readonly ConcurrentDictionary<(string Subscriber, string EventId), int> _applied = new();
    private readonly ConcurrentQueue<Observation> _deliveries = new();
    private readonly ConcurrentQueue<Observation> _applications = new();
    private readonly ConcurrentDictionary<string, int> _activations = new();
    private int _delivered;
    private int _redeliveries;
    private int _appliedCount;

    /// <summary>The number of (subscriber, event) pairs whose handler ran at least once.</summary>
    public int Delivered => Volatile.Read(ref _delivered);

    /// <summary>Handler runs beyond the first for the same subscriber and event, including runs whose effects were discarded.</summary>
    public int Redeliveries => Volatile.Read(ref _redeliveries);

    /// <summary>The number of (subscriber, event) pairs staged at least once. A crash can discard what was staged.</summary>
    public int AppliedCount => Volatile.Read(ref _appliedCount);

    /// <summary>First handler runs, in arrival order for each subscriber.</summary>
    public Observation[] Deliveries => [.. _deliveries];

    /// <summary>First applications, in the order each subscriber applied them.</summary>
    public Observation[] Applications => [.. _applications];

    /// <summary>Records a handler run.</summary>
    public void Attempted(string subscriber, TopicEvent evt)
    {
        var observation = new Observation(subscriber, evt.Publisher, evt.Sequence, evt.PublishedAt, Stopwatch.GetTimestamp());
        if (_attempts.AddOrUpdate((subscriber, evt.Id), 1, static (_, count) => count + 1) == 1)
        {
            _deliveries.Enqueue(observation);
            Interlocked.Increment(ref _delivered);
        }
        else
        {
            Interlocked.Increment(ref _redeliveries);
        }
    }

    /// <summary>Records that a handler staged an event's effect; a crash can still discard it.</summary>
    public void Applied(string subscriber, TopicEvent evt)
    {
        var observation = new Observation(subscriber, evt.Publisher, evt.Sequence, evt.PublishedAt, Stopwatch.GetTimestamp());
        if (_applied.AddOrUpdate((subscriber, evt.Id), 1, static (_, count) => count + 1) == 1)
        {
            _applications.Enqueue(observation);
            Interlocked.Increment(ref _appliedCount);
        }
    }

    public void Activated(string subscriber) => _activations.AddOrUpdate(subscriber, 1, static (_, count) => count + 1);

    public int AttemptsOf(string subscriber, string eventId) => _attempts.GetValueOrDefault((subscriber, eventId));

    public int ActivationsOf(string subscriber) => _activations.GetValueOrDefault(subscriber);

    public void Reset()
    {
        _attempts.Clear();
        _applied.Clear();
        _deliveries.Clear();
        _applications.Clear();
        _activations.Clear();
        Volatile.Write(ref _delivered, 0);
        Volatile.Write(ref _redeliveries, 0);
        Volatile.Write(ref _appliedCount, 0);
    }

    public Task WaitForDeliveriesAsync(int count, TimeSpan timeout, CancellationToken cancellationToken) =>
        WaitAsync(() => Delivered >= count, () => $"{Delivered} of {count} deliveries arrived", timeout, cancellationToken);

    public Task WaitForApplicationsAsync(int count, TimeSpan timeout, CancellationToken cancellationToken) =>
        WaitAsync(() => AppliedCount >= count, () => $"{AppliedCount} of {count} applications happened", timeout, cancellationToken);

    private async Task WaitAsync(Func<bool> done, Func<string> progress, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(timeout.TotalSeconds * Stopwatch.Frequency);
        while (!done())
        {
            if (Stopwatch.GetTimestamp() > deadline)
            {
                throw new TimeoutException($"{progress()} within {timeout}; {Redeliveries} redeliveries.");
            }

            await Task.Delay(5, cancellationToken);
        }
    }
}
