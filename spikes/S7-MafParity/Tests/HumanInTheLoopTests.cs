using Orleans.Durable.Tasks;
using Spikes.MafParity.Agents;
using Spikes.MafParity.Hosting;
using Spikes.MafParity.Scenarios;
using Spikes.MafParity.Workflows;

namespace Spikes.MafParity.Tests;

/// <summary>
/// Scenario 1, MAF's sample 05: a workflow drafts an article with the writer agent and waits for a human reviewer, with a
/// deadline, round after round. Here the workflow is a durable task, and each round waits for its own feedback signal.
/// </summary>
public sealed class HumanInTheLoopTests
{
    private static readonly TimeSpan Days = TimeSpan.FromHours(72);
    private static readonly ReviewFeedback Approve = new(Approved: true, "Approved.");

    [Fact(Timeout = 120_000)]
    public async Task TheReviewerRejectsThenApprovesAndTheRewriteIsPublished()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await StartAsync(cancellationToken);
        var workflow = await StartWorkflowAsync(cluster, "hitl-approve", Days, cancellationToken);

        await cluster.WaitForProgressAsync("hitl-approve", progress => progress.AwaitingRound == 1, cancellationToken);
        await workflow.SignalDurableTaskAsync(ContentWorkflowGrain.RunId, Feedback(1), Reject("Add the ethical implications."), cancellationToken);
        await cluster.WaitForProgressAsync("hitl-approve", progress => progress.AwaitingRound == 2, cancellationToken);
        await workflow.SignalDurableTaskAsync(ContentWorkflowGrain.RunId, Feedback(2), Approve, cancellationToken);
        var outcome = await workflow.GetDurableTask<ContentOutcome>(ContentWorkflowGrain.RunId).WaitAsync(cancellationToken);

        Assert.Equal(ContentStatus.Published, outcome.Status);
        Assert.Equal("Draft 2", outcome.Title);
        Assert.Equal("A rewrite that addresses: Add the ethical implications.", outcome.Content);

        // The writer's session kept the first round, so the rewrite saw the first draft as well as the feedback.
        var writer = AgentGrain.KeyOf(ScenarioAgents.Writer, "hitl-approve");
        Assert.Equal(2, cluster.Model.CallsOf(writer));
        Assert.Equal(3, cluster.Model.Calls.Last(call => call.Session == writer).Messages.Count);

        Assert.Equal([(1, "Draft 1"), (2, "Draft 2")], cluster.Content.Notifications.Select(notification => (notification.Round, notification.Title)));
        Assert.Equal("Draft 2", Assert.Single(cluster.Content.Publications).Title);
        Assert.Equal(
            [ContentStatus.AwaitingReview, ContentStatus.Rejected, ContentStatus.AwaitingReview, ContentStatus.Published],
            (await workflow.GetProgressAsync()).Events.Select(item => item.Status));
    }

    [Fact(Timeout = 120_000)]
    public async Task AReviewWhichMissesItsDeadlineTimesOut()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await StartAsync(cancellationToken);
        var workflow = await StartWorkflowAsync(cluster, "hitl-timeout", TimeSpan.FromSeconds(1), cancellationToken);

        var outcome = await workflow.GetDurableTask<ContentOutcome>(ContentWorkflowGrain.RunId).WaitAsync(cancellationToken);

        Assert.Equal(ContentStatus.TimedOut, outcome.Status);
        Assert.Equal([ContentStatus.AwaitingReview, ContentStatus.TimedOut], (await workflow.GetProgressAsync()).Events.Select(item => item.Status));
        Assert.Equal([new ExpiryNotice("hitl-timeout", 1)], cluster.Content.ExpiryNotices);

        // A response which arrives once the workflow has ended is rejected.
        var late = await workflow.TrySignalDurableTaskAsync(ContentWorkflowGrain.RunId, Feedback(1), Approve, cancellationToken);
        Assert.Equal(DurableSignalResult.TaskCompleted, late);
        Assert.Empty(cluster.Content.Publications);
    }

    [Fact(Timeout = 120_000)]
    public async Task AfterTheDeadlineTheReviewApiIsClosedThoughTheSignalStaysOpen()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await StartAsync(cancellationToken);
        var expiry = cluster.Content.HoldNextExpiryNotice();
        var workflow = await StartWorkflowAsync(cluster, "hitl-late", TimeSpan.FromSeconds(1), cancellationToken);

        // The deadline has won the race: the workflow has closed the round and is telling the reviewer that it expired.
        await expiry.Reached.WaitAsync(cancellationToken);

        // A reviewer answers now, through the review API. The workflow's grain isn't reentrant, and the API doesn't interleave,
        // so the answer waits while the workflow's step calls out.
        var answer = workflow.SubmitFeedbackAsync(1, Approve);

        // The round's signal itself keeps its latch while the workflow runs on, so the same answer, signalled directly, is
        // accepted, though no code will read it.
        var late = await workflow.TrySignalDurableTaskAsync(ContentWorkflowGrain.RunId, Feedback(1), Approve, cancellationToken);
        Assert.Equal(DurableSignalResult.Accepted, late);
        Assert.False(answer.IsCompleted);

        // Once the step is done, the review API answers: the round is closed.
        expiry.Release();
        Assert.Equal(FeedbackResult.Closed, await answer.WaitAsync(cancellationToken));
        var outcome = await workflow.GetDurableTask<ContentOutcome>(ContentWorkflowGrain.RunId).WaitAsync(cancellationToken);
        Assert.Equal(ContentStatus.TimedOut, outcome.Status);
        Assert.Empty(cluster.Content.Publications);
    }

    [Fact(Timeout = 120_000)]
    public async Task AResponseTheReviewApiTookStandsThoughTheDeadlineWinsTheRace()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await StartAsync(cancellationToken);
        var workflow = await StartWorkflowAsync(cluster, "hitl-edge", TimeSpan.FromSeconds(2), cancellationToken);
        await cluster.WaitForProgressAsync("hitl-edge", progress => progress.AwaitingRound == 1, cancellationToken);

        // The reviewer answers before the deadline, and the API takes the answer, but its request stays open, as it does while
        // a slow journal write commits it. The round's wait can't resume to take the signal meanwhile, as it resumes in a
        // request on the grain.
        var slow = cluster.Content.HoldNextAcceptedAnswer();
        var answer = workflow.SubmitFeedbackAsync(1, Approve);
        if (await Task.WhenAny(slow.Reached, answer).WaitAsync(cancellationToken) == answer)
        {
            Assert.Fail($"The review API answered {await answer} without taking the response: the runner missed the 2 s deadline.");
        }

        // The deadline's resume needs no request, so it's recorded first, and the deadline wins the round's race.
        await cluster.WaitForTaskResultAsync(workflow, $"{ContentWorkflowGrain.RunId}/review-1/1", cancellationToken);
        slow.Release();

        // The response stands all the same: the round's closing step finds it, and the workflow publishes.
        Assert.Equal(FeedbackResult.Accepted, await answer.WaitAsync(cancellationToken));
        var outcome = await workflow.GetDurableTask<ContentOutcome>(ContentWorkflowGrain.RunId).WaitAsync(cancellationToken);
        Assert.Equal(ContentStatus.Published, outcome.Status);
        Assert.Single(cluster.Content.Publications);
        Assert.Empty(cluster.Content.ExpiryNotices);
        Assert.Equal([ContentStatus.AwaitingReview, ContentStatus.Published], (await workflow.GetProgressAsync()).Events.Select(item => item.Status));
    }

    [Fact(Timeout = 120_000)]
    public async Task ASiloCrashWhileAwaitingReviewLosesNothing()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await StartAsync(cancellationToken);
        var workflow = await StartWorkflowAsync(cluster, "hitl-crash", Days, cancellationToken);
        await cluster.WaitForProgressAsync("hitl-crash", progress => progress.AwaitingRound == 1, cancellationToken);

        var crashed = await cluster.CrashHostOfAsync(workflow, cancellationToken);

        // The reviewer answers after the crash; the signal activates the workflow on the surviving silo.
        await workflow.SignalDurableTaskAsync(ContentWorkflowGrain.RunId, Feedback(1), Approve, cancellationToken);
        var outcome = await workflow.GetDurableTask<ContentOutcome>(ContentWorkflowGrain.RunId).WaitAsync(cancellationToken);

        Assert.Equal(ContentStatus.Published, outcome.Status);
        Assert.NotEqual(crashed.SiloAddress, cluster.HostOf(workflow)!.SiloAddress);
        Assert.Equal(1, cluster.Model.CallsOf(AgentGrain.KeyOf(ScenarioAgents.Writer, "hitl-crash")));
        Assert.Equal(1, cluster.Content.NotifyRequests);
        Assert.Single(cluster.Content.Publications);
    }

    [Fact(Timeout = 120_000)]
    public async Task TheDeadlineOutlivesASiloCrash()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await StartAsync(cancellationToken);
        var workflow = await StartWorkflowAsync(cluster, "hitl-deadline", TimeSpan.FromSeconds(3), cancellationToken);
        await cluster.WaitForProgressAsync("hitl-deadline", progress => progress.AwaitingRound == 1, cancellationToken);

        await cluster.CrashHostOfAsync(workflow, cancellationToken);

        // Nothing calls the workflow until it has ended: its deadline's wake-up is a Durable Job, whose shard the surviving
        // silo adopts once the crashed one is declared dead. The wake-up reactivates the workflow, and the deadline wins.
        await cluster.WaitForRunToEndAsync(workflow, cancellationToken);
        var outcome = await workflow.GetDurableTask<ContentOutcome>(ContentWorkflowGrain.RunId).WaitAsync(cancellationToken);

        Assert.Equal(ContentStatus.TimedOut, outcome.Status);
        Assert.Equal(1, cluster.Model.CallsOf(AgentGrain.KeyOf(ScenarioAgents.Writer, "hitl-deadline")));
    }

    [Fact(Timeout = 120_000)]
    public async Task ARepeatedResponseCannotAnswerTheNextRound()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await StartAsync(cancellationToken);
        var workflow = await StartWorkflowAsync(cluster, "hitl-repeat", Days, cancellationToken);
        await cluster.WaitForProgressAsync("hitl-repeat", progress => progress.AwaitingRound == 1, cancellationToken);

        // The reviewer's client sends its rejection, then sends it again, as a client does when its first request timed out.
        var rejection = Reject("Shorter, please.");
        Assert.Equal(DurableSignalResult.Accepted, await workflow.TrySignalDurableTaskAsync(ContentWorkflowGrain.RunId, Feedback(1), rejection, cancellationToken));
        Assert.Equal(DurableSignalResult.Duplicate, await workflow.TrySignalDurableTaskAsync(ContentWorkflowGrain.RunId, Feedback(1), rejection, cancellationToken));
        await cluster.WaitForProgressAsync("hitl-repeat", progress => progress.AwaitingRound == 2, cancellationToken);

        // Round 2 waits for its own response: the repeat didn't answer it, and the writer wasn't asked for a third draft.
        await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
        Assert.Equal(2, (await workflow.GetProgressAsync()).AwaitingRound);
        Assert.Equal(2, cluster.Model.CallsOf(AgentGrain.KeyOf(ScenarioAgents.Writer, "hitl-repeat")));

        // A different, late answer to round 1 is rejected rather than applied to round 2.
        Assert.Equal(DurableSignalResult.Conflict, await workflow.TrySignalDurableTaskAsync(ContentWorkflowGrain.RunId, Feedback(1), Approve, cancellationToken));

        await workflow.SignalDurableTaskAsync(ContentWorkflowGrain.RunId, Feedback(2), Approve, cancellationToken);
        var outcome = await workflow.GetDurableTask<ContentOutcome>(ContentWorkflowGrain.RunId).WaitAsync(cancellationToken);
        Assert.Equal((ContentStatus.Published, "Draft 2"), (outcome.Status, outcome.Title));
        Assert.Single((await workflow.GetProgressAsync()).Events, item => item.Status == ContentStatus.Rejected);
    }

    [Fact(Timeout = 120_000)]
    public async Task CancellingTheWorkflowStopsTheWriterMidDraft()
    {
        const string Reason = "The campaign was withdrawn.";
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await StartAsync(cancellationToken);
        var writer = AgentGrain.KeyOf(ScenarioAgents.Writer, "hitl-cancel");
        var held = cluster.Model.HoldAt(writer, "draft-2", "model-1", fragment: 3);
        var workflow = await StartWorkflowAsync(cluster, "hitl-cancel", Days, cancellationToken);
        await cluster.WaitForProgressAsync("hitl-cancel", progress => progress.AwaitingRound == 1, cancellationToken);
        await workflow.SignalDurableTaskAsync(ContentWorkflowGrain.RunId, Feedback(1), Reject("Make it shorter."), cancellationToken);

        // The writer is mid-way through the rewrite when the workflow is cancelled.
        await held.Reached.WaitAsync(cancellationToken);
        await workflow.GetDurableTask<ContentOutcome>(ContentWorkflowGrain.RunId).CancelAsync(Reason, cancellationToken);
        var outcome = await workflow.GetDurableTask<ContentOutcome>(ContentWorkflowGrain.RunId).WaitAsync(cancellationToken);

        Assert.Equal(new ContentOutcome(ContentStatus.Cancelled, null, null, Reason), outcome);
        Assert.Equal($"Cancelled: {Reason}", (await workflow.GetProgressAsync()).Latest!.Message);

        // The cancellation reached the writer's turn in flight: its model call observed it, and the turn ended cancelled. The
        // turn recorded the request it was answering first, so the log keeps the reviewer's feedback.
        var entries = (await cluster.Client.GetGrain<IAgentGrain>(writer).GetEntriesAsync()).Where(entry => entry.TurnId == "draft-2").ToList();
        Assert.Equal([EntryKind.User, EntryKind.TurnEnded], entries.Select(entry => entry.Kind));
        Assert.Contains("Human Feedback: Make it shorter.", entries[0].Text, StringComparison.Ordinal);
        Assert.Equal((TurnStatus.Cancelled, Reason), (entries[1].Status, entries[1].Text));
        Assert.Empty(cluster.Content.Publications);
    }

    private static ReviewFeedback Reject(string feedback) => new(Approved: false, feedback);

    private static DurableSignal<ReviewFeedback> Feedback(int round) => ContentWorkflowGrain.Feedback.For($"{round}");

    private static async Task<ParityCluster> StartAsync(CancellationToken cancellationToken)
    {
        var cluster = await ParityCluster.StartAsync(cancellationToken);
        cluster.Model.Script(ScenarioAgents.Writer, Scripts.Writer);
        return cluster;
    }

    /// <summary>Starts a workflow as sample 05's client does, and returns once the workflow's grain holds it.</summary>
    private static async Task<IContentWorkflowGrain> StartWorkflowAsync(
        ParityCluster cluster, string workflowId, TimeSpan approvalTimeout, CancellationToken cancellationToken)
    {
        var workflow = cluster.Workflow(workflowId);
        await workflow.RunAsync(new ContentRequest(Scripts.Topic, MaxReviewAttempts: 3, approvalTimeout))
            .WithId(ContentWorkflowGrain.RunId).ScheduleAsync(cancellationToken);
        return workflow;
    }
}
