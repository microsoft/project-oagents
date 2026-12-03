using Microsoft.Extensions.AI;
using Orleans.Durable.Tasks;
using Spikes.MafParity.Agents;
using Spikes.MafParity.Hosting;
using Spikes.MafParity.Scenarios;
using Spikes.MafParity.Workflows;

namespace Spikes.MafParity.Tests;

/// <summary>
/// Scenario 2, MAF's sample 06: a publisher agent starts content workflows with a tool, then reads their status and passes
/// on the reviewer's feedback in later turns. Starting and signalling are durable tools, so the turn records them; a fourth
/// tool waits for the workflow's outcome with the turn parked.
/// </summary>
public sealed class LongRunningToolTests
{
    private const string StartRequest = $"Start a content generation workflow for the topic '{Scripts.Topic}'.";

    [Fact(Timeout = 120_000)]
    public async Task ThePublisherStartsAWorkflowAndPassesOnTheReviewersFeedback()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await StartAsync(cancellationToken);
        var publisher = cluster.Agent(ScenarioAgents.Publisher, "pub-steer");

        var started = await RunTurnAsync(publisher, "turn-1", StartRequest, cancellationToken);
        var workflowId = Assert.Single(cluster.WorkflowRunsCreated()).Key.ToString();
        Assert.Contains(workflowId, started.Answer, StringComparison.Ordinal);
        await cluster.WaitForProgressAsync(workflowId, progress => progress.AwaitingRound == 1, cancellationToken);

        var rejected = await RunTurnAsync(publisher, "turn-2", "Reject: The article needs more technical depth.", cancellationToken);
        Assert.Contains("Rejected round 1", rejected.Answer, StringComparison.Ordinal);
        await cluster.WaitForProgressAsync(workflowId, progress => progress.AwaitingRound == 2, cancellationToken);
        await RunTurnAsync(publisher, "turn-3", "Approve the content.", cancellationToken);
        var outcome = await cluster.Workflow(workflowId).GetDurableTask<ContentOutcome>(ContentWorkflowGrain.RunId).WaitAsync(cancellationToken);
        var status = await RunTurnAsync(publisher, "turn-4", "Status of the workflow, please.", cancellationToken);

        Assert.Equal((ContentStatus.Published, "A rewrite that addresses: The article needs more technical depth."), (outcome.Status, outcome.Content));
        Assert.Contains("\"workflowStatus\":\"Published\"", status.Answer, StringComparison.Ordinal);
        Assert.Contains("\"executionStatus\":\"CompletedSuccessfully\"", status.Answer, StringComparison.Ordinal);
        Assert.Single(cluster.Content.Publications);

        // Each turn called the model twice: once for the tool call, once for the answer.
        Assert.Equal(8, cluster.Model.CallsOf(AgentGrain.KeyOf(ScenarioAgents.Publisher, "pub-steer")));
    }

    [Fact(Timeout = 120_000)]
    public async Task ACrashInsideTheStartToolDoesNotStartASecondWorkflow()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await StartAsync(cancellationToken);
        var publisher = cluster.Agent(ScenarioAgents.Publisher, "pub-crash-start");
        var session = AgentGrain.KeyOf(ScenarioAgents.Publisher, "pub-crash-start");
        var call = ToolContext.NameOf(session, "turn-1", "call-turn-1");
        var held = cluster.Probe.HoldFirstPass(call, "started");

        // The tool has started the workflow, but hasn't returned: crash.
        await publisher.RunTurnAsync(new("turn-1", StartRequest)).WithId("turn-1").ScheduleAsync(cancellationToken);
        await held.Reached.WaitAsync(cancellationToken);
        await cluster.CrashHostOfAsync(publisher, cancellationToken);
        var result = await publisher.GetDurableTask<TurnResult>("turn-1").WaitAsync(cancellationToken);

        Assert.Equal(TurnStatus.Completed, result.Status);

        // The tool ran again after the crash, passing its probe a second time, and its recorded start reached the same
        // workflow, named after the model's call: one workflow run was created.
        Assert.Equal(2, cluster.Probe.Passes(call, "started").Count);
        var workflowId = Assert.Single(cluster.WorkflowRunsCreated()).Key.ToString();
        Assert.Equal($"content-{call}", workflowId);
        Assert.Contains(workflowId, result.Answer, StringComparison.Ordinal);

        // The model's tool call wasn't repeated, and the workflow drafted once.
        Assert.Equal((1, 1), (cluster.Model.AttemptsOf(session, "turn-1", "model-1"), cluster.Model.AttemptsOf(session, "turn-1", "model-2")));
        await cluster.WaitForProgressAsync(workflowId, progress => progress.AwaitingRound == 1, cancellationToken);
        Assert.Equal(["draft-1"], WriterTurns(cluster, workflowId));
    }

    [Fact(Timeout = 120_000)]
    public async Task ACrashInsideTheFeedbackToolSendsToTheRoundItRead()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await StartAsync(cancellationToken);
        var publisher = cluster.Agent(ScenarioAgents.Publisher, "pub-crash-feedback");
        var session = AgentGrain.KeyOf(ScenarioAgents.Publisher, "pub-crash-feedback");
        await RunTurnAsync(publisher, "turn-1", StartRequest, cancellationToken);
        var workflowId = Assert.Single(cluster.WorkflowRunsCreated()).Key.ToString();
        await cluster.WaitForProgressAsync(workflowId, progress => progress.AwaitingRound == 1, cancellationToken);
        var call = ToolContext.NameOf(session, "turn-2", "call-turn-2");
        var held = cluster.Probe.HoldFirstPass(call, "sent");

        // The tool has sent the rejection, but its send step hasn't returned. Meanwhile the workflow moves on: it drafts round 2
        // and waits for its review. Then the tool's silo crashes.
        await publisher.RunTurnAsync(new("turn-2", "Reject: Shorter, please.")).WithId("turn-2").ScheduleAsync(cancellationToken);
        await held.Reached.WaitAsync(cancellationToken);
        await cluster.WaitForProgressAsync(workflowId, progress => progress.AwaitingRound == 2, cancellationToken);
        await cluster.CrashHostOfAsync(publisher, cancellationToken);
        var result = await publisher.GetDurableTask<TurnResult>("turn-2").WaitAsync(cancellationToken);

        Assert.Equal(TurnStatus.Completed, result.Status);
        Assert.Contains("Rejected round 1", result.Answer, StringComparison.Ordinal);

        // The interrupted send ran again, to round 1, which the recorded read fixed, not to round 2, where the workflow had moved:
        // the workflow reported a duplicate. A live read would have rejected round 2's draft unseen.
        Assert.Equal(["Accepted", "Duplicate"], cluster.Probe.Passes(call, "sent"));
        var progress = await cluster.Workflow(workflowId).GetProgressAsync();
        Assert.Equal(2, progress.AwaitingRound);
        Assert.Single(progress.Events, item => item.Status == ContentStatus.Rejected);
        Assert.Equal(["draft-1", "draft-2"], WriterTurns(cluster, workflowId));
        Assert.Equal((1, 1), (cluster.Model.AttemptsOf(session, "turn-2", "model-1"), cluster.Model.AttemptsOf(session, "turn-2", "model-2")));
    }

    [Fact(Timeout = 120_000)]
    public async Task ALongRunningToolParksTheTurnUntilTheWorkflowEnds()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await StartAsync(cancellationToken);
        var publisher = cluster.Agent(ScenarioAgents.Publisher, "pub-park");
        var session = AgentGrain.KeyOf(ScenarioAgents.Publisher, "pub-park");

        await publisher.RunTurnAsync(new("turn-1", $"Run a content generation workflow for the topic '{Scripts.Topic}'.")).WithId("turn-1").ScheduleAsync(cancellationToken);
        var workflowId = await WaitForWorkflowAsync(cluster, cancellationToken);
        await cluster.WaitForProgressAsync(workflowId, progress => progress.AwaitingRound == 1, cancellationToken);

        // The turn is parked in its tool call: no model call is pending, and the turn survives a crash of its silo.
        var status = await publisher.GetDurableTask<TurnResult>("turn-1").GetStatusAsync(new PollingOptions { PollTimeout = TimeSpan.Zero }, cancellationToken);
        Assert.Equal(DurableTaskStatus.Pending, status);
        Assert.Equal(1, cluster.Model.CallsOf(session));
        await cluster.CrashHostOfAsync(publisher, cancellationToken);

        // The reviewer approves through the review API, the workflow ends, and its outcome resumes the turn.
        await cluster.Workflow(workflowId).SignalDurableTaskAsync(ContentWorkflowGrain.RunId, ContentWorkflowGrain.Feedback.For("1"), new ReviewFeedback(true, "Approved."), cancellationToken);
        var result = await publisher.GetDurableTask<TurnResult>("turn-1").WaitAsync(cancellationToken);

        Assert.Equal(TurnStatus.Completed, result.Status);
        Assert.Contains("\"status\":\"Published\"", result.Answer, StringComparison.Ordinal);
        Assert.Equal((1, 1), (cluster.Model.AttemptsOf(session, "turn-1", "model-1"), cluster.Model.AttemptsOf(session, "turn-1", "model-2")));
        Assert.Single(cluster.WorkflowRunsCreated());
    }

    [Fact(Timeout = 120_000)]
    public async Task CancellingAParkedTurnLeavesItsWorkflowRunning()
    {
        const string Reason = "The user moved on.";
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await StartAsync(cancellationToken);
        var publisher = cluster.Agent(ScenarioAgents.Publisher, "pub-park-cancel");

        await publisher.RunTurnAsync(new("turn-1", $"Run a content generation workflow for the topic '{Scripts.Topic}'.")).WithId("turn-1").ScheduleAsync(cancellationToken);
        var workflowId = await WaitForWorkflowAsync(cluster, cancellationToken);
        await cluster.WaitForProgressAsync(workflowId, progress => progress.AwaitingRound == 1, cancellationToken);
        await publisher.GetDurableTask<TurnResult>("turn-1").CancelAsync(Reason, cancellationToken);
        var result = await publisher.GetDurableTask<TurnResult>("turn-1").WaitAsync(cancellationToken);

        Assert.Equal((TurnStatus.Cancelled, Reason), (result.Status, result.Reason));

        // The workflow is a detached root: the turn's cancellation ended only its wait, and the review goes on.
        var workflow = cluster.Workflow(workflowId);
        Assert.Equal(1, (await workflow.GetProgressAsync()).AwaitingRound);
        await workflow.SignalDurableTaskAsync(ContentWorkflowGrain.RunId, ContentWorkflowGrain.Feedback.For("1"), new ReviewFeedback(true, "Approved."), cancellationToken);
        Assert.Equal(ContentStatus.Published, (await workflow.GetDurableTask<ContentOutcome>(ContentWorkflowGrain.RunId).WaitAsync(cancellationToken)).Status);

        // The cancelled turn gave its tool call a result when it ended, so the conversation stays valid and the next turn answers:
        // the scripted model, like a model provider, rejects a tool call without a result.
        await RunTurnAsync(publisher, "turn-2", "Thanks.", cancellationToken);
        var closed = Assert.Single(await publisher.GetEntriesAsync(), entry => entry is { Kind: EntryKind.ToolResult, CallId: "call-turn-1" });
        Assert.Equal($"The call didn't complete: the turn ended Cancelled ({Reason}).", closed.Text);
    }

    [Fact(Timeout = 120_000)]
    public async Task TheAgentAnswersOtherMessagesWhileAToolIsParked()
    {
        const string Thanks = "Thanks, I'll wait for the review.";
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await StartAsync(cancellationToken);
        var publisher = cluster.Agent(ScenarioAgents.Publisher, "pub-concurrent");
        var session = AgentGrain.KeyOf(ScenarioAgents.Publisher, "pub-concurrent");

        await publisher.RunTurnAsync(new("turn-1", $"Run a content generation workflow for the topic '{Scripts.Topic}'.")).WithId("turn-1").ScheduleAsync(cancellationToken);
        var workflowId = await WaitForWorkflowAsync(cluster, cancellationToken);
        await cluster.WaitForProgressAsync(workflowId, progress => progress.AwaitingRound == 1, cancellationToken);

        // Turn 1 is parked in its tool, holding no activation, so the agent answers the user's next message. That turn's model
        // call doesn't see turn 1, whose tool call has no result yet.
        await RunTurnAsync(publisher, "turn-2", Thanks, cancellationToken);
        var second = cluster.Model.Calls.Single(call => call.Session == session && call.TurnId == "turn-2");
        Assert.Equal([Thanks], second.Messages.Select(message => message.Text));

        // The review ends the workflow, and turn 1 answers. Its model call sees turn 2, then its own turn, whole.
        await cluster.Workflow(workflowId).SignalDurableTaskAsync(ContentWorkflowGrain.RunId, ContentWorkflowGrain.Feedback.For("1"), new ReviewFeedback(true, "Approved."), cancellationToken);
        var first = await publisher.GetDurableTask<TurnResult>("turn-1").WaitAsync(cancellationToken);
        Assert.Equal(TurnStatus.Completed, first.Status);
        var resumed = cluster.Model.Calls.Single(call => call.Session == session && call.TurnId == "turn-1" && call.Step == "model-2");
        Assert.Equal([ChatRole.User, ChatRole.Assistant, ChatRole.User, ChatRole.Assistant, ChatRole.Tool], resumed.Messages.Select(message => message.Role));
        Assert.Equal(Thanks, resumed.Messages[0].Text);
    }

    private static async Task<ParityCluster> StartAsync(CancellationToken cancellationToken)
    {
        var cluster = await ParityCluster.StartAsync(cancellationToken);
        cluster.Model.Script(ScenarioAgents.Writer, Scripts.Writer);
        cluster.Model.Script(ScenarioAgents.Publisher, Scripts.Publisher);
        return cluster;
    }

    /// <summary>Runs a turn as sample 06's console does: one prompt, then the agent's answer.</summary>
    private static async Task<TurnResult> RunTurnAsync(IAgentGrain agent, string turnId, string request, CancellationToken cancellationToken)
    {
        await agent.RunTurnAsync(new(turnId, request)).WithId(turnId).ScheduleAsync(cancellationToken);
        var result = await agent.GetDurableTask<TurnResult>(turnId).WaitAsync(cancellationToken);
        Assert.Equal((TurnStatus.Completed, null), (result.Status, result.Reason));
        return result;
    }

    /// <summary>
    /// The turns which a workflow asked its writer for. A crash can interrupt the writer's model call, which then runs again
    /// within the same turn, so the turns, not the model calls, show whether a round was drafted twice.
    /// </summary>
    private static IEnumerable<string> WriterTurns(ParityCluster cluster, string workflowId) => cluster.Model.Calls
        .Where(call => call.Session == AgentGrain.KeyOf(ScenarioAgents.Writer, workflowId))
        .Select(call => call.TurnId)
        .Distinct();

    private static async Task<string> WaitForWorkflowAsync(ParityCluster cluster, CancellationToken cancellationToken)
    {
        while (true)
        {
            if (cluster.WorkflowRunsCreated() is [var workflow])
            {
                return workflow.Key.ToString();
            }

            await Task.Delay(TimeSpan.FromMilliseconds(20), cancellationToken);
        }
    }
}
