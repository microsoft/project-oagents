using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;

namespace Oagents.Testing;

/// <summary>A measurement of one of Oagents' instruments, with its tags.</summary>
/// <param name="Instrument">The instrument's name, such as <c>oagents.events.handled</c>.</param>
/// <param name="Value">The measured value.</param>
/// <param name="Tags">The measurement's tags.</param>
public sealed record RecordedMeasurement(string Instrument, double Value, IReadOnlyDictionary<string, object?> Tags)
{
    /// <summary>Gets a tag's value as a string, or <see langword="null"/> if the measurement doesn't have it.</summary>
    /// <param name="name">The tag's name.</param>
    /// <returns>The tag's value.</returns>
    public string? Tag(string name) => Tags.GetValueOrDefault(name)?.ToString();
}

/// <summary>Records the measurements of Oagents' instruments in a test cluster, from when it's created until it's disposed.</summary>
/// <remarks>
/// It records only the cluster's own, from the meters that its silos and its client create, since each cluster in a test
/// process has meters of its own: those of the silos it has when the recorder is created.
/// </remarks>
public sealed class MetricRecorder : IDisposable
{
    private readonly MeterListener _listener = new();
    private readonly HashSet<object> _scopes;
    private readonly ConcurrentQueue<RecordedMeasurement> _measurements = new();

    /// <summary>Starts recording a cluster's measurements.</summary>
    /// <param name="cluster">The cluster.</param>
    public MetricRecorder(OagentsTestCluster cluster)
    {
        ArgumentNullException.ThrowIfNull(cluster);
        _scopes =
        [
            .. cluster.Cluster.Silos.Select(silo => (object)silo.ServiceProvider.GetRequiredService<IMeterFactory>()),
            cluster.Client.ServiceProvider.GetRequiredService<IMeterFactory>(),
        ];
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name.StartsWith("Oagents.", StringComparison.Ordinal) && instrument.Meter.Scope is { } scope && _scopes.Contains(scope))
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Record(instrument, value, tags));
        _listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Record(instrument, value, tags));
        _listener.Start();
    }

    /// <summary>Gets the measurements so far, in order.</summary>
    public IReadOnlyList<RecordedMeasurement> Measurements => [.. _measurements];

    /// <summary>Gets the measurements of an instrument whose tags include every given tag.</summary>
    /// <param name="instrument">The instrument's name.</param>
    /// <param name="tags">The tags, each a name and a value.</param>
    /// <returns>The measurements, in order.</returns>
    public RecordedMeasurement[] Of(string instrument, params (string Name, string Value)[] tags) =>
        [.. _measurements.Where(measurement => Matches(measurement, instrument, tags))];

    /// <summary>Reads the observable instruments now, such as gauges, and gets their measurements whose tags include every given tag.</summary>
    /// <param name="instrument">The instrument's name.</param>
    /// <param name="tags">The tags, each a name and a value.</param>
    /// <returns>The measurements that this read took, in order.</returns>
    public RecordedMeasurement[] Observe(string instrument, params (string Name, string Value)[] tags)
    {
        var before = _measurements.Count;
        _listener.RecordObservableInstruments();
        return [.. _measurements.Skip(before).Where(measurement => Matches(measurement, instrument, tags))];
    }

    /// <summary>Stops recording.</summary>
    public void Dispose() => _listener.Dispose();

    private static bool Matches(RecordedMeasurement measurement, string instrument, (string Name, string Value)[] tags) =>
        measurement.Instrument == instrument && tags.All(tag => measurement.Tag(tag.Name) == tag.Value);

    private void Record(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var copy = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (name, tagValue) in tags)
        {
            copy[name] = tagValue;
        }

        _measurements.Enqueue(new RecordedMeasurement(instrument.Name, value, copy));
    }
}
