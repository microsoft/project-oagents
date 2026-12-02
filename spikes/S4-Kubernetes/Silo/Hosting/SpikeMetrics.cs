using System.Diagnostics.Metrics;

namespace Spikes.Kubernetes.Hosting;

/// <summary>The workload's own instruments, exported with the Orleans meter.</summary>
public sealed class SpikeMetrics : IDisposable
{
    public const string MeterName = "Oagents.Spikes.Kubernetes";

    private readonly Meter _meter = new(MeterName);
    private readonly Counter<long> _published;
    private readonly Counter<long> _applied;
    private readonly Histogram<double> _latency;

    public SpikeMetrics()
    {
        _published = _meter.CreateCounter<long>("spike.fanout.deliveries.published", description: "Deliveries staged by publishers.");
        _applied = _meter.CreateCounter<long>("spike.fanout.deliveries.applied", description: "Deliveries applied by subscribers.");
        _latency = _meter.CreateHistogram<double>("spike.fanout.delivery.latency", unit: "ms", description: "From publishing an event to applying it.");
    }

    public void Published(int deliveries) => _published.Add(deliveries);

    public void Applied(double latencyMilliseconds)
    {
        _applied.Add(1);
        _latency.Record(latencyMilliseconds);
    }

    public void Dispose() => _meter.Dispose();
}
