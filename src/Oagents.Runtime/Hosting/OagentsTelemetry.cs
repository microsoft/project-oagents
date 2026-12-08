namespace Oagents.Hosting;

/// <summary>
/// The names of Oagents' telemetry, which an OpenTelemetry configuration adds: the activity source of its spans and the
/// meter of its metrics, both <c>Oagents.Runtime</c>.
/// </summary>
/// <example>
/// <code>
/// builder.Services.AddOpenTelemetry()
///     .WithTracing(tracing => tracing.AddSource(OagentsTelemetry.ActivitySourceName))
///     .WithMetrics(metrics => metrics.AddMeter(OagentsTelemetry.MeterName));
/// </code>
/// </example>
public static class OagentsTelemetry
{
    /// <summary>
    /// The name of the activity source of Oagents' spans, <c>Oagents.Runtime</c>: the events that agents and clients publish
    /// and send, the requests that they ask, and agents' handling of events and answering of requests. An event that the
    /// runtime creates from a payload carries the span that published or sent it in its <c>traceparent</c>, and the span of
    /// its handling is that span's child, so the events that a chain of agents' turns cause are one trace.
    /// </summary>
    public const string ActivitySourceName = "Oagents.Runtime";

    /// <summary>
    /// The name of the meter of Oagents' metrics, <c>Oagents.Runtime</c>: events published, handled and dead-lettered, handler
    /// durations, requests, schedules, interceptions, ordered and ephemeral topics, labeled by agent type and event type.
    /// </summary>
    public const string MeterName = "Oagents.Runtime";
}
