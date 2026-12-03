using System.ComponentModel;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Durable.Tasks;
using Spikes.MafParity.Agents;
using Spikes.MafParity.Hosting;
using Spikes.MafParity.Workflows;

namespace Spikes.MafParity.Scenarios;

/// <summary>
/// The publisher agent's tools, from MAF's sample 06: start a content workflow, read its status, and pass on a reviewer's
/// feedback. Starting and passing on feedback are durable tools, whose durable operations the turn records, and a fourth
/// tool runs a workflow and waits for its outcome with the turn parked. Durable tools pass <see cref="ToolProbe"/> points
/// in their steps, where a test can crash a silo inside them.
/// </summary>
public static class PublisherTools
{
    public const string Start = "start_content_generation_workflow";
    public const string Status = "get_workflow_status";
    public const string SubmitFeedback = "submit_human_feedback";
    public const string RunAndWait = "run_content_generation_workflow";

    /// <summary>The review settings of sample 06: three rounds, 72 hours each.</summary>
    public static ContentRequest RequestFor(string topic) => new(topic, MaxReviewAttempts: 3, ApprovalTimeout: TimeSpan.FromHours(72));

    /// <summary>The workflow which a call of <see cref="Start"/> or <see cref="RunAndWait"/> creates: named after the call.</summary>
    public static string WorkflowIdOf(ToolContext context) => $"content-{context.CallName}";

    public static IReadOnlyList<AgentTool> All { get; } =
    [
        new DurableTool(
            AIFunctionFactory.Create(
                ([Description("The topic for content generation")] string topic) => string.Empty,
                Start,
                "Starts a content generation workflow and returns the instance ID for tracking.").AsDeclarationOnly(),
            StartAsync),
        new StepTool(AIFunctionFactory.Create(
            GetStatusAsync,
            Status,
            "Gets the status of a workflow and returns a summary of the workflow's current status.")),
        new DurableTool(
            AIFunctionFactory.Create(
                ([Description("The instance ID of the workflow")] string instanceId,
                 [Description("Whether the reviewer approved the content")] bool approved,
                 [Description("The reviewer's feedback")] string feedback) => string.Empty,
                SubmitFeedback,
                "Submits a reviewer's feedback to a content generation workflow. If approved, the workflow publishes the content; "
                + "if rejected, it generates new content.").AsDeclarationOnly(),
            SubmitFeedbackAsync),
        new DurableTool(
            AIFunctionFactory.Create(
                ([Description("The topic for content generation")] string topic) => string.Empty,
                RunAndWait,
                "Runs a content generation workflow to its end, through human review, and returns its outcome.").AsDeclarationOnly(),
            RunAndWaitAsync),
    ];

    /// <summary>
    /// Starts the workflow as a detached root task: it outlives the turn, and the turn's cancellation doesn't reach it. The
    /// start is recorded in the tool's execution, so a replay of the tool reaches the same workflow rather than starting
    /// another; its target and root ID derive from the model's call, which the recorded response fixes, as a replay requires.
    /// </summary>
    private static async DurableTask<string> StartAsync(FunctionCallContent call, ToolContext context)
    {
        var workflowId = WorkflowIdOf(context);
        var workflow = context.Grains.GetGrain<IContentWorkflowGrain>(workflowId);
        var probe = context.Services.GetRequiredService<ToolProbe>();
        await workflow.RunAsync(RequestFor(ToolContext.Argument<string>(call, "topic"))).Detached(ContentWorkflowGrain.RunId).ScheduleAsync();
        await DurableTask.Run(PassStartedAsync).WithId("started");
        return $"Workflow started with instance ID: {workflowId}";

        Task PassStartedAsync(CancellationToken cancellationToken) => probe.PassAsync(context.CallName, "started", workflowId, cancellationToken);
    }

    /// <summary>
    /// Passes the reviewer's feedback to the round under review, in two recorded steps:
    /// <list type="bullet">
    /// <item>The round is read once. Code between durable operations runs again on replay, so a live read would send a replay's
    /// feedback to whichever round the workflow has reached by then.</item>
    /// <item>The send goes through the workflow's review API, which says how it handled the response: it closes rounds at their
    /// deadline and records what it takes. A crash can interrupt the step and run it again; the repeat is then a duplicate.</item>
    /// </list>
    /// </summary>
    private static async DurableTask<string> SubmitFeedbackAsync(FunctionCallContent call, ToolContext context)
    {
        var workflowId = ToolContext.Argument<string>(call, "instanceId");
        var feedback = new ReviewFeedback(ToolContext.Argument<bool>(call, "approved"), ToolContext.Argument<string>(call, "feedback"));
        var workflow = context.Grains.GetGrain<IContentWorkflowGrain>(workflowId);
        var probe = context.Services.GetRequiredService<ToolProbe>();
        var round = await DurableTask.Run<int?>(ReadRoundAsync).WithId("round");
        if (round is not { } awaiting)
        {
            return $"Workflow {workflowId} isn't waiting for feedback.";
        }

        return await DurableTask.Run<FeedbackResult>(SendAsync).WithId("send") switch
        {
            FeedbackResult.Accepted or FeedbackResult.Duplicate when feedback.Approved =>
                $"Approved round {awaiting} of workflow {workflowId}; it will publish the content.",
            FeedbackResult.Accepted or FeedbackResult.Duplicate =>
                $"Rejected round {awaiting} of workflow {workflowId}; it will generate new content.",
            FeedbackResult.Conflict => $"Round {awaiting} of workflow {workflowId} already has a different response.",
            _ => $"Round {awaiting} of workflow {workflowId} is closed: its review has ended.",
        };

        async Task<int?> ReadRoundAsync(CancellationToken cancellationToken) => (await workflow.GetProgressAsync()).AwaitingRound;

        async Task<FeedbackResult> SendAsync(CancellationToken cancellationToken)
        {
            var result = await workflow.SubmitFeedbackAsync(awaiting, feedback);
            await probe.PassAsync(context.CallName, "sent", result.ToString(), cancellationToken);
            return result;
        }
    }

    /// <summary>
    /// A long-running tool: runs the workflow and waits for its outcome. The turn parks durably until then, for as long as the
    /// review takes, holding no thread or activation, and a crash meanwhile loses nothing.
    /// </summary>
    private static async DurableTask<string> RunAndWaitAsync(FunctionCallContent call, ToolContext context)
    {
        var workflowId = WorkflowIdOf(context);
        var workflow = context.Grains.GetGrain<IContentWorkflowGrain>(workflowId);
        var outcome = await workflow.RunAsync(RequestFor(ToolContext.Argument<string>(call, "topic"))).Detached(ContentWorkflowGrain.RunId);
        return JsonSerializer.Serialize(new { instanceId = workflowId, status = outcome.Status.ToString(), outcome.Title, outcome.Reason });
    }

    /// <summary>
    /// Reads the run's execution status and the workflow's latest progress event: MAF's runtime and custom status. The
    /// workflow's grain reports both from an ordinary method, because a step can't poll a task itself.
    /// </summary>
    private static async Task<string> GetStatusAsync(
        [Description("The instance ID of the workflow to check")] string instanceId, AIFunctionArguments arguments)
    {
        var progress = await ToolContext.Of(arguments).Grains.GetGrain<IContentWorkflowGrain>(instanceId).GetProgressAsync();
        if (progress.Execution == nameof(DurableTaskStatus.None))
        {
            return JsonSerializer.Serialize(new { instanceId, error = $"Workflow instance '{instanceId}' not found." });
        }

        var latest = progress.Latest;
        return JsonSerializer.Serialize(new
        {
            instanceId,
            executionStatus = progress.Execution,
            workflowStatus = latest?.Status.ToString() ?? "Drafting",
            round = latest?.Round,
            message = latest?.Message,
            title = latest?.Title,
        });
    }
}
