using System.Diagnostics;
using System.Globalization;
using Oagents.Hosting;
using Oagents.Runtime.Tests.Agents;
using Oagents.Runtime.Tests.Hosting;
using Oagents.Testing;

namespace Oagents.Runtime.Tests;

/// <summary>
/// What Oagents' spans cost (P1-11): events that a client sends agents, delivered per second, with no listener on the activity
/// source, with one that samples no span, and with one that records them all. <c>OAGENTS_BENCH=1</c> measures, in Release,
/// and <c>OAGENTS_BENCH_OUT</c> names a file to append the table to.
/// </summary>
public sealed class TelemetryBenchmarks(ITestOutputHelper output)
{
    private static readonly bool Measuring = Environment.GetEnvironmentVariable("OAGENTS_BENCH") == "1";

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    private enum Tracing
    {
        None,
        Unsampled,
        Recorded,
    }

    [Fact]
    public async Task SpansCostLittleOfADelivery()
    {
        Assert.SkipUnless(Measuring, "Measures with OAGENTS_BENCH=1: it starts twelve clusters.");
        const int Events = 10_000;
        const int Rounds = 3;
        Tracing[] cases = [Tracing.None, Tracing.Unsampled, Tracing.Recorded];

        // A round of each warms the process up, and isn't counted; then they alternate, since a run varies with the machine.
        foreach (var tracing in cases)
        {
            await DeliverAsync(Events, tracing);
        }

        var rates = cases.ToDictionary(tracing => tracing, _ => new List<double>());
        for (var round = 0; round < Rounds; round++)
        {
            foreach (var tracing in cases)
            {
                rates[tracing].Add(await DeliverAsync(Events, tracing));
            }
        }

        var table = string.Create(
            CultureInfo.InvariantCulture,
            $"""
            | A client sends {Events:N0} events to 20 agents, 64 at a time | Deliveries/s, median | Rounds |
            |---|--:|---|
            {Row("No listener", rates[Tracing.None])}
            {Row("A listener that samples no span", rates[Tracing.Unsampled])}
            {Row("A listener that records every span: the client's send and the agent's handling", rates[Tracing.Recorded])}

            """);
        output.WriteLine(table);
        if (Environment.GetEnvironmentVariable("OAGENTS_BENCH_OUT") is { Length: > 0 } file)
        {
            File.AppendAllText(file, table + Environment.NewLine);
        }
    }

    private static string Row(string name, List<double> rates) => string.Create(
        CultureInfo.InvariantCulture,
        $"| {name} | {rates.Order().ElementAt(rates.Count / 2):N0} | {string.Join(", ", rates.Select(rate => rate.ToString("N0", CultureInfo.InvariantCulture)))} |");

    // The events are created from payloads, which carry their send's span, to stateless agents that send nothing on.
    private static async Task<double> DeliverAsync(int events, Tracing tracing)
    {
        await using var cluster = await AgentCluster.StartAsync(CancellationToken);
        using var metrics = new MetricRecorder(cluster.Test);

        // A first event activates each agent.
        await SendAsync(cluster, 20);
        await HandledAsync(metrics, 20);

        long spans = 0;
        using var listener = tracing == Tracing.None ? null : new ActivityListener
        {
            ShouldListenTo = source => source.Name == OagentsTelemetry.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                tracing == Tracing.Recorded ? ActivitySamplingResult.AllDataAndRecorded : ActivitySamplingResult.None,
            ActivityStopped = _ => Interlocked.Increment(ref spans),
        };
        if (listener is not null)
        {
            ActivitySource.AddActivityListener(listener);
        }

        var started = Stopwatch.GetTimestamp();
        await SendAsync(cluster, events);
        await HandledAsync(metrics, 20 + events);
        var rate = events / Stopwatch.GetElapsedTime(started).TotalSeconds;

        // Each event's send and its handling, whose span ends just after its handling is counted.
        if (tracing == Tracing.Recorded)
        {
            Assert.True(
                await Eventually.ReadAsync(() => Task.FromResult(Interlocked.Read(ref spans)), count => count >= 2L * events, cancellationToken: CancellationToken) >= 2L * events,
                $"The listener saw {Interlocked.Read(ref spans)} spans of {events} events.");
        }
        else
        {
            Assert.Equal(0, Interlocked.Read(ref spans));
        }

        return rate;
    }

    private static Task SendAsync(AgentCluster cluster, int events) =>
        Parallel.ForEachAsync(
            Enumerable.Range(0, events),
            new ParallelOptions { MaxDegreeOfParallelism = 64, CancellationToken = CancellationToken },
            async (i, cancellationToken) => await cluster.Agents.SendAsync(
                new AgentId("hop", string.Create(CultureInfo.InvariantCulture, $"bench-{i % 20}")), new Reminded(string.Empty), cancellationToken));

    private static async Task HandledAsync(MetricRecorder metrics, int events) =>
        Assert.True(
            await Eventually.ReadAsync(
                () => Task.FromResult(metrics.Of("oagents.events.handled", ("oagents.agent.type", "hop"), ("oagents.outcome", "completed")).Length),
                handled => handled >= events,
                TimeSpan.FromMinutes(5),
                CancellationToken) >= events,
            $"The agents didn't handle {events} events within 5 minutes.");
}
