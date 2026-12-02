using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace Spikes.Declarative.Hosting;

/// <summary>
/// Metrics of declarative agents. Every declarative agent shares one grain type, so Orleans' own metrics, labeled by
/// grain type, can't tell agent types apart: Oagents labels its own with the agent type and the definition's revision.
/// </summary>
public sealed class DeclarativeMeter : IDisposable
{
    public const string MeterName = "Oagents.Spikes.Declarative";
    public const string Turns = "oagents.agent.turns";
    public const string Resolutions = "oagents.registry.resolutions";
    public const string Registrations = "oagents.registry.registrations";
    public const string AgentType = "oagents.agent.type";
    public const string Revision = "oagents.definition.revision";

    private readonly Meter _meter = new(MeterName);
    private readonly Counter<long> _turns;
    private readonly Counter<long> _resolutions;
    private readonly Counter<long> _registrations;

    public DeclarativeMeter()
    {
        _turns = _meter.CreateCounter<long>(Turns, description: "Turns that declarative agents ran, by agent type and definition revision.");
        _resolutions = _meter.CreateCounter<long>(Resolutions, description: "Lookups of the version a new session gets, by agent type.");
        _registrations = _meter.CreateCounter<long>(Registrations, description: "Registrations, by outcome: created, unchanged or rejected.");
    }

    public void Turn(string agentType, int revision) =>
        _turns.Add(1, new KeyValuePair<string, object?>(AgentType, agentType), new KeyValuePair<string, object?>(Revision, revision));

    public void Resolved(string agentType) => _resolutions.Add(1, new KeyValuePair<string, object?>(AgentType, agentType));

    public void Registered(string outcome) => _registrations.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    public void Dispose() => _meter.Dispose();
}

/// <summary>Sums the declarative metrics of every silo in the process, by instrument and tags.</summary>
public sealed class MetricsProbe : IDisposable
{
    private readonly MeterListener _listener = new();
    private readonly ConcurrentDictionary<string, long> _sums = new(StringComparer.Ordinal);

    public MetricsProbe()
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == DeclarativeMeter.MeterName)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            var labels = new List<string>(tags.Length);
            foreach (var tag in tags)
            {
                labels.Add($"{tag.Key}={tag.Value}");
            }

            labels.Sort(StringComparer.Ordinal);
            _sums.AddOrUpdate($"{instrument.Name}{{{string.Join(",", labels)}}}", value, (_, sum) => sum + value);
        });
        _listener.Start();
    }

    /// <summary>The sum of an instrument's measurements whose tags include all of <paramref name="tags"/>.</summary>
    public long Sum(string instrument, params (string Key, object Value)[] tags) =>
        _sums.Where(entry => entry.Key.StartsWith(instrument + "{", StringComparison.Ordinal)
                && tags.All(tag => entry.Key[(instrument.Length + 1)..^1].Split(',').Contains($"{tag.Key}={tag.Value}", StringComparer.Ordinal)))
            .Sum(entry => entry.Value);

    public void Dispose() => _listener.Dispose();
}
