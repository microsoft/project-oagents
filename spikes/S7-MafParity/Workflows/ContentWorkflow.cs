using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Concurrency;
using Orleans.Durable.Jobs;
using Orleans.Durable.Journaling;
using Orleans.Durable.Tasks;
using Spikes.MafParity.Agents;
using Spikes.MafParity.Scenarios;

namespace Spikes.MafParity.Workflows;

/// <summary>The input of the content workflow, as in MAF's samples 05 and 06.</summary>
[GenerateSerializer, Immutable, Alias("oagents.spike.s7.content-request.v1")]
public sealed record ContentRequest(
    [property: Id(0)] string Topic,
    [property: Id(1)] int MaxReviewAttempts,
    [property: Id(2)] TimeSpan ApprovalTimeout);

/// <summary>A reviewer's response to a draft.</summary>
[GenerateSerializer, Immutable, Alias("oagents.spike.s7.review-feedback.v1")]
public sealed record ReviewFeedback([property: Id(0)] bool Approved, [property: Id(1)] string Feedback);

/// <summary>How the review API handled a reviewer's response.</summary>
[GenerateSerializer, Alias("oagents.spike.s7.feedback-result")]
public enum FeedbackResult
{
    /// <summary>The round under review takes the response, before its deadline.</summary>
    Accepted = 0,

    /// <summary>The round already took this response.</summary>
    Duplicate = 1,

    /// <summary>The round already took a different response.</summary>
    Conflict = 2,

    /// <summary>The round isn't under review: its deadline passed, it hasn't started, or the workflow has ended.</summary>
    Closed = 3,
}

[GenerateSerializer, Alias("oagents.spike.s7.content-status")]
public enum ContentStatus
{
    AwaitingReview = 0,
    Rejected = 1,
    Published = 2,
    TimedOut = 3,
    NotApproved = 4,
    Cancelled = 5,
    Failed = 6,
}

/// <summary>How a content workflow ended.</summary>
[GenerateSerializer, Immutable, Alias("oagents.spike.s7.content-outcome.v1")]
public sealed record ContentOutcome(
    [property: Id(0)] ContentStatus Status,
    [property: Id(1)] string? Title,
    [property: Id(2)] string? Content,
    [property: Id(3)] string? Reason);

/// <summary>
/// A progress event of a content workflow, journaled on its grain: what MAF's samples keep in the orchestration's custom
/// status, which holds one value of at most 16 KB and no history.
/// </summary>
[GenerateSerializer, Immutable, Alias("oagents.spike.s7.workflow-event.v1")]
public sealed record WorkflowEvent([property: Id(0)] ContentStatus Status, [property: Id(1)] int Round, [property: Id(2)] string Message)
{
    [Id(3)]
    public string? Title { get; init; }

    [Id(4)]
    public DateTimeOffset? Deadline { get; init; }

    [Id(5)]
    public string? Feedback { get; init; }
}

/// <summary>A workflow's progress: its events, in order, and the status of its run.</summary>
/// <param name="Events">The workflow's progress events.</param>
/// <param name="Execution">
/// The run's <see cref="DurableTaskStatus"/>: <c>None</c> when the grain holds no run. Durable code, such as a tool step,
/// can't poll a task itself, so the workflow's grain reports it from an ordinary method.
/// </param>
[GenerateSerializer, Immutable, Alias("oagents.spike.s7.workflow-progress.v1")]
public sealed record WorkflowProgress([property: Id(0)] WorkflowEvent[] Events, [property: Id(1)] string Execution)
{
    public WorkflowEvent? Latest => Events.LastOrDefault();

    /// <summary>The round whose draft awaits review, if any.</summary>
    public int? AwaitingRound => Latest is { Status: ContentStatus.AwaitingReview } latest ? latest.Round : null;
}

/// <summary>The writer's structured output.</summary>
public sealed record GeneratedContent(string Title, string Content)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Reads the writer's answer; a cancelled turn means the workflow itself is being cancelled.</summary>
    public static GeneratedContent From(TurnResult turn)
    {
        ArgumentNullException.ThrowIfNull(turn);
        return turn.Status switch
        {
            TurnStatus.Completed => JsonSerializer.Deserialize<GeneratedContent>(turn.Answer ?? "", Json)
                ?? throw new InvalidOperationException("The writer answered with no content."),
            TurnStatus.Cancelled => throw new OperationCanceledException($"The writer's turn was cancelled: {turn.Reason}"),
            _ => throw new InvalidOperationException($"The writer's turn ended {turn.Status}: {turn.Reason}"),
        };
    }

    public string ToJson() => JsonSerializer.Serialize(this, Json);
}

/// <summary>A content workflow: one run, the root task <see cref="ContentWorkflowGrain.RunId"/>, on a grain per workflow.</summary>
[Alias("oagents.spike.s7.content-workflow")]
public interface IContentWorkflowGrain : IGrainWithStringKey
{
    /// <summary>
    /// Drafts an article with the writer agent and asks a human to review it, round after round, until the reviewer approves
    /// it, a review times out, or the rounds run out: MAF's sample 05 orchestration.
    /// </summary>
    [Alias("run")]
    DurableTask<ContentOutcome> RunAsync(ContentRequest request);

    [Alias("progress"), AlwaysInterleave]
    Task<WorkflowProgress> GetProgressAsync();

    /// <summary>
    /// The review API: delivers a reviewer's response for <paramref name="round"/>, and says how it was handled, which a durable
    /// execution's own signal to another grain can't learn. The round's signal stays open after its deadline while the
    /// workflow runs on, so the API closes the round itself: it takes a response only for the round under review, before its
    /// deadline, records it, and judges repeats and conflicts by that record. The workflow honours every response the API
    /// took, including one whose signal lost the round's race to the deadline.
    /// </summary>
    [Alias("submit-feedback")]
    Task<FeedbackResult> SubmitFeedbackAsync(int round, ReviewFeedback feedback);
}

/// <summary>
/// The content workflow as a durable task. Writer turns are durable calls to the writer agent's grain, recorded once. Each
/// review round waits for its own occurrence of the <see cref="Feedback"/> signal, racing a durable deadline. Durable
/// cancellation reaches into a writer turn in flight.
/// </summary>
public sealed class ContentWorkflowGrain(
    [FromKeyedServices(ContentWorkflowGrain.ProgressState)] IDurableLog<WorkflowEvent> progress,
    [FromKeyedServices(ContentWorkflowGrain.AnswersState)] IDurableDictionary<int, ReviewFeedback> answers,
    [FromKeyedServices(DurableJobTimeProviderNames.DurableJobs)] TimeProvider clock,
    IDurableTaskManager tasks,
    ContentServices services) : DurableGrain, IContentWorkflowGrain
{
    public const string ProgressState = "progress";

    /// <summary>The responses which the review API took, by round.</summary>
    public const string AnswersState = "answers";

    /// <summary>The root ID of a workflow's run on its grain.</summary>
    public const string RunId = "run";

    /// <summary>
    /// The reviewer's response. Each round waits for its own occurrence, <c>Feedback.For(round)</c>, which latches the first
    /// value it receives: a repeated response is a duplicate, and it can't answer a later round.
    /// </summary>
    public static readonly DurableSignal<ReviewFeedback> Feedback = new("feedback");

    public async DurableTask<ContentOutcome> RunAsync(ContentRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var workflowId = this.GetPrimaryKeyString();
        var writer = GrainFactory.GetGrain<IAgentGrain>(AgentGrain.KeyOf(ScenarioAgents.Writer, workflowId));
        try
        {
            var content = GeneratedContent.From(await writer.RunTurnAsync(
                new("draft-1", $"Write a short article about '{request.Topic}' in less than 300 words.")).WithId("draft-1"));
            for (var round = 1; round <= request.MaxReviewAttempts; round++)
            {
                // Logical time: a replay computes the same deadline, and a delay keeps the due time it first recorded.
                var deadline = DurableTask.Current.UtcNow + request.ApprovalTimeout;
                await DurableTask.Run(NotifyAsync).WithId($"notify-{round}");
                var (received, feedback) = await Feedback.For($"{round}").TryWaitAsync(deadline).WithId($"review-{round}");
                if (!received)
                {
                    // The race goes to the input recorded first, and a signal is recorded as the wait's result only once the
                    // wait resumes, which the deadline's resume can precede: the API can take a response before the deadline
                    // that loses. The round closes in a step, which honours a response the API took. The API takes none once
                    // the round is closed, and the two exclude each other on the grain, so they agree.
                    var taken = await DurableTask.Run(CloseRound).WithId($"close-{round}");
                    if (taken is null)
                    {
                        await DurableTask.Run(NotifyExpiredAsync).WithId("expiry-notice");
                        return new(ContentStatus.TimedOut, content.Title, null, $"Human approval timed out after {request.ApprovalTimeout}.");
                    }

                    feedback = taken;
                }

                if (feedback.Approved)
                {
                    await DurableTask.Run(PublishAsync).WithId("publish");
                    return new(ContentStatus.Published, content.Title, content.Content, null);
                }

                await DurableTask.Run(RecordRejection).WithId($"rejected-{round}");
                content = GeneratedContent.From(await writer.RunTurnAsync(new($"draft-{round + 1}", $"""
                    The content was rejected by a human reviewer. Please rewrite the article incorporating their feedback.

                    Human Feedback: {feedback.Feedback}
                    """)).WithId($"draft-{round + 1}"));

                // The notification and its progress event commit with the step's result. The notification service
                // deduplicates by the step's idempotency key, because a step that a crash interrupts runs again.
                async Task NotifyAsync(CancellationToken cancellationToken)
                {
                    await services.NotifyAsync(IdempotencyKey(), workflowId, round, content, cancellationToken);
                    progress.Append(new(ContentStatus.AwaitingReview, round, "Requesting human feedback.") { Title = content.Title, Deadline = deadline });
                }

                // The response which the review API took for the round, if any; otherwise the round times out.
                ReviewFeedback? CloseRound(CancellationToken cancellationToken)
                {
                    if (answers.TryGetValue(round, out var answer))
                    {
                        return answer;
                    }

                    progress.Append(new(ContentStatus.TimedOut, round, $"Human approval timed out after {request.ApprovalTimeout}."));
                    return null;
                }

                Task NotifyExpiredAsync(CancellationToken cancellationToken) =>
                    services.NotifyExpiredAsync(IdempotencyKey(), workflowId, round, cancellationToken);

                async Task PublishAsync(CancellationToken cancellationToken)
                {
                    await services.PublishAsync(IdempotencyKey(), workflowId, content, cancellationToken);
                    progress.Append(new(ContentStatus.Published, round, "Content published.") { Title = content.Title });
                }

                void RecordRejection(CancellationToken cancellationToken) =>
                    progress.Append(new(ContentStatus.Rejected, round, "Content rejected; regenerating.") { Feedback = feedback.Feedback });
            }

            await DurableTask.Run(RecordNotApproved).WithId("not-approved");
            return new(ContentStatus.NotApproved, content.Title, null, $"Not approved after {request.MaxReviewAttempts} rounds.");

            void RecordNotApproved(CancellationToken cancellationToken) =>
                progress.Append(new(ContentStatus.NotApproved, request.MaxReviewAttempts, $"Not approved after {request.MaxReviewAttempts} rounds."));
        }
        catch (OperationCanceledException) when (DurableTask.Current.IsTaskCancellationRequested)
        {
            var reason = DurableTask.Current.TaskCancellationReason;
            await DurableTask.Run(RecordCancellation).WithId("cancelled").Shielded();
            return new(ContentStatus.Cancelled, null, null, reason);

            void RecordCancellation(CancellationToken cancellationToken) =>
                progress.Append(new(ContentStatus.Cancelled, progress.LastOrDefault()?.Round ?? 0, $"Cancelled: {reason}"));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await DurableTask.Run(RecordFailure).WithId("failed");
            return new(ContentStatus.Failed, null, null, exception.Message);

            void RecordFailure(CancellationToken cancellationToken) =>
                progress.Append(new(ContentStatus.Failed, progress.LastOrDefault()?.Round ?? 0, exception.Message));
        }

        string IdempotencyKey() => $"{this.GetGrainId()}/{DurableTask.Current.Id}/{DurableTask.Current.Incarnation:N}";
    }

    public async Task<WorkflowProgress> GetProgressAsync()
    {
        DurableTaskStatus execution;
        try
        {
            // A zero timeout reads the status as it is; by default a poll of a pending task waits up to 5 s for a change.
            execution = await tasks.GetTask<ContentOutcome>(RunId).GetStatusAsync(new PollingOptions { PollTimeout = TimeSpan.Zero });
        }
        catch (DurableTaskNotFoundException)
        {
            execution = DurableTaskStatus.None;
        }

        return new([.. progress], execution.ToString());
    }

    public async Task<FeedbackResult> SubmitFeedbackAsync(int round, ReviewFeedback feedback)
    {
        if (answers.TryGetValue(round, out var taken))
        {
            return taken == feedback ? FeedbackResult.Duplicate : FeedbackResult.Conflict;
        }

        // The deadline is on the clock of the run's logical time. The grain isn't reentrant and the API doesn't interleave, so
        // the round's closing step, a request on the grain, can't run between the check and the record of the response: it
        // finds the record and honours it, or the API finds the round closed. The signal commits with the record.
        if (progress.LastOrDefault() is not { Status: ContentStatus.AwaitingReview, Deadline: { } deadline } awaiting
            || awaiting.Round != round
            || clock.GetUtcNow() >= deadline)
        {
            return FeedbackResult.Closed;
        }

        answers[round] = feedback;
        var result = await tasks.TrySignalAsync(RunId, Feedback.For($"{round}"), feedback);
        if (result is DurableSignalResult.Accepted or DurableSignalResult.Duplicate)
        {
            await services.AnswerAcceptedAsync(CancellationToken.None);
            return FeedbackResult.Accepted;
        }

        // The run refused the response, such as one which a client signalled directly holds another: drop its record too.
        answers.Remove(round);
        await WriteStateAsync();
        return result == DurableSignalResult.Conflict ? FeedbackResult.Conflict : FeedbackResult.Closed;
    }
}
