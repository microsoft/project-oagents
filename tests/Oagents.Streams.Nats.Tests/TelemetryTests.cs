using System.Diagnostics;
using Oagents.Runtime.Tests.Hosting;
using Oagents.Testing;
using static Oagents.Streams.Nats.Tests.Kit;

namespace Oagents.Streams.Nats.Tests;

/// <summary>
/// The trace context of stream topics' and ephemeral topics' events, which goes with them through NATS: each subscriber's
/// handling is a child of the span that published the event, and the runtime's own agents, which carry it, have no spans.
/// </summary>
public sealed class TelemetryTests
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AStreamTopicsEventCarriesItsTraceThroughTheStream()
    {
        await NatsServer.SkipUnlessAvailableAsync();
        await using var streams = new TestStreams();
        await using var cluster = await Cluster(streams).StartAsync(CancellationToken);
        using var metrics = new MetricRecorder(cluster);
        using var spans = new SpanRecorder();
        ActivityContext root;
        using (var test = spans.StartTrace())
        {
            root = test.Context;
            await cluster.Agents.SendAsync(new AgentId("sensor", "traced"), new Sampled(0, 1), CancellationToken);
        }

        // The sensor's reading goes to the stream's publisher and through the stream to its dispatcher, which have no spans,
        // and from it to both subscribers, whose handling of it, and their tallies' sends and handling, are the trace's too.
        var trace = await spans.WaitAsync(root.TraceId, 9, TimeSpan.FromSeconds(30));
        var publish = Assert.Single(trace, span => span.DisplayName == $"oagents.publish {MeasuredType}");
        Assert.Equal(["audit/traced", "tally/traced"], SubscribersOf(trace, publish));
        Assert.DoesNotContain(spans.All, span => Tag(span, "oagents.agent.type")?.StartsWith("oagents.", StringComparison.Ordinal) == true);

        // The reading counts once, as the sensor published it, and not again as the runtime's agents carry it.
        Assert.Equal(
            ["audit send", "client send", "sensor publish", "tally send"],
            metrics.Of("oagents.events.published")
                .Select(measurement => $"{(measurement.Tag("oagents.agent.type") is { Length: > 0 } agent ? agent : "client")} {measurement.Tag("oagents.operation")}")
                .Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task AnEphemeralTopicsEventCarriesItsTraceThroughNats()
    {
        await NatsServer.SkipUnlessAvailableAsync();
        await using var streams = new TestStreams();
        await using var cluster = await EphemeralCluster(streams).StartAsync(CancellationToken);
        using var spans = new SpanRecorder();
        ActivityContext root;
        using (var test = spans.StartTrace())
        {
            root = test.Context;
            await cluster.Agents.SendAsync(new AgentId("runner", "traced"), new ProgressRequested(1), CancellationToken);
        }

        // The runner's progress goes out once its turn commits, through core NATS, to its subscriber; and its tally to its sink.
        var trace = await spans.WaitAsync(root.TraceId, 8, TimeSpan.FromSeconds(30));
        var publish = Assert.Single(trace, span => span.DisplayName == $"oagents.publish {ProgressedType}");
        Assert.Equal(["progress/traced"], SubscribersOf(trace, publish));
    }

    private static string? Tag(Activity span, string name) => span.GetTagItem(name)?.ToString();

    private static string[] SubscribersOf(Activity[] trace, Activity publish) =>
        [.. trace.Where(span => span.ParentSpanId == publish.SpanId).Select(span => $"{Tag(span, "oagents.agent.type")}/{Tag(span, "oagents.agent.key")}").Order(StringComparer.Ordinal)];
}
