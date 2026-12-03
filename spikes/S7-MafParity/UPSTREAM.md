# Upstream issues

Five problems that spike S7 found: three in `Microsoft.Orleans.Durable` `10.0.0-nightly.20261130.2.alpha.1` (dotnet/orleans `8ff8c03`), and two in the samples of `microsoft/agent-framework-durable-extension` at `f3dfdd8` (v1.16.0). They are drafted below, ready to file (P0-10). Oagents isn't affected by the fourth and fifth, and works around the first three (see [FINDINGS.md](FINDINGS.md)).

---

## 1. dotnet/orleans: a durable task's status read waits up to 5 s by default

**What happens.** `GetStatusAsync()` on `ScheduledTask`, `DurableTaskReference<T>` and `IDurableTaskManager.GetTask(…)` takes `PollingOptions`, whose default `PollTimeout` is 5 s (`PollingOptions.DefaultPollTimeout`). For a pending task, the call waits for a change for up to that long before it reports `Pending`.

**Why it surprises.** The name reads as a query of the current status, like `OrchestrationMetadata` in Durable Task, and nothing at the call site says it may wait. In spike S7, a grain method returned a workflow's progress together with its run's status:

```csharp
public async Task<WorkflowProgress> GetProgressAsync() =>
    new([.. progress], (await tasks.GetTask<ContentOutcome>(RunId).GetStatusAsync()).ToString());
```

Each call took 5 s while the workflow waited for a reviewer:
- A test suite that polled it took 3 min 48 s instead of 18 s.
- A loop that polled for the "awaiting review" state never saw it: a 3 s review deadline expired between two reads.

Passing `new PollingOptions { PollTimeout = TimeSpan.Zero }` gives the expected behavior.

**Suggestion.** Make the default poll non-blocking, or name the waiting behavior, for example `WaitForStatusChangeAsync(timeout)` beside a non-blocking `GetStatusAsync()`. At least document the default wait on `GetStatusAsync`.

---

## 2. dotnet/orleans: a signal can't be closed at a deadline, and a durable sender can't see a rejection

**What happens.**

- **An occurrence stays open after its deadline.** After `DurableSignal<T>.TryWaitAsync(deadline)` returns `(false, default)`, the signal keeps its latch, as its documentation says. While the task runs on, a signal for that occurrence returns `Accepted` and is recorded, though no code will read it. In spike S7, a review's deadline passed, and the workflow was still telling the reviewer that the review had expired; a late approval through `TrySignalDurableTaskAsync` returned `Accepted` (`AfterTheDeadlineTheReviewApiIsClosedThoughTheSignalStaysOpen`). The approver is told the approval was taken, and the workflow ends `TimedOut`. With an escalation, the task can run on for days, accepting answers to a request it has given up on.
- **A durable sender can't see the outcome.** From a durable execution, `SignalDurableTaskAsync` to another grain completes once the send commits; if the target rejects the signal (a conflict, or an ended task), its inbox dead-letters it, and the sender can't learn that. A tool which passes a reviewer's answer on would tell the user it was delivered, whatever happened to it.

**Suggestion.**

- Let a task close an occurrence, for example `DurableSignal<T>.Close(…)` or an option of `TryWaitAsync` that closes it when the deadline wins, after which a signal returns a new `DurableSignalResult.Closed`.
- Let a durable execution send to another grain and record the target's `DurableSignalResult`, as `IDurableTaskManager.TrySignalAsync` does for the grain's own tasks.

**Workaround in spike S7.** The tool sends from a step, through the workflow's review API, an ordinary method of its grain, which calls `IDurableTaskManager.TrySignalAsync` and returns the result. The API also closes each round itself: it takes an answer only for the round under review, before its deadline, and returns `Closed` otherwise (`AfterTheDeadlineTheReviewApiIsClosedThoughTheSignalStaysOpen`). Oagents' approval API will do the same (P2-07).

---

## 3. dotnet/orleans: a signal recorded before a deadline can lose the race to it

**What happens.** `DurableSignal<T>.TryWaitAsync(deadline)` races the signal's wait against a delay, and the winner is the input which completed first: the candidate whose stored result has the lowest completion sequence (`DurableTaskGrainRuntime.SelectCompletionAsync`). The two inputs complete differently:

- **The delay** completes when the grain's messaging pump processes its resume message (`ResumeDelayFromInbox`). The pump runs on the activation's scheduler between a request's awaits, and the job that wakes it is `[AlwaysInterleave]`, so it needs no request.
- **The signal's wait** completes only when its execution resumes after the signal's record commits. An execution resumes in a segment, a request on the grain, which on a non-reentrant grain waits for the grain's other requests.

So a signal can be recorded before the deadline and still lose. In spike S7, the workflow grain's review API signalled the run with `IDurableTaskManager.TrySignalAsync`, which returned `Accepted` well before the deadline. The test then kept the API's request open past the deadline. The delay's resume was recorded first, `TryWaitAsync` returned `(false, default)`, and the run timed out with the reviewer's answer accepted and unread. In production the window is the rest of the request that sent the signal, such as its journal write, plus any request queued ahead of the wait's segment.

**Why it surprises.** The documentation says the input which completed first wins, and the caller learned `Accepted` before the deadline. Nothing says the outcome depends on the grain's other requests.

**Suggestion.** Complete a signal wait that is an input of a race when the signal's record is staged, as a delay completes when its resume is processed, so the race follows the order in which the signal and the deadline arrived. At least document that a signal recorded before the deadline can lose while the grain is busy.

**Workaround in spike S7.** When the deadline wins, the round closes in a step that honours an answer the review API recorded. The API and the step are both requests on the non-reentrant grain, so they agree on whether the round was answered (`AResponseTheReviewApiTookStandsThoughTheDeadlineWinsTheRace`).

---

## 4. microsoft/agent-framework-durable-extension: samples 05 and 06 let a repeated response answer the next review round

**What happens.** The orchestrations of [sample 05](https://github.com/microsoft/agent-framework-durable-extension/blob/f3dfdd8/dotnet/samples/DurableAgents/ConsoleApps/05_AgentOrchestration_HITL/Program.cs) (lines 77–79) and [sample 06](https://github.com/microsoft/agent-framework-durable-extension/blob/f3dfdd8/dotnet/samples/DurableAgents/ConsoleApps/06_LongRunningTools/Program.cs) wait for every review round under one event name, `HumanApproval` and `HumanFeedback`. Durable Task queues an event that arrives while nothing waits for its name, and the next wait for the name takes it ([documentation](https://learn.microsoft.com/azure/durable-task/common/durable-task-external-events)). So a response that arrives twice answers two rounds:

- **A client that retries.** A reviewer's client sends "rejected: make it shorter", times out, and sends it again. Round 1 takes the first copy, the writer rewrites, and round 2 takes the second copy at once: the rewrite is rejected without a human seeing it, and the writer rewrites again.
- **A tool that runs again.** In sample 06, `SubmitHumanFeedbackAsync` raises the event with `DurableAgentContext.Current.RaiseOrchestrationEventAsync` (line 240), a client call outside the agent run's transaction ([`DurableAgentContext.cs`](https://github.com/microsoft/agent-framework-durable-extension/blob/f3dfdd8/dotnet/src/Microsoft.Agents.AI.DurableTask/DurableAgentContext.cs) lines 118–121). If the worker crashes after the tool ran and before the run commits, the run runs again, the event is raised again, and it answers round 2.

**Suggestion.** Name each round's event after the round, for example `HumanApproval-{iteration}`, so a repeat can only answer its own round, and say why in the samples. Sample 06's tool would then find the round from the workflow's status before raising the event. The samples could also note that a tool's client calls are repeated when a run runs again, as the extension's README says of tool effects.

---

## 5. microsoft/agent-framework-durable-extension: sample 07's stream doesn't separate a run's attempts or a conversation's runs

**What happens.** [`RedisStreamResponseHandler`](https://github.com/microsoft/agent-framework-durable-extension/blob/f3dfdd8/dotnet/samples/DurableAgents/ConsoleApps/07_ReliableStreaming/RedisStreamResponseHandler.cs) appends each update to the stream `agent-stream:{conversationId}` (lines 94 and 215) and writes a `done` entry at the end of a run (line 109). Nothing marks where an attempt or a run begins:

- **A run that runs again.** If the worker crashes mid-run, the run runs again from the start, and the handler appends the new attempt's text after the lost attempt's fragments. A reader shows the beginning of the reply twice.
- **A second run in the conversation.** A reader that starts from the beginning of the stream reads the first run's text, then stops at the first run's `done` entry. It must already know the position after that entry to read the second run.

**Suggestion.** Key the stream by run, for example by the invocation's correlation ID, and write an entry when an attempt starts, which tells readers to discard what an earlier attempt streamed.
