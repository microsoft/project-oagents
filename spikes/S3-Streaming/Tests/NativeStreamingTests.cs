using System.Diagnostics;
using Orleans.Durable.Tasks;
using Spikes.Streaming.Client;
using Spikes.Streaming.Conversation;
using Spikes.Streaming.Gateway;
using Spikes.Streaming.Hosting;

namespace Spikes.Streaming.Tests;

/// <summary>Replies streamed through drafts to the native SSE endpoint, which resumes from <c>Last-Event-ID</c>.</summary>
public sealed class NativeStreamingTests
{
    private const string Conversation = "conversation-1";

    private static ITestOutputHelper Output => TestContext.Current.TestOutputHelper!;

    [Fact(Timeout = 60_000)]
    public async Task AReplyStreamsFragmentByFragmentAndCommitsAsOneJournalEntry()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await StreamingCluster.StartAsync(new(), cancellationToken);
        Dictionary<int, (long Appends, long Bytes)> journal = [];

        // The conversation's first turn also pays for its first activation's writes.
        foreach (var fragments in new[] { 5, 20, 200 })
        {
            var turnId = $"turn-{fragments}";
            var script = new ModelScript(fragments, TimeSpan.FromMilliseconds(1));
            cluster.Model.Script(turnId, script);
            var client = new NativeStreamClient(cluster.Http, Conversation);
            cluster.Journal.Reset();
            var reading = client.ReadAsync(nativeEvent => NativeStreamClient.IsTurnEnd(nativeEvent, turnId), cancellationToken);
            await cluster.SubmitAsync(Conversation, turnId, cancellationToken);
            await reading;
            await cluster.Conversation(Conversation).GetDurableTask<TurnResult>(turnId).WaitAsync(cancellationToken);
            journal[fragments] = (cluster.Journal.Appends, cluster.Journal.Bytes);

            var items = client.DraftItems(turnId);
            AssertPrefix(items, script);
            var reply = Assert.Single(client.Entries(EntryKind.Assistant, turnId));
            Assert.Equal(script.Text, reply.Item!.Text);
            Assert.Equal(items[0].DraftId, reply.Item.Id);
            var commit = Assert.Single(client.Events, nativeEvent => nativeEvent.Kind == "draft-committed" && nativeEvent.DraftId == reply.Item.Id);
            Assert.Equal(2, commit.Count);
            Output.WriteLine($"{items.Count} of {fragments} fragments arrived before the commit, which carried the whole reply.");
        }

        // Drafts are never journaled, so a reply costs the same writes whatever its length.
        Assert.Equal(journal[20].Appends, journal[200].Appends);
        Output.WriteLine(
            $"A turn of 20 fragments cost {journal[20].Appends} journal writes ({journal[20].Bytes / 1024.0:F1} KB); " +
            $"one of 200 fragments cost {journal[200].Appends} ({journal[200].Bytes / 1024.0:F1} KB).");
    }

    [Fact(Timeout = 60_000)]
    public async Task ReconnectingWithLastEventIdLosesAndDuplicatesNothing()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await StreamingCluster.StartAsync(new(), cancellationToken);
        const string TurnId = "turn-1";
        var script = new ModelScript(60, TimeSpan.FromMilliseconds(3));
        cluster.Model.Script(TurnId, script);
        var client = new NativeStreamClient(cluster.Http, Conversation);
        await cluster.SubmitAsync(Conversation, TurnId, cancellationToken);

        // Disconnect after every seven events, wherever they fall, and reconnect with the last event's ID.
        while (!client.HasTurnEnded(TurnId))
        {
            var received = 0;
            await client.ReadAsync(nativeEvent => NativeStreamClient.IsTurnEnd(nativeEvent, TurnId) || ++received == 7, cancellationToken);
        }

        var items = client.DraftItems(TurnId);
        AssertPrefix(items, script);
        Assert.True(items.Count >= script.Fragments / 2, $"Only {items.Count} of {script.Fragments} fragments streamed.");
        Assert.Equal(script.Text, Assert.Single(client.Entries(EntryKind.Assistant, TurnId)).Item!.Text);
        Assert.Single(client.Entries(EntryKind.User, TurnId));
        Assert.Single(client.Events, nativeEvent => nativeEvent.Kind == "draft-committed");
        Assert.True(client.Connections >= 10, $"Only {client.Connections} connections.");

        // Each disconnection released the reader on the grain.
        await Poll.UntilAsync(() => cluster.Probe.ActiveReaders == 0, TimeSpan.FromSeconds(10), cancellationToken);
        Output.WriteLine(
            $"{client.Connections} connections received {items.Count} of {script.Fragments} fragments, each once and in order, then the " +
            $"commit and the reply; {cluster.Probe.ReadersStarted} grain-side reads, all closed.");
    }

    [Fact(Timeout = 60_000)]
    public async Task AClientAwayWhileItsDraftCommitsReceivesTheCommitWhenItReturns()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await StreamingCluster.StartAsync(new(), cancellationToken);
        const string TurnId = "turn-1";
        var script = new ModelScript(30, TimeSpan.FromMilliseconds(1)) { HoldBefore = 10 };
        cluster.Model.Script(TurnId, script);
        var client = new NativeStreamClient(cluster.Http, Conversation);
        await cluster.SubmitAsync(Conversation, TurnId, cancellationToken);
        await client.ReadAsync(_ => client.DraftItems(TurnId).Count == 10, cancellationToken);

        cluster.Model.HoldOf(TurnId).Release();
        await cluster.Conversation(Conversation).GetDurableTask<TurnResult>(TurnId).WaitAsync(cancellationToken);
        await client.ReadAsync(nativeEvent => NativeStreamClient.IsTurnEnd(nativeEvent, TurnId), cancellationToken);

        // The second connection learns that the draft it viewed committed, then receives the reply; no fragment again.
        var returned = client.ByConnection[1];
        Assert.Equal("draft-committed", returned[0].Kind);
        Assert.DoesNotContain(returned, nativeEvent => nativeEvent.Kind == "draft-item");
        Assert.Equal(script.Text, Assert.Single(client.Entries(EntryKind.Assistant, TurnId)).Item!.Text);
        Assert.Equal(10, client.DraftItems(TurnId).Count);
    }

    [Fact(Timeout = 60_000)]
    public async Task AFailedModelCallAbandonsTheDraftAndTellsItsReaders()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await StreamingCluster.StartAsync(new(), cancellationToken);
        const string TurnId = "turn-1";
        cluster.Model.Script(TurnId, new ModelScript(30, TimeSpan.FromMilliseconds(1)) { FailBefore = 8 });
        var client = new NativeStreamClient(cluster.Http, Conversation);
        var reading = client.ReadAsync(nativeEvent => NativeStreamClient.IsTurnEnd(nativeEvent, TurnId), cancellationToken);
        await cluster.SubmitAsync(Conversation, TurnId, cancellationToken);
        await reading;

        var items = client.DraftItems(TurnId);
        AssertPrefix(items, new ModelScript(8, TimeSpan.Zero));
        var abandoned = Assert.Single(client.Events, nativeEvent => nativeEvent.Kind == "draft-abandoned");
        Assert.Equal("Abandoned", abandoned.Reason);
        Assert.Equal("The model failed: injected failure before fragment 8", abandoned.Message);
        var ended = Assert.Single(client.Entries(EntryKind.TurnEnded, TurnId)).Item!;
        Assert.Equal(TurnStatus.Failed, ended.Status);
        Assert.DoesNotContain(await cluster.Conversation(Conversation).GetMessagesAsync(), entry => entry.Kind == EntryKind.Assistant);
    }

    [Fact(Timeout = 60_000)]
    public async Task ACancelledTurnAbandonsItsDraftWithTheReason()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await StreamingCluster.StartAsync(new(), cancellationToken);
        const string TurnId = "turn-1";
        cluster.Model.Script(TurnId, new ModelScript(30, TimeSpan.FromMilliseconds(1)) { HoldBefore = 5 });
        var client = new NativeStreamClient(cluster.Http, Conversation);
        var reading = client.ReadAsync(nativeEvent => NativeStreamClient.IsTurnEnd(nativeEvent, TurnId), cancellationToken);
        await cluster.SubmitAsync(Conversation, TurnId, cancellationToken);
        await cluster.Model.HoldOf(TurnId).Reached.WaitAsync(cancellationToken);

        var turn = cluster.Conversation(Conversation).GetDurableTask<TurnResult>(TurnId);
        await turn.CancelAsync("stopped by the user", cancellationToken);
        await reading;

        var abandoned = Assert.Single(client.Events, nativeEvent => nativeEvent.Kind == "draft-abandoned");
        Assert.Equal("Cancelled: stopped by the user", abandoned.Message);
        var ended = Assert.Single(client.Entries(EntryKind.TurnEnded, TurnId)).Item!;
        Assert.Equal((TurnStatus.Cancelled, "stopped by the user"), (ended.Status, ended.Text));
        Assert.Equal(TurnStatus.Cancelled, (await turn.WaitAsync(cancellationToken)).Status);
    }

    [Fact(Timeout = 120_000)]
    public async Task ASiloCrashMidStreamIsReportedAndTheReplyStreamsAgainOnTheSameConnection()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await StreamingCluster.StartAsync(new(), cancellationToken);
        const string TurnId = "turn-1";
        var script = new ModelScript(40, TimeSpan.FromMilliseconds(2)) { HoldBefore = 10, RetryHoldBefore = 0 };
        cluster.Model.Script(TurnId, script);
        var client = new NativeStreamClient(cluster.Http, Conversation);
        var reading = client.ReadAsync(nativeEvent => NativeStreamClient.IsTurnEnd(nativeEvent, TurnId), cancellationToken);
        await cluster.SubmitAsync(Conversation, TurnId, cancellationToken);
        await cluster.Model.HoldOf(TurnId).Reached.WaitAsync(cancellationToken);
        await Poll.UntilAsync(() => client.DraftItems(TurnId).Count == 10, TimeSpan.FromSeconds(10), cancellationToken);

        // The first attempt stays held: a killed silo's code must not run on.
        var readers = cluster.Probe.ReadersStarted;
        var killedAt = Stopwatch.GetTimestamp();
        await cluster.Cluster.KillSiloAsync(cluster.HostOf(cluster.Conversation(Conversation))!, cancellationToken);
        await cluster.ReleaseRetryOnceReadAgainAsync(TurnId, readers, cancellationToken);
        await reading;

        var (lost, replacement) = AssertReplyStreamedAgain(client, script, TurnId);
        Assert.Equal(1, client.Connections);
        Assert.Equal(2, cluster.Model.CallsFor(TurnId));
        var messages = await cluster.Conversation(Conversation).GetMessagesAsync();
        Assert.Equal([EntryKind.User, EntryKind.Assistant], messages.Select(message => message.Kind));
        Assert.Equal(replacement, messages[1].Id);
        var abandoned = client.Events.Single(nativeEvent => nativeEvent.Kind == "draft-abandoned");
        Output.WriteLine(
            $"Draft {lost} died with its silo after 10 fragments; the client learned it was {abandoned.Reason} " +
            $"{Stopwatch.GetElapsedTime(killedAt, abandoned.ReceivedAt).TotalSeconds:F1} s after the kill. The gateway read again " +
            $"{Stopwatch.GetElapsedTime(killedAt, cluster.Probe.ReattachedAt[0]).TotalSeconds:F1} s after it ({string.Join("; ", cluster.Probe.Reattachments)}), " +
            "and the replacement streamed on the same connection.");
    }

    [Fact(Timeout = 120_000)]
    public async Task AClientReturningAfterItsDraftDiedWithItsSiloLearnsItWasLost()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await StreamingCluster.StartAsync(new(), cancellationToken);
        const string TurnId = "turn-1";
        var script = new ModelScript(40, TimeSpan.FromMilliseconds(2)) { HoldBefore = 10, RetryHoldBefore = 0 };
        cluster.Model.Script(TurnId, script);
        var client = new NativeStreamClient(cluster.Http, Conversation);
        await cluster.SubmitAsync(Conversation, TurnId, cancellationToken);
        await client.ReadAsync(_ => client.DraftItems(TurnId).Count == 10, cancellationToken);

        var readers = cluster.Probe.ReadersStarted;
        await cluster.Cluster.KillSiloAsync(cluster.HostOf(cluster.Conversation(Conversation))!, cancellationToken);
        var returning = client.ReadAsync(nativeEvent => NativeStreamClient.IsTurnEnd(nativeEvent, TurnId), cancellationToken);
        await cluster.ReleaseRetryOnceReadAgainAsync(TurnId, readers, cancellationToken);
        await returning;

        AssertReplyStreamedAgain(client, script, TurnId);

        // A draft's abandonment is volatile, so the activation which replaced the dead one knows only that another opened it.
        var abandoned = client.ByConnection[1][0];
        Assert.Equal(("draft-abandoned", "PreviousActivation"), (abandoned.Kind, abandoned.Reason));
    }

    /// <summary>
    /// The lost draft's ten fragments, its abandonment because its activation is gone, then every fragment of the
    /// replacement draft once, its commit, and the reply.
    /// </summary>
    private static (string Lost, string Replacement) AssertReplyStreamedAgain(NativeStreamClient client, ModelScript script, string turnId)
    {
        var items = client.DraftItems(turnId);
        var lost = items[0].DraftId!;
        Assert.Equal(Enumerable.Range(0, 10).Select(index => (long)index), items.Where(item => item.DraftId == lost).Select(item => item.Sequence));
        var abandoned = Assert.Single(client.Events, nativeEvent => nativeEvent.Kind == "draft-abandoned");
        Assert.Equal(lost, abandoned.DraftId);

        // The next activation reports a draft which a dead activation opened. A dying activation which still runs its shutdown,
        // as an in-process silo kill allows, abandons the draft itself.
        Assert.True(
            abandoned is { Reason: "PreviousActivation" } or { Reason: "Abandoned", Message: "The activation stopped." },
            $"Unexpected abandonment: {abandoned.Reason} {abandoned.Message}");

        var replacement = items[^1].DraftId!;
        Assert.NotEqual(lost, replacement);
        var replayed = items.Where(item => item.DraftId == replacement).ToList();
        AssertPrefix(replayed, script);
        Assert.True(client.Events.IndexOf(abandoned) < client.Events.IndexOf(replayed[0]));
        Assert.Single(client.Events, nativeEvent => nativeEvent.Kind == "draft-committed" && nativeEvent.DraftId == replacement);
        var reply = Assert.Single(client.Entries(EntryKind.Assistant, turnId)).Item!;
        Assert.Equal((replacement, script.Text), (reply.Id, reply.Text));
        return (lost, replacement);
    }

    /// <summary>
    /// The fragments a client received of one draft are a gap-free prefix of the reply, each once and in order. Closing a draft
    /// releases its items, so a reader can miss the last fragments: the committed reply carries the whole text.
    /// </summary>
    private static void AssertPrefix(List<NativeEvent> items, ModelScript script)
    {
        Assert.Equal(Enumerable.Range(0, items.Count).Select(index => (long)index), items.Select(item => item.Sequence));
        Assert.StartsWith(string.Concat(items.Select(item => item.Item!.Text)), script.Text, StringComparison.Ordinal);
        Assert.True(items.Count <= script.Fragments);
    }
}
