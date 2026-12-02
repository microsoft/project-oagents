using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.AI;
using Orleans.Durable.Tasks;
using Orleans.Durable.Tasks.Diagnostics;

namespace Spikes.DurableTurn;

/// <summary>Spike S1 (P0-03): an agent turn as a durable task, with each model and tool call recorded once.</summary>
public sealed class DurableTurnTests
{
    private const string Question = "Is the Contoso Stride (SKU stride-42) in stock?";
    private const string Answer = "Yes: the Contoso Stride has 12 pairs in stock.";

    [Fact(Timeout = 120_000)]
    public async Task SiloCrashMidTurnResumesOnTheOtherSiloWithoutRepeatingCompletedSteps()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await DurableTurnCluster.StartAsync(LookupThenAnswer(), cancellationToken);
        var agent = cluster.Client.GetGrain<ITurnAgentGrain>("crash");
        var held = cluster.Tools.HoldNextCall(SpikeTools.CheckInventory);

        await agent.RunTurnAsync(Question).WithId("turn-1").ScheduleAsync(cancellationToken);
        await held.WaitAsync(cancellationToken);

        // Model call 1 and the product lookup are recorded; the inventory check is running. Crash its silo.
        var crashed = cluster.HostOf(agent);
        await cluster.Cluster.KillSiloAsync(crashed, cancellationToken);
        await cluster.Cluster.WaitForLivenessToStabilizeAsync(didKill: true);

        var result = await agent.GetDurableTask<TurnResult>("turn-1").WaitAsync(cancellationToken);

        Assert.Equal(new TurnResult(TurnStatus.Completed, Answer, 2, null), result);
        Assert.NotEqual(crashed.SiloAddress, cluster.HostOf(agent).SiloAddress);

        // The model wasn't called again, and the completed lookup didn't run again. The inventory check, which the crash
        // interrupted, ran again and completed once.
        Assert.Equal(2, cluster.ChatClient.Calls);
        Assert.Equal(1, cluster.Tools.Started(SpikeTools.LookupProduct));
        Assert.Equal(2, cluster.Tools.Started(SpikeTools.CheckInventory));
        Assert.Equal(1, cluster.Tools.Completed(SpikeTools.CheckInventory));

        // Each step completed once, and the journal records each step's result once.
        string[] tasks = ["turn-1", "turn-1/model-1", "turn-1/model-2", "turn-1/tool-lookup-1", "turn-1/tool-stock-1"];
        Assert.Equal(tasks, CompletedTasks(cluster, agent).Order(StringComparer.Ordinal));
        var journal = new JournalEntries(await cluster.ReadJournalAsync(agent, cancellationToken));
        Assert.Equal(tasks, journal.TaskResults.Order(StringComparer.Ordinal));
    }

    [Fact(Timeout = 120_000)]
    public async Task CancellingATurnEndsItCleanlyWithTheReasonJournaled()
    {
        const string Reason = "The user closed the chat.";
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await DurableTurnCluster.StartAsync(LookupThenAnswer(), cancellationToken);
        var agent = cluster.Client.GetGrain<ITurnAgentGrain>("cancel");
        var held = cluster.Tools.HoldNextCall(SpikeTools.CheckInventory);

        await agent.RunTurnAsync(Question).WithId("turn-2").ScheduleAsync(cancellationToken);
        await held.WaitAsync(cancellationToken);
        var turn = agent.GetDurableTask<TurnResult>("turn-2");
        await turn.CancelAsync(Reason, cancellationToken);
        var result = await turn.WaitAsync(cancellationToken);

        // The running tool observed the cancellation, the model wasn't called again, and the turn returned its outcome.
        Assert.Equal(new TurnResult(TurnStatus.Cancelled, null, 1, Reason), result);
        Assert.Equal(1, cluster.ChatClient.Calls);
        Assert.Equal(0, cluster.Tools.Completed(SpikeTools.CheckInventory));

        // The runtime journals the reason on the turn and on the step it interrupted.
        var journal = new JournalEntries(await cluster.ReadJournalAsync(agent, cancellationToken));
        Assert.Equal(Reason, journal.LatestTaskState("turn-2").GetProperty("CancellationReason").GetString());
        Assert.Equal(Reason, journal.LatestTaskState("turn-2/tool-stock-1").GetProperty("CancellationReason").GetString());

        // A new activation recovers the outcome from the journal.
        await cluster.Cluster.DeactivateAsync(agent);
        Assert.Equal(result, await agent.GetDurableTask<TurnResult>("turn-2").WaitAsync(cancellationToken));
    }

    [Fact(Timeout = 120_000)]
    public async Task MeasuresTheCostOfRecordedSteps()
    {
        const int ToolCalls = 20;
        const int Steps = ToolCalls + 2;
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await DurableTurnCluster.StartAsync(ManyLookupsThenAnswer(ToolCalls), cancellationToken);
        var agent = cluster.Client.GetGrain<ITurnAgentGrain>("measure");
        using var writes = new JournalWriteCounter();

        // Warm up the activation and the serializers with a first turn, then measure a second.
        await agent.RunTurnAsync(Question).WithId("warm-up").ScheduleAsync(cancellationToken);
        await agent.GetDurableTask<TurnResult>("warm-up").WaitAsync(cancellationToken);
        writes.Reset();
        var stopwatch = Stopwatch.StartNew();
        await agent.RunTurnAsync(Question).WithId("measured").ScheduleAsync(cancellationToken);
        var result = await agent.GetDurableTask<TurnResult>("measured").WaitAsync(cancellationToken);
        stopwatch.Stop();

        Assert.Equal(TurnStatus.Completed, result.Status);
        Assert.InRange(writes.Appends, 1, Steps * 4);
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"{Steps} recorded steps in {stopwatch.Elapsed.TotalMilliseconds:F1} ms ({stopwatch.Elapsed.TotalMilliseconds / Steps:F2} ms per step) "
            + $"with volatile journal storage; {writes.Appends} journal appends ({(double)writes.Appends / Steps:F2} per step), "
            + $"{writes.Bytes} bytes ({writes.Bytes / Steps} per step).");
    }

    // Model call 1 asks for both tools; model call 2 answers from their results.
    private static ScriptedChatClient LookupThenAnswer() => new(
    [
        _ => new ChatResponse(new ChatMessage(ChatRole.Assistant,
        [
            new FunctionCallContent("lookup-1", SpikeTools.LookupProduct, new Dictionary<string, object?> { ["sku"] = "stride-42" }),
            new FunctionCallContent("stock-1", SpikeTools.CheckInventory, new Dictionary<string, object?> { ["sku"] = "stride-42" }),
        ])),
        messages =>
        {
            // The answer needs both tool results, also when a replay rebuilt the conversation.
            var results = messages.SelectMany(message => message.Contents).OfType<FunctionResultContent>()
                .ToDictionary(result => result.CallId, result => result.Result?.ToString() ?? string.Empty);
            Assert.Equal(["lookup-1", "stock-1"], results.Keys.Order(StringComparer.Ordinal));
            Assert.Contains("12 pairs in stock", results["stock-1"], StringComparison.Ordinal);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, Answer));
        },
    ]);

    private static ScriptedChatClient ManyLookupsThenAnswer(int toolCalls)
    {
        ChatResponse Lookups(IReadOnlyList<ChatMessage> _) => new(new ChatMessage(ChatRole.Assistant,
        [
            .. Enumerable.Range(1, toolCalls).Select(call => (AIContent)new FunctionCallContent(
                $"lookup-{call}", SpikeTools.LookupProduct, new Dictionary<string, object?> { ["sku"] = $"stride-{call}" })),
        ]));
        ChatResponse Done(IReadOnlyList<ChatMessage> _) => new(new ChatMessage(ChatRole.Assistant, "Done."));
        return new([Lookups, Done, Lookups, Done]);
    }

    private static IEnumerable<string> CompletedTasks(DurableTurnCluster cluster, IAddressable grain) =>
        cluster.Events
            .OfType<DurableTaskEvents.TaskCompleted>()
            .Where(completed => completed.GrainContext.GrainId == grain.GetGrainId())
            .Select(completed => completed.TaskId.ToString());

    /// <summary>Counts journal appends and their bytes through the Orleans journaling metrics, across every silo.</summary>
    private sealed class JournalWriteCounter : IDisposable
    {
        private readonly MeterListener _listener = new();
        private long _appends;
        private long _bytes;

        public JournalWriteCounter()
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == "Microsoft.Orleans"
                    && instrument.Name is "orleans-journaling-storage-operations" or "orleans-journaling-storage-bytes")
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            {
                foreach (var tag in tags)
                {
                    if (tag is { Key: "operation", Value: "append" })
                    {
                        if (instrument.Name == "orleans-journaling-storage-operations")
                        {
                            Interlocked.Increment(ref _appends);
                        }
                        else
                        {
                            Interlocked.Add(ref _bytes, value);
                        }
                    }
                }
            });
            _listener.Start();
        }

        public long Appends => Interlocked.Read(ref _appends);

        public long Bytes => Interlocked.Read(ref _bytes);

        public void Reset()
        {
            Interlocked.Exchange(ref _appends, 0);
            Interlocked.Exchange(ref _bytes, 0);
        }

        public void Dispose() => _listener.Dispose();
    }
}
