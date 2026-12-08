using System.Collections.Concurrent;
using System.Diagnostics;
using Oagents.Hosting;
using Oagents.Testing;

namespace Oagents.Runtime.Tests.Hosting;

/// <summary>
/// Records Oagents' spans of the traces that a test starts, or tracks, and samples no others: every cluster in the test process
/// has the one activity source, so a span of another test's is dropped where it starts, which leaves its events as they'd be
/// without telemetry. But it samples any span of the runtime's own agents, which should have none, wherever it starts.
/// </summary>
public sealed class SpanRecorder : IDisposable
{
    private const string TestSourceName = "Oagents.Runtime.Tests";

    private static readonly ActivitySource TestSource = new(TestSourceName);

    private readonly ConcurrentDictionary<ActivityTraceId, byte> _traces = new();
    private readonly ConcurrentQueue<Activity> _stopped = new();
    private readonly ActivityListener _listener;

    public SpanRecorder()
    {
        _listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name is OagentsTelemetry.ActivitySourceName or TestSourceName,
            Sample = Sample,
            ActivityStopped = activity =>
            {
                if (activity.Source.Name == OagentsTelemetry.ActivitySourceName)
                {
                    _stopped.Enqueue(activity);
                }
            },
        };
        ActivitySource.AddActivityListener(_listener);
    }

    /// <summary>
    /// Starts a trace of the test's own, current until it's disposed, whose Oagents spans the recorder keeps; or, untracked,
    /// whose Oagents spans it doesn't sample.
    /// </summary>
    public Activity StartTrace(bool tracked = true)
    {
        var root = TestSource.StartActivity("test") ?? throw new InvalidOperationException("The test's activity source has no listener.");
        if (tracked)
        {
            Track(root.TraceId);
        }

        return root;
    }

    /// <summary>Keeps the Oagents spans of a trace that started elsewhere, such as one that an event carries in.</summary>
    public void Track(ActivityTraceId trace) => _traces.TryAdd(trace, 0);

    /// <summary>Gets the Oagents spans of a trace that have ended, in the order that they did.</summary>
    public Activity[] Of(ActivityTraceId trace) => [.. _stopped.Where(span => span.TraceId == trace)];

    /// <summary>Gets every Oagents span that the recorder sampled and that has ended, in the order that they did.</summary>
    public Activity[] All => [.. _stopped];

    /// <summary>Waits until a trace has as many spans as expected, and a moment longer for any more, and returns them.</summary>
    public async Task<Activity[]> WaitAsync(ActivityTraceId trace, int count, TimeSpan? timeout = null)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await Eventually.ReadAsync(() => Task.FromResult(Of(trace)), spans => spans.Length >= count, timeout, cancellationToken);
        await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
        var spans = Of(trace);
        Assert.True(
            spans.Length == count,
            $"Trace {trace} has {spans.Length} spans, not {count}: {string.Join(", ", spans.Select(span => span.DisplayName))}.");
        return spans;
    }

    public void Dispose() => _listener.Dispose();

    private ActivitySamplingResult Sample(ref ActivityCreationOptions<ActivityContext> options) =>
        options.Source.Name == TestSourceName || _traces.ContainsKey(options.TraceId) || OfTheRuntimesAgents(options.Tags)
            ? ActivitySamplingResult.AllDataAndRecorded
            : ActivitySamplingResult.None;

    // The agent type that samplers see, as a span starts, of one of the runtime's own agents, which carry stream topics' events.
    private static bool OfTheRuntimesAgents(IEnumerable<KeyValuePair<string, object?>>? tags) =>
        tags?.Any(tag => tag is { Key: "oagents.agent.type", Value: string type } && type.StartsWith("oagents.streams.", StringComparison.Ordinal)) == true;
}
