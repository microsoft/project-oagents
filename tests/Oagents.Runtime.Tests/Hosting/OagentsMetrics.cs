using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;

namespace Oagents.Runtime.Tests.Hosting;

/// <summary>A measurement of one of Oagents' instruments, with its tags.</summary>
public sealed record Measurement(string Instrument, double Value, IReadOnlyDictionary<string, object?> Tags)
{
    public string? Tag(string name) => Tags.GetValueOrDefault(name)?.ToString();
}

/// <summary>
/// Records the measurements of Oagents' instruments in one cluster: only its silos' and client's meters, since every
/// cluster in the test process has its own.
/// </summary>
public sealed class OagentsMetrics : IDisposable
{
    private readonly MeterListener _listener = new();
    private readonly HashSet<object> _scopes;

    public OagentsMetrics(AgentCluster cluster)
    {
        _scopes =
        [
            .. cluster.Cluster.Silos.Select(silo => (object)silo.ServiceProvider.GetRequiredService<IMeterFactory>()),
            cluster.Client.ServiceProvider.GetRequiredService<IMeterFactory>(),
        ];
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == "Oagents.Runtime" && instrument.Meter.Scope is { } scope && _scopes.Contains(scope))
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Record(instrument, value, tags));
        _listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Record(instrument, value, tags));
        _listener.Start();
    }

    public ConcurrentQueue<Measurement> Measurements { get; } = new();

    /// <summary>Reads the gauges now, and returns their measurements whose tags include every given tag.</summary>
    public Measurement[] Observe(string instrument, params (string Name, string Value)[] tags)
    {
        var before = Measurements.Count;
        _listener.RecordObservableInstruments();
        return [.. Measurements.Skip(before).Where(measurement => measurement.Instrument == instrument && tags.All(tag => measurement.Tag(tag.Name) == tag.Value))];
    }

    /// <summary>The measurements of an instrument whose tags include every given tag.</summary>
    public Measurement[] Of(string instrument, params (string Name, string Value)[] tags) =>
        [.. Measurements.Where(measurement => measurement.Instrument == instrument && tags.All(tag => measurement.Tag(tag.Name) == tag.Value))];

    public void Dispose() => _listener.Dispose();

    private void Record(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var copy = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (name, tagValue) in tags)
        {
            copy[name] = tagValue;
        }

        Measurements.Enqueue(new Measurement(instrument.Name, value, copy));
    }
}
