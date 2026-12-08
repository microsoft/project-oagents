using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace Oagents.Runtime;

/// <summary>
/// Oagents' metrics, on the <c>Oagents.Runtime</c> meter. They carry the agent type and the event type, which Orleans'
/// messaging metrics can't: those see a grain type, the same for every declarative agent.
/// </summary>
internal sealed class OagentsInstruments
{
    public const string MeterName = Hosting.OagentsTelemetry.MeterName;
    public const string AgentTypeTag = "oagents.agent.type";
    public const string EventTypeTag = "oagents.event.type";
    public const string OutcomeTag = "oagents.outcome";
    public const string ReasonTag = "oagents.dead_letter.reason";
    public const string OperationTag = "oagents.operation";
    public const string StageTag = "oagents.ephemeral.stage";
    public const string DropReasonTag = "oagents.ephemeral.reason";
    public const string RequestTypeTag = "oagents.request.type";
    public const string UpcastToTag = "oagents.event.upcast_to";
    public const string FromVersionTag = "oagents.state.from_version";
    public const string ToVersionTag = "oagents.state.to_version";
    public const string DecisionTag = "oagents.interception.decision";
    public const string ByTag = "oagents.interception.by";

    /// <summary>Where a silo publishes its agents' events of ephemeral topics, after their turns.</summary>
    public const string PublishStage = "publish";

    /// <summary>Where a silo delivers ephemeral topics' events to their subscribers.</summary>
    public const string DispatchStage = "dispatch";

    /// <summary>Where a process reads ephemeral topics' events for a watch.</summary>
    public const string WatchStage = "watch";

    // Seconds: handlers that call models take tens of seconds, and events can wait for minutes behind a retry.
    private static readonly double[] DurationBuckets = [0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60, 120, 300];
    private static readonly double[] AgeBuckets = [0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60, 300, 900, 3600];

    private readonly Counter<long> _published;
    private readonly Counter<long> _handled;
    private readonly Counter<long> _upcast;
    private readonly Counter<long> _migrated;
    private readonly Counter<long> _refused;
    private readonly Histogram<double> _duration;
    private readonly Histogram<double> _age;
    private readonly Counter<long> _backpressured;
    private readonly Counter<long> _deadLetterOperations;
    private readonly Counter<long> _gaps;
    private readonly Counter<long> _ephemeralPublished;
    private readonly Counter<long> _ephemeralDropped;
    private readonly Counter<long> _requests;
    private readonly Histogram<double> _requestDuration;
    private readonly Histogram<double> _requestWait;
    private readonly UpDownCounter<long> _overdueRequests;
    private readonly Counter<long> _scheduleOccurrences;
    private readonly Counter<long> _interceptions;

    // The agents that hold events of ordered topics, or wait for one, which the gauges read; and every agent type that has,
    // which they report as 0 when none does.
    private readonly ConcurrentDictionary<OrderedStreams, byte> _ordered = new();
    private readonly ConcurrentDictionary<string, byte> _orderedTypes = new(StringComparer.Ordinal);

    public OagentsInstruments(IMeterFactory meters)
    {
        ArgumentNullException.ThrowIfNull(meters);
        Meter = meters.Create(MeterName, OagentsActivities.Version);
        _published = Meter.CreateCounter<long>(
            "oagents.events.published",
            "{event}",
            "Events that agents' turns committed and clients delivered, by operation, publish or send: each once, however many agents get it, and however often a turn stages it. A turn's count as it commits, those that the agent sends itself included, and a client's once every receiving agent's inbox, or the event's stream or ephemeral transport, has the event.");
        _handled = Meter.CreateCounter<long>(
            "oagents.events.handled",
            "{event}",
            "Events whose handling ended: completed, retried later, dropped by an interceptor before their handler, or dead-lettered.");
        _upcast = Meter.CreateCounter<long>(
            "oagents.events.upcast",
            "{event}",
            "Events that agents handled as a later version of their type, through upcasters: while an event type has some, its events remain.");
        _migrated = Meter.CreateCounter<long>(
            "oagents.state.migrated",
            "{activation}",
            "Activations that migrated their agent's state to its class's version: a new agent's too, from version 0, until its first journal write.");
        _refused = Meter.CreateCounter<long>(
            "oagents.state.refused",
            "{activation}",
            "Activations that failed because a later release had written their agent's state: their events wait for a silo of that release.");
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
        _ephemeralPublished = Meter.CreateCounter<long>(
            "oagents.ephemeral.published",
            "{event}",
            "Events of ephemeral topics that this process handed to their transport: its agents', after their turns, and its clients'.");
        _ephemeralDropped = Meter.CreateCounter<long>(
            "oagents.ephemeral.dropped",
            "{event}",
            "Events of ephemeral topics that this process dropped where it saw them: as it published its agents', as it delivered them to subscribers, or as it read them for a watch. A delivery that failed may have arrived.");
        _requests = Meter.CreateCounter<long>(
            "oagents.requests.answered",
            "{request}",
            "Requests that agents took up, by how it ended: answered, no_handler, unreadable, denied, failed, unavailable or cancelled.");
        _requestDuration = Meter.CreateHistogram(
            "oagents.request.duration",
            "s",
            "How long agents took to answer requests, from their arrival, the wait for the agent's turn included.",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = DurationBuckets });
        _requestWait = Meter.CreateHistogram(
            "oagents.request.wait",
            "s",
            "How long requests waited for their agent's turn, while its handlers ran: an alarm when it nears the requests' deadline.",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = DurationBuckets });
        _overdueRequests = Meter.CreateUpDownCounter<long>(
            "oagents.requests.overdue",
            "{request}",
            "Request handlers that run on after their requests gave up on them, as they didn't stop when cancelled: one keeps its agent's turn until it returns, and one that doesn't return within another deadline restarts its agent.");
        _scheduleOccurrences = Meter.CreateCounter<long>(
            "oagents.schedule.occurrences",
            "{occurrence}",
            "Occurrences of agents' schedules: triggered, when the runtime sent the agent the occurrence's event, or discarded, when the agent cancelled the schedule or set it again before it handled the event.");
        _interceptions = Meter.CreateCounter<long>(
            "oagents.interceptions",
            "{operation}",
            "Operations that interceptors and policies didn't let through as they were, by operation (publish, send, ask, receive or subscribe), decision (replace, drop or deny), and the policy or interceptor that decided: the agent type is the sender's, the receiver's, or the subscription's, and none for a client.");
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

    /// <summary>Counts an event that an agent's turn committed or a client delivered: the agent type is none for a client.</summary>
    public void Published(string? agentType, string eventType, string operation) =>
        _published.Add(1, new(AgentTypeTag, agentType ?? string.Empty), new(EventTypeTag, eventType), new(OperationTag, operation));

    public void Completed(string agentType, string eventType) =>
        _handled.Add(1, new(AgentTypeTag, agentType), new(EventTypeTag, eventType), new(OutcomeTag, "completed"));

    public void Retried(string agentType, string eventType) =>
        _handled.Add(1, new(AgentTypeTag, agentType), new(EventTypeTag, eventType), new(OutcomeTag, "retried"));

    // The reason is permanent, attempts_exhausted, no_handler, denied by a policy or an interceptor where the agent received the
    // event, or unreadable for a payload that doesn't read.
    public void DeadLettered(string agentType, string? eventType, string reason) =>
        _handled.Add(1, new(AgentTypeTag, agentType), new(EventTypeTag, eventType ?? string.Empty), new(OutcomeTag, "dead_lettered"), new(ReasonTag, reason));

    /// <summary>Counts an event that an interceptor dropped before its handler: the agent is done with it.</summary>
    public void Dropped(string agentType, string eventType) =>
        _handled.Add(1, new(AgentTypeTag, agentType), new(EventTypeTag, eventType), new(OutcomeTag, "dropped"));

    /// <summary>Counts an operation that an interceptor or a policy replaced, dropped or denied.</summary>
    public void Intercepted(string operation, InterceptionDecision decision, string by, string? agentType, string eventType) =>
        _interceptions.Add(
            1,
            new(OperationTag, operation),
            new(DecisionTag, decision switch
            {
                InterceptionDecision.Replace => "replace",
                InterceptionDecision.Drop => "drop",
                _ => "deny",
            }),
            new(ByTag, by),
            new(AgentTypeTag, agentType ?? string.Empty),
            new(EventTypeTag, eventType));

    /// <summary>Counts an event that an agent handled as a later version of its type.</summary>
    public void Upcast(string agentType, string eventType, string upcastTo) =>
        _upcast.Add(1, new(AgentTypeTag, agentType), new(EventTypeTag, eventType), new(UpcastToTag, upcastTo));

    public void StateMigrated(string agentType, int from, int to) =>
        _migrated.Add(1, new(AgentTypeTag, agentType), new(FromVersionTag, from), new(ToVersionTag, to));

    public void StateRefused(string agentType) => _refused.Add(1, new KeyValuePair<string, object?>(AgentTypeTag, agentType));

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

    public void ScheduleOccurrence(string agentType, string outcome) => _scheduleOccurrences.Add(1, new(AgentTypeTag, agentType), new(OutcomeTag, outcome));

    public void EphemeralPublished(string eventType) => _ephemeralPublished.Add(1, new KeyValuePair<string, object?>(EventTypeTag, eventType));

    // The stage is publish, dispatch or watch. The event type is one that the process declares ephemeral, or none: a message's
    // type from outside, which could be anything, isn't a tag's value.
    public void EphemeralDropped(string stage, string reason, string? eventType, long count = 1) =>
        _ephemeralDropped.Add(count, new(StageTag, stage), new(DropReasonTag, reason), new(EventTypeTag, eventType ?? string.Empty));

    // The request type is a registered one, or none: an unknown request's type, which could be anything, isn't a tag's value.
    public void Answered(string agentType, string? requestType, string outcome, TimeSpan duration)
    {
        KeyValuePair<string, object?>[] tags = [new(AgentTypeTag, agentType), new(RequestTypeTag, requestType ?? string.Empty), new(OutcomeTag, outcome)];
        _requests.Add(1, tags);
        _requestDuration.Record(duration.TotalSeconds, tags);
    }

    public void RequestWait(string agentType, string requestType, TimeSpan wait) =>
        _requestWait.Record(wait.TotalSeconds, new(AgentTypeTag, agentType), new(RequestTypeTag, requestType));

    public void Overdue(string agentType, string requestType, long change) =>
        _overdueRequests.Add(change, new(AgentTypeTag, agentType), new(RequestTypeTag, requestType));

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
        var ages = _orderedTypes.Keys.ToDictionary(type => type, _ => 0d, StringComparer.Ordinal);
        foreach (var streams in _ordered.Keys)
        {
            if (streams.OldestGapAge is { } age)
            {
                ages[streams.AgentType] = Math.Max(ages.GetValueOrDefault(streams.AgentType), Math.Max(age.TotalSeconds, 0));
            }
        }

        return ages.Select(entry => new Measurement<double>(entry.Value, new KeyValuePair<string, object?>(AgentTypeTag, entry.Key)));
    }
}
