using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace Oagents.Runtime;

/// <summary>
/// Oagents' metrics, on the <c>Oagents.Runtime</c> meter. They carry the agent type and the event type, which Orleans'
/// messaging metrics can't: those see a grain type, the same for every declarative agent.
/// </summary>
internal sealed class OagentsInstruments
{
    public const string MeterName = "Oagents.Runtime";
    public const string AgentTypeTag = "oagents.agent.type";
    public const string EventTypeTag = "oagents.event.type";
    public const string OutcomeTag = "oagents.outcome";
    public const string ReasonTag = "oagents.dead_letter.reason";
    public const string OperationTag = "oagents.operation";

    // Seconds: handlers that call models take tens of seconds, and events can wait for minutes behind a retry.
    private static readonly double[] DurationBuckets = [0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60, 120, 300];
    private static readonly double[] AgeBuckets = [0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60, 300, 900, 3600];

    private readonly Counter<long> _handled;
    private readonly Histogram<double> _duration;
    private readonly Histogram<double> _age;
    private readonly Counter<long> _backpressured;
    private readonly Counter<long> _deadLetterOperations;
    private readonly Counter<long> _gaps;
    private readonly TimeProvider _time;

    // The agents that hold events of ordered topics, or wait for one, which the gauges read; and every agent type that has,
    // which they report as 0 when none does.
    private readonly ConcurrentDictionary<OrderedStreams, byte> _ordered = new();
    private readonly ConcurrentDictionary<string, byte> _orderedTypes = new(StringComparer.Ordinal);

    public OagentsInstruments(IMeterFactory meters, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(meters);
        ArgumentNullException.ThrowIfNull(time);
        _time = time;
        Meter = meters.Create(MeterName);
        _handled = Meter.CreateCounter<long>(
            "oagents.events.handled",
            "{event}",
            "Events whose handling ended: completed, retried later, or dead-lettered.");
        _duration = Meter.CreateHistogram(
            "oagents.handler.duration",
            "s",
            "How long handlers took, whatever their outcome.",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = DurationBuckets });
        _age = Meter.CreateHistogram(
            "oagents.events.age",
            "s",
            "How long events waited in their agent's inbox, from when they were due until their handler started.",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = AgeBuckets });
        _backpressured = Meter.CreateCounter<long>(
            "oagents.client.backpressure_retries",
            "{retry}",
            "Deliveries from clients that an agent's full inbox turned away, to retry later: an alarm, since each waits a second or more.");
        _deadLetterOperations = Meter.CreateCounter<long>(
            "oagents.dead_letters.operations",
            "{operation}",
            "Dead letters redriven or discarded.");
        _gaps = Meter.CreateCounter<long>(
            "oagents.ordered.gaps",
            "{gap}",
            "Gaps in ordered topics that closed: filled, when the missing event arrived, or timed_out, when the agent gave up on it.");
        Meter.CreateObservableGauge(
            "oagents.ordered.held",
            ObserveHeld,
            "{event}",
            "Events of ordered topics that active agents hold until the ones their senders numbered before them are done.");
        Meter.CreateObservableGauge(
            "oagents.ordered.gap_age",
            ObserveGapAge,
            "s",
            "How long the oldest gap in an active agent's ordered topics has waited for its missing event, by agent type.");
    }

    public Meter Meter { get; }

    public void Completed(string agentType, string eventType) =>
        _handled.Add(1, new(AgentTypeTag, agentType), new(EventTypeTag, eventType), new(OutcomeTag, "completed"));

    public void Retried(string agentType, string eventType) =>
        _handled.Add(1, new(AgentTypeTag, agentType), new(EventTypeTag, eventType), new(OutcomeTag, "retried"));

    // The reason is permanent, attempts_exhausted, no_handler, or unreadable for a payload that doesn't read.
    public void DeadLettered(string agentType, string? eventType, string reason) =>
        _handled.Add(1, new(AgentTypeTag, agentType), new(EventTypeTag, eventType ?? string.Empty), new(OutcomeTag, "dead_lettered"), new(ReasonTag, reason));

    public void HandlerDuration(string agentType, string eventType, TimeSpan duration) =>
        _duration.Record(duration.TotalSeconds, new(AgentTypeTag, agentType), new(EventTypeTag, eventType));

    public void Age(string agentType, string eventType, TimeSpan age) =>
        _age.Record(age > TimeSpan.Zero ? age.TotalSeconds : 0, new(AgentTypeTag, agentType), new(EventTypeTag, eventType));

    public void Backpressured(string agentType) => _backpressured.Add(1, new KeyValuePair<string, object?>(AgentTypeTag, agentType));

    // The operation is redrive or discard.
    public void DeadLetterOperation(string agentType, string operation) =>
        _deadLetterOperations.Add(1, new(AgentTypeTag, agentType), new(OperationTag, operation));

    // The outcome is filled or timed_out.
    public void Gap(string agentType, string outcome) => _gaps.Add(1, new(AgentTypeTag, agentType), new(OutcomeTag, outcome));

    /// <summary>Has the gauges read an agent's reorder buffer, while it holds events or waits for one.</summary>
    public void Track(OrderedStreams streams)
    {
        _orderedTypes.TryAdd(streams.AgentType, 0);
        _ordered.TryAdd(streams, 0);
    }

    public void Untrack(OrderedStreams streams) => _ordered.TryRemove(streams, out _);

    private IEnumerable<Measurement<long>> ObserveHeld()
    {
        var held = _orderedTypes.Keys.ToDictionary(type => type, _ => 0L, StringComparer.Ordinal);
        foreach (var streams in _ordered.Keys)
        {
            held[streams.AgentType] = held.GetValueOrDefault(streams.AgentType) + streams.HeldCount;
        }

        return held.Select(entry => new Measurement<long>(entry.Value, new KeyValuePair<string, object?>(AgentTypeTag, entry.Key)));
    }

    private IEnumerable<Measurement<double>> ObserveGapAge()
    {
        var now = _time.GetUtcNow();
        var ages = _orderedTypes.Keys.ToDictionary(type => type, _ => 0d, StringComparer.Ordinal);
        foreach (var streams in _ordered.Keys)
        {
            if (streams.OldestGap is { } since)
            {
                ages[streams.AgentType] = Math.Max(ages.GetValueOrDefault(streams.AgentType), Math.Max((now - since).TotalSeconds, 0));
            }
        }

        return ages.Select(entry => new Measurement<double>(entry.Value, new KeyValuePair<string, object?>(AgentTypeTag, entry.Key)));
    }
}
