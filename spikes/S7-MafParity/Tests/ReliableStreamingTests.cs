using Orleans.Durable.Journaling;
using Orleans.Durable.Tasks;
using Spikes.MafParity.Agents;
using Spikes.MafParity.Hosting;
using Spikes.MafParity.Scenarios;

namespace Spikes.MafParity.Tests;

/// <summary>
/// Scenario 3, MAF's sample 07: a travel planner calls its tools, then streams a long itinerary, started fire-and-forget;
/// the client reads the stream with a cursor and can stop and resume. Here the stream is the conversation log's draft, and
/// the cursor is spike S3's resume token, so no Redis is involved.
/// </summary>
public sealed class ReliableStreamingTests
{
    private const string Request = "Plan a 7-day trip to Tokyo, Japan for next month.";
    private const string TurnId = "turn-1";

    [Fact(Timeout = 120_000)]
    public async Task AnInterruptedReaderResumesFromItsCursor()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await StartAsync(cancellationToken);
        var session = AgentGrain.KeyOf(ScenarioAgents.TravelPlanner, "trip-resume");
        var reader = new ConversationReader(cluster.Client);
        var transcript = new TurnTranscript(TurnId);

        Assert.True((await cluster.Client.GetGrain<IAgentGrain>(session).SubmitAsync(new(TurnId, Request))).Started);

        // The client reads until it has shown 15 fragments, then the user interrupts it, as sample 07's Enter key does.
        await ReadUntilAsync(reader, session, transcript, fragments: 15, cancellationToken);

        // While the client is away the reply keeps streaming; it then resumes from its cursor and reads to the turn's end.
        await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);
        await ReadToTheEndAsync(reader, session, transcript, cancellationToken);

        Assert.Equal(TurnStatus.Completed, transcript.Ended);
        Assert.Equal(ExpectedItinerary(cluster), transcript.Reply);
        AssertEachFragmentShownOnceInOrder(transcript);
        Assert.StartsWith(string.Concat(transcript.Shown.Select(item => item.Text)), transcript.Reply, StringComparison.Ordinal);
        Assert.Empty(transcript.Abandoned);
        Assert.Equal((1, 1), (cluster.Travel.Calls(TravelTools.Weather), cluster.Travel.Calls(TravelTools.Events)));
    }

    [Fact(Timeout = 120_000)]
    public async Task ASiloCrashMidStreamResumesWithoutRepeatingTheToolsOrTheFirstModelCall()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await StartAsync(cancellationToken);
        var session = AgentGrain.KeyOf(ScenarioAgents.TravelPlanner, "trip-crash");
        var agent = cluster.Client.GetGrain<IAgentGrain>(session);
        var held = cluster.Model.HoldAt(session, TurnId, "model-2", fragment: 20);
        var reader = new ConversationReader(cluster.Client);
        var transcript = new TurnTranscript(TurnId);

        await agent.SubmitAsync(new(TurnId, Request));
        var reading = ReadToTheEndAsync(reader, session, transcript, cancellationToken);

        // The itinerary is 20 fragments in, and the client has shown them, when the agent's silo crashes.
        await held.Reached.WaitAsync(cancellationToken);
        await WaitUntilAsync(() => transcript.Shown.Count == 20, cancellationToken);
        await cluster.CrashHostOfAsync(agent, cancellationToken);
        await reading;

        Assert.Equal(TurnStatus.Completed, transcript.Ended);
        Assert.Equal(ExpectedItinerary(cluster), transcript.Reply);

        // The client learned that the first draft was lost, then the replacement streamed on the same read, which the reader
        // re-established when the crashed silo's read ended.
        var abandoned = Assert.Single(transcript.Abandoned);
        Assert.Contains(abandoned.AbandonReason, (LogDraftAbandonReason[])[LogDraftAbandonReason.PreviousActivation, LogDraftAbandonReason.Abandoned]);
        Assert.Equal(2, transcript.Shown.Select(item => item.Draft).Distinct().Count());
        Assert.InRange(reader.Rereads, 1, int.MaxValue);
        AssertEachFragmentShownOnceInOrder(transcript);

        // The turn resumed at the interrupted step: the tools and the first model call weren't repeated.
        Assert.Equal((1, 1), (cluster.Travel.Calls(TravelTools.Weather), cluster.Travel.Calls(TravelTools.Events)));
        Assert.Equal((1, 2), (cluster.Model.AttemptsOf(session, TurnId, "model-1"), cluster.Model.AttemptsOf(session, TurnId, "model-2")));
    }

    [Fact(Timeout = 120_000)]
    public async Task CancellingAStreamingTurnReportsItsAbandonedDraft()
    {
        const string Reason = "The user closed the app.";
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await StartAsync(cancellationToken);
        var session = AgentGrain.KeyOf(ScenarioAgents.TravelPlanner, "trip-cancel");
        var agent = cluster.Client.GetGrain<IAgentGrain>(session);
        var held = cluster.Model.HoldAt(session, TurnId, "model-2", fragment: 10);
        var transcript = new TurnTranscript(TurnId);

        await agent.SubmitAsync(new(TurnId, Request));
        var reading = ReadToTheEndAsync(new ConversationReader(cluster.Client), session, transcript, cancellationToken);
        await held.Reached.WaitAsync(cancellationToken);
        await agent.GetDurableTask<TurnResult>(TurnId).CancelAsync(Reason, cancellationToken);
        await reading;

        Assert.Equal(TurnStatus.Cancelled, transcript.Ended);
        Assert.Equal(Reason, transcript.Entries[^1].Text);
        var abandoned = Assert.Single(transcript.Abandoned);
        Assert.Equal((LogDraftAbandonReason.Abandoned, $"Cancelled: {Reason}"), (abandoned.AbandonReason, abandoned.Message));
        Assert.Null(transcript.Reply);
        var result = await agent.GetDurableTask<TurnResult>(TurnId).WaitAsync(cancellationToken);
        Assert.Equal((TurnStatus.Cancelled, Reason), (result.Status, result.Reason));
    }

    [Fact(Timeout = 120_000)]
    public async Task AClientWhichComesBackAfterTheTurnGetsTheReply()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await StartAsync(cancellationToken);
        var session = AgentGrain.KeyOf(ScenarioAgents.TravelPlanner, "trip-late");
        var agent = cluster.Client.GetGrain<IAgentGrain>(session);
        var reader = new ConversationReader(cluster.Client);
        var transcript = new TurnTranscript(TurnId);

        // The client is interrupted mid-stream and comes back only after the turn has ended.
        await agent.SubmitAsync(new(TurnId, Request));
        await ReadUntilAsync(reader, session, transcript, fragments: 15, cancellationToken);

        await agent.GetDurableTask<TurnResult>(TurnId).WaitAsync(cancellationToken);
        await ReadToTheEndAsync(reader, session, transcript, cancellationToken);

        // From its cursor, inside the draft, it learns that the draft committed, and gets the reply, without repeats.
        Assert.Equal(ExpectedItinerary(cluster), transcript.Reply);
        Assert.Equal(15, transcript.Shown.Count);

        // A new reader, from the start, gets the whole conversation: nothing expires, unlike sample 07's Redis stream.
        var fresh = new TurnTranscript(TurnId);
        await ReadToTheEndAsync(reader, session, fresh, cancellationToken);
        Assert.Empty(fresh.Shown);
        Assert.Equal(
            [EntryKind.User, EntryKind.Assistant, EntryKind.ToolResult, EntryKind.ToolResult, EntryKind.Assistant, EntryKind.TurnEnded],
            fresh.Entries.Select(entry => entry.Kind));
        Assert.Equal(ExpectedItinerary(cluster), fresh.Reply);
    }

    [Fact(Timeout = 120_000)]
    public async Task ASessionStreamsOneReplyAtATime()
    {
        const string Kyoto = "And a day trip to Kyoto?";
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await StartAsync(cancellationToken);
        var session = AgentGrain.KeyOf(ScenarioAgents.TravelPlanner, "trip-overlap");
        var agent = cluster.Client.GetGrain<IAgentGrain>(session);
        var held = cluster.Model.HoldAt(session, TurnId, "model-2", fragment: 10);

        await agent.SubmitAsync(new(TurnId, Request));
        await held.Reached.WaitAsync(cancellationToken);

        // The user writes again while turn 1's itinerary streams. The agent's grain isn't reentrant, and a model step is one
        // segment from its first fragment to its commit, so turn 2 waits: no second draft opens, and the resume token, which
        // tracks one draft, holds.
        Assert.True((await agent.SubmitAsync(new("turn-2", Kyoto))).Started);
        await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
        Assert.DoesNotContain(cluster.Model.Calls, call => call.Session == session && call.TurnId == "turn-2");

        held.Release();
        var second = await agent.GetDurableTask<TurnResult>("turn-2").WaitAsync(cancellationToken);
        Assert.Equal(TurnStatus.Completed, second.Status);
        var entries = (await agent.GetEntriesAsync()).ToList();
        var firstReply = entries.FindIndex(entry => entry is { Kind: EntryKind.Assistant, TurnId: TurnId } && entry.Text.Length > 0);
        var secondStart = entries.FindIndex(entry => entry is { Kind: EntryKind.Assistant, TurnId: "turn-2" });
        Assert.InRange(firstReply, 0, secondStart - 1);
    }

    private static async Task<ParityCluster> StartAsync(CancellationToken cancellationToken)
    {
        var cluster = await ParityCluster.StartAsync(cancellationToken);
        cluster.Model.Script(ScenarioAgents.TravelPlanner, Scripts.TravelPlanner);
        return cluster;
    }

    private static string ExpectedItinerary(ParityCluster cluster)
    {
        var call = cluster.Model.Calls.Last(call => call.Step == "model-2");
        return Scripts.Itinerary(call.ToolResults[$"weather-{TurnId}"], call.ToolResults[$"events-{TurnId}"]);
    }

    /// <summary>
    /// Reads from the transcript's cursor until it has shown <paramref name="fragments"/> fragments, then stops reading, which
    /// ends the read as a client that closes its connection does. Nothing after the last fragment is applied, though the read
    /// may have fetched more in its last batch.
    /// </summary>
    private static async Task ReadUntilAsync(
        ConversationReader reader, string session, TurnTranscript transcript, int fragments, CancellationToken cancellationToken)
    {
        await foreach (var (logEvent, cursor) in reader.ReadAsync(session, transcript.Cursor, cancellationToken))
        {
            transcript.Apply(logEvent, cursor);
            if (transcript.Shown.Count == fragments)
            {
                return;
            }
        }
    }

    /// <summary>Reads from the transcript's cursor until the turn ends.</summary>
    private static async Task ReadToTheEndAsync(ConversationReader reader, string session, TurnTranscript transcript, CancellationToken cancellationToken)
    {
        await foreach (var (logEvent, cursor) in reader.ReadAsync(session, transcript.Cursor, cancellationToken))
        {
            if (transcript.Apply(logEvent, cursor))
            {
                return;
            }
        }
    }

    /// <summary>Within each draft, the client showed each fragment once, in order, with none skipped.</summary>
    private static void AssertEachFragmentShownOnceInOrder(TurnTranscript transcript)
    {
        foreach (var draft in transcript.Shown.GroupBy(item => item.Draft))
        {
            Assert.Equal(Enumerable.Range(0, draft.Count()).Select(position => (long)position), draft.Select(item => item.Position));
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken cancellationToken)
    {
        while (!condition())
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10), cancellationToken);
        }
    }
}
