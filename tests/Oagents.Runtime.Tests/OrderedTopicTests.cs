using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Oagents.Runtime.Tests.Agents;
using Oagents.Runtime.Tests.Hosting;
using Oagents.Testing;

namespace Oagents.Runtime.Tests;

/// <summary>
/// Ordered topics (ADR-0015): each sender's events reach their receiver's handlers in the order the sender staged them,
/// whatever order durable messaging delivers them in. Gaps time out after 2 seconds here.
/// </summary>
public sealed class OrderedTopicTests(OrderedClusterFixture fixture) : IClassFixture<OrderedClusterFixture>
{
    private AgentCluster Cluster => fixture.Cluster;

    private IDeadLetters DeadLetters => Cluster.Client.ServiceProvider.GetRequiredService<IDeadLetters>();

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AnOrderedTopicsEventsAreHandledInTheOrderTheirSenderStagedThem()
    {
        // One delivery in seven fails once, as in spike S2: its retry arrives after the deliveries staged after it.
        var failed = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        using var withholding = Cluster.Deliveries.Withhold(delivery =>
            (delivery.Receiver == Recorder("in-order") || delivery.Receiver == Recorder("unordered"))
            && Number(delivery.Event) % 7 == 3
            && failed.TryAdd($"{delivery.Receiver} {delivery.Event.Id}", true));
        using var metrics = new MetricRecorder(Cluster.Test);

        await Cluster.Agents.SendAsync(new AgentId("sequencer", "s-1"), new Reminded("step 1 40 in-order"), CancellationToken);
        await Cluster.Agents.SendAsync(new AgentId("sequencer", "s-1"), new Reminded("tick 1 40 unordered"), CancellationToken);

        var steps = await Eventually.ReadAsync(() => Probe("in-order").GetHandledAsync(), handled => handled.Length == 40, cancellationToken: CancellationToken);
        Assert.Equal(Enumerable.Range(1, 40).Select(number => $"step {number}"), steps);

        // The same events on an unordered topic are handled as they arrive: the failed ones after some that followed them.
        var ticks = await Eventually.ReadAsync(() => Probe("unordered").GetHandledAsync(), handled => handled.Length == 40, cancellationToken: CancellationToken);
        Assert.Equal(Enumerable.Range(1, 40).Select(number => $"tick {number}"), ticks.OrderBy(tick => int.Parse(tick[5..], CultureInfo.InvariantCulture)));
        Assert.NotEqual(Enumerable.Range(1, 40).Select(number => $"tick {number}"), ticks);

        // The ordered recorder held the events that came early, and every gap they waited at filled.
        Assert.Contains(Cluster.Journals.Of(new AgentId("recorder", "in-order")).Entries, change => change.State == "oagents.ordered.held");
        Assert.NotEmpty(metrics.Of("oagents.ordered.gaps", ("oagents.outcome", "filled")));
        Assert.Empty(metrics.Of("oagents.ordered.gaps", ("oagents.outcome", "timed_out")));
        Assert.Empty(await DeadLetters.GetAsync(new AgentId("recorder", "in-order"), CancellationToken));
        Assert.Equal(0, HeldIn(Cluster.Journals.Of(new AgentId("recorder", "in-order"))).Now);
    }

    [Fact]
    public async Task AGapThatTimesOutIsDeadLetteredAndTheAgentGoesOn()
    {
        var released = 0;
        var recorder = new AgentId("recorder", "gap");
        var sequencer = new AgentId("sequencer", "s-gap");
        using var withholding = Cluster.Deliveries.Withhold(delivery =>
            Volatile.Read(ref released) == 0 && delivery.Receiver == recorder && delivery.Event.Type == EventTypes.StepTaken && Number(delivery.Event) == 2);
        using var metrics = new MetricRecorder(Cluster.Test);

        await Cluster.Agents.SendAsync(sequencer, new Reminded("step 1 4 gap"), CancellationToken);

        // The recorder holds 3 and 4 while it waits for 2, and the gauges show them, and how long it waited.
        Assert.Equal(["step 1"], await Eventually.ReadAsync(() => Probe("gap").GetHandledAsync(), handled => handled.Length > 0, cancellationToken: CancellationToken));
        var held = await Eventually.ReadAsync(
            () => Task.FromResult(metrics.Observe("oagents.ordered.held", ("oagents.agent.type", "recorder"))),
            measurements => measurements.Any(measurement => measurement.Value == 2), cancellationToken: CancellationToken);
        Assert.Contains(held, measurement => measurement.Value == 2);
        Assert.Contains(metrics.Observe("oagents.ordered.gap_age", ("oagents.agent.type", "recorder")), measurement => measurement.Value > 0);

        // Once its gap times out, it gives up on 2, and handles the events it held, in order.
        Assert.Equal(["step 1", "step 3", "step 4"], await Eventually.ReadAsync(() => Probe("gap").GetHandledAsync(), handled => handled.Length == 3, cancellationToken: CancellationToken));
        var missing = Assert.Single(await DeadLetters.GetAsync(recorder, CancellationToken));
        Assert.Equal(DeadLetterKind.Missing, missing.Kind);
        Assert.Equal(sequencer, missing.Sender);
        Assert.Null(missing.Event);
        Assert.Contains("Event 2 of the ordered events that 'sequencer/s-gap' sends agent 'recorder/gap' never arrived", missing.Reason, StringComparison.Ordinal);
        Assert.Single(metrics.Of("oagents.ordered.gaps", ("oagents.agent.type", "recorder"), ("oagents.outcome", "timed_out")));
        Assert.All(metrics.Observe("oagents.ordered.held", ("oagents.agent.type", "recorder")), measurement => Assert.Equal(0, measurement.Value));
        Assert.All(metrics.Observe("oagents.ordered.gap_age", ("oagents.agent.type", "recorder")), measurement => Assert.Equal(0, measurement.Value));
        await Assert.ThrowsAsync<InvalidOperationException>(() => DeadLetters.RedriveAsync(recorder, missing.Id, CancellationToken).AsTask());

        // When 2 arrives after all, it's late: dead-lettered, and redriving it handles it out of order.
        Interlocked.Exchange(ref released, 1);
        var letters = await Eventually.ReadAsync(() => DeadLetters.GetAsync(recorder, CancellationToken).AsTask(), letters => letters.Count == 2, TimeSpan.FromSeconds(30), cancellationToken: CancellationToken);
        var late = Assert.Single(letters, letter => letter.Kind == DeadLetterKind.Unhandled);
        Assert.Equal(new Step(2), late.Event?.GetData(TestJsonContext.Default.Step));
        Assert.Contains("gave up waiting for event", late.Reason, StringComparison.Ordinal);
        Assert.Single(metrics.Of("oagents.events.handled", ("oagents.agent.type", "recorder"), ("oagents.dead_letter.reason", "late")));
        Assert.True(await DeadLetters.RedriveAsync(recorder, late.Id, CancellationToken));
        Assert.Equal(["step 1", "step 3", "step 4", "step 2"], await Eventually.ReadAsync(() => Probe("gap").GetHandledAsync(), handled => handled.Length == 4, cancellationToken: CancellationToken));

        // The missing events' dead letter can be discarded.
        Assert.True(await DeadLetters.DiscardAsync(recorder, missing.Id, CancellationToken));
        Assert.Empty(await DeadLetters.GetAsync(recorder, CancellationToken));
    }

    [Fact]
    public async Task AGapThatOpensAfterAnotherClosedTimesOutToo()
    {
        // Steps 1 and 3 never arrive: 2, then 4, each comes while the recorder has nothing in hand, and starts a gap's timer.
        var recorder = new AgentId("recorder", "gaps");
        using var withholding = Cluster.Deliveries.Withhold(delivery =>
            delivery.Receiver == recorder && delivery.Event.Type == EventTypes.StepTaken && Number(delivery.Event) % 2 == 1);

        await Cluster.Agents.SendAsync(new AgentId("sequencer", "s-gaps"), new Reminded("step 1 2 gaps"), CancellationToken);
        Assert.Equal(["step 2"], await Eventually.ReadAsync(() => Probe("gaps").GetHandledAsync(), handled => handled.Length > 0, cancellationToken: CancellationToken));

        await Cluster.Agents.SendAsync(new AgentId("sequencer", "s-gaps"), new Reminded("step 3 4 gaps"), CancellationToken);
        Assert.Equal(["step 2", "step 4"], await Eventually.ReadAsync(() => Probe("gaps").GetHandledAsync(), handled => handled.Length == 2, cancellationToken: CancellationToken));
        var missing = (await DeadLetters.GetAsync(recorder, CancellationToken)).Where(letter => letter.Kind == DeadLetterKind.Missing).ToList();
        Assert.Equal(2, missing.Count);
        Assert.Contains(missing, letter => letter.Reason.StartsWith("Event 1 of", StringComparison.Ordinal));
        Assert.Contains(missing, letter => letter.Reason.StartsWith("Event 3 of", StringComparison.Ordinal));

        // When 1 and 3 arrive after all, both are late: waiting for them keeps them out of the other tests' metrics.
        withholding.Dispose();
        var letters = await Eventually.ReadAsync(
            () => DeadLetters.GetAsync(recorder, CancellationToken).AsTask(),
            letters => letters.Count(letter => letter.Kind == DeadLetterKind.Unhandled) == 2,
            TimeSpan.FromSeconds(30), cancellationToken: CancellationToken);
        Assert.Equal([1, 3], letters.Where(letter => letter.Kind == DeadLetterKind.Unhandled).Select(letter => letter.Event!.GetData(TestJsonContext.Default.Step)!.Number).Order());
    }

    [Fact]
    public async Task AnEventThatItsHandlerRetriesHoldsTheLaterOnesBackWithoutAGap()
    {
        // Step 3 arrives after 4 and 5, which start a gap. Then it fails three attempts, which wait 1, 2 and 4 seconds:
        // longer than a gap waits, but the event isn't missing.
        var withheld = 0;
        using var withholding = Cluster.Deliveries.Withhold(delivery =>
            delivery.Receiver == Recorder("retried") && Number(delivery.Event) == 3 && Interlocked.Exchange(ref withheld, 1) == 0);
        Cluster.Hooks.FailingSteps["retried 3"] = 3;
        await Cluster.Agents.SendAsync(new AgentId("sequencer", "s-retried"), new Reminded("step 1 5 retried"), CancellationToken);

        var handled = await Eventually.ReadAsync(() => Probe("retried").GetHandledAsync(), handled => handled.Length == 5, TimeSpan.FromSeconds(30), cancellationToken: CancellationToken);
        Assert.Equal(Enumerable.Range(1, 5).Select(number => $"step {number}"), handled);
        Assert.Empty(await DeadLetters.GetAsync(new AgentId("recorder", "retried"), CancellationToken));
    }

    [Fact]
    public async Task AnEventThatsDeadLetteredLetsTheOnesAfterItGo()
    {
        // Step 2 can never be taken: once it's dead-lettered, the recorder goes on, without waiting for a gap to time out.
        Cluster.Hooks.FailingSteps["dead 2"] = -1;
        using var metrics = new MetricRecorder(Cluster.Test);
        await Cluster.Agents.SendAsync(new AgentId("sequencer", "s-dead"), new Reminded("step 1 4 dead"), CancellationToken);

        Assert.Equal(["step 1", "step 3", "step 4"], await Eventually.ReadAsync(() => Probe("dead").GetHandledAsync(), handled => handled.Length == 3, cancellationToken: CancellationToken));
        var letter = Assert.Single(await DeadLetters.GetAsync(new AgentId("recorder", "dead"), CancellationToken));
        Assert.Equal((DeadLetterKind.Unhandled, new Step(2)), (letter.Kind, letter.Event?.GetData(TestJsonContext.Default.Step)));
        Assert.Empty(metrics.Of("oagents.ordered.gaps", ("oagents.agent.type", "recorder"), ("oagents.outcome", "timed_out")));
    }

    [Fact]
    public async Task AScheduledEventOfAnOrderedTopicIsntNumbered()
    {
        // Step 1 is due 3 seconds after step 2 is sent: each is handled at its time, and neither waits for the other.
        await Cluster.Agents.SendAsync(new AgentId("sequencer", "s-scheduled"), new Reminded("later-step 1 1 scheduled"), CancellationToken);
        await Cluster.Agents.SendAsync(new AgentId("sequencer", "s-scheduled"), new Reminded("step 2 2 scheduled"), CancellationToken);

        Assert.Equal(["step 2"], await Eventually.ReadAsync(() => Probe("scheduled").GetHandledAsync(), handled => handled.Length > 0, cancellationToken: CancellationToken));
        Assert.Equal(["step 2", "step 1"], await Eventually.ReadAsync(() => Probe("scheduled").GetHandledAsync(), handled => handled.Length == 2, cancellationToken: CancellationToken));
        Assert.Empty(await DeadLetters.GetAsync(new AgentId("recorder", "scheduled"), CancellationToken));
    }

    /// <summary>How many events an agent's journal holds now, and the most it held at once.</summary>
    internal static (int Now, int Most) HeldIn(RecordedJournal journal)
    {
        var held = new HashSet<string>(StringComparer.Ordinal);
        var most = 0;
        foreach (var change in journal.Entries.Where(change => change.State == "oagents.ordered.held"))
        {
            _ = change.Change[0].GetString() switch
            {
                "set" => held.Add(change.Change[1].GetString()!),
                "remove" => held.Remove(change.Change[1].GetString()!),
                _ => false,
            };
            most = Math.Max(most, held.Count);
        }

        return (held.Count, most);
    }

    private static int Number(AgentEvent @event) => @event.Type switch
    {
        EventTypes.StepTaken => @event.GetData(TestJsonContext.Default.Step)!.Number,
        EventTypes.TickCounted => @event.GetData(TestJsonContext.Default.Tick)!.Number,
        _ => 0,
    };

    private static AgentId Recorder(string key) => new("recorder", key);

    private IRecorderProbe Probe(string key) => Cluster.Client.GetGrain<IRecorderProbe>(key);
}
