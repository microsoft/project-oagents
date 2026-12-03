# Spike S7: MAF's durable extension scenarios on the Oagents turn engine

- **Item:** P0-09. **Informs:** design plan §5.1, §5.2, §6.5 and §16; P2-03, P2-06, P2-07, P2-10, P2-14, P3-01, P3-05, P3-09 and P0-10.
- **Built on:**
  - Orleans `10.0.0-nightly.20261130.2`, `Microsoft.Orleans.Durable` `…alpha.1` (dotnet/orleans `8ff8c03`), `Microsoft.Extensions.AI.Abstractions` 11.0.1.
  - The turn engine of spike S1, with the streaming drafts of spike S3.
- **Compared with:** [`microsoft/agent-framework-durable-extension`](https://github.com/microsoft/agent-framework-durable-extension) at `f3dfdd8` (v1.16.0), .NET console samples [05](https://github.com/microsoft/agent-framework-durable-extension/tree/f3dfdd8/dotnet/samples/DurableAgents/ConsoleApps/05_AgentOrchestration_HITL) (human in the loop), [06](https://github.com/microsoft/agent-framework-durable-extension/tree/f3dfdd8/dotnet/samples/DurableAgents/ConsoleApps/06_LongRunningTools) (long-running tools) and [07](https://github.com/microsoft/agent-framework-durable-extension/tree/f3dfdd8/dotnet/samples/DurableAgents/ConsoleApps/07_ReliableStreaming) (reliable streaming). The extension's side comes from its source and documentation; this spike didn't run it, which takes Durable Task Scheduler and, for sample 07, Redis.
- **Verdict:**
  - **The three scenarios pass** on the S1 turn engine, each with crash and cancellation variants: 19 tests, green in five runs out of five. Each fix that the scenarios needed was checked by undoing it: its test then fails.
  - **Oagents gives the scenarios stronger guarantees with no external engine.** The extension makes an agent's run one entity operation, whose state commits at its end. Oagents records each model and tool call of a turn. Five differences follow:
    - **After a crash, MAF runs the whole run again**, calling the model and every tool again; Oagents resumes at the step the crash interrupted.
    - **A tool's side effects:** only starting an orchestration commits with a MAF run. Raising an event is a separate call, which a run that runs again repeats. An Oagents *durable tool* records what it starts and reads, so a crash inside it starts nothing twice and sends nothing to the wrong round.
    - **Waiting:** a MAF run can't wait durably, so sample 06's agent returns at once and the user polls. An Oagents tool can park its turn until the work ends, across crashes, and the agent answers other messages meanwhile.
    - **Cancellation:** MAF can't cancel a durable agent run. Oagents cancels turns and workflows with a reason, and the cancellation reaches an agent turn that a workflow is waiting for.
    - **Streaming:** MAF's sample streams through an application's Redis handler. Oagents' turn streams into a draft of its conversation log, which reports a lost draft and keeps the committed reply.
  - **One hazard is in the samples as written:** they wait for every review round under one event name, and Durable Task queues events by name, so a repeated response answers the next round. Oagents waits for each round's own signal, which keeps one value.
  - **Neither side closes a request at its deadline.** After a timed-out wait, a late answer is accepted unread, by MAF's queue and by an Orleans signal while the task runs on. In Orleans, a signal recorded before the deadline can even lose the race: its wait is recorded only when the execution resumes, which the grain's other requests can delay. The spike's review API closes each round itself, and the workflow honours every answer the API took; approvals and human tasks need the same (P2-07, P3-05).
  - **Building the scenarios set five rules for the turn engine** (P2-03, P2-06, P2-10):
    - a turn records its user message first;
    - a turn that ends gives each unanswered tool call a result, because model providers reject a call without one;
    - each model call sees whole turns, because a parked turn lets other turns of the session run;
    - a durable tool reads changing state, and sends signals, in recorded steps;
    - a session streams one reply at a time, because the agent's grain isn't reentrant, so the resume cursor tracks one draft.
  - **The gap list is now acceptance tests** for P2-14 and P3-09, and refines the scope of P2-03, P2-06, P2-07, P3-01 and P3-05.
  - **Five upstream issues are [drafted](UPSTREAM.md):** three for Orleans, two for the extension's samples.

## What was built

| Folder | Contents |
|---|---|
| [`Agents/`](Agents/) | The turn engine, [`AgentGrain`](Agents/AgentGrain.cs): spike S1's loop of recorded model and tool steps, whose model steps stream into a draft of the conversation log as in spike S3. Two kinds of [tools](Agents/AgentTools.cs):<br>• a *step tool* runs as one recorded step and gets an idempotency key (spike S1);<br>• a *durable tool* is part of the turn's durable execution: what it starts and waits for is recorded, and it reads and sends in recorded steps |
| [`Workflows/`](Workflows/) | Sample 05's orchestration as a durable task, [`ContentWorkflowGrain`](Workflows/ContentWorkflow.cs): writer turns are durable calls to the writer agent, and each review round races its own feedback signal against a durable deadline. Progress events are journaled on the workflow's grain, where MAF keeps a custom status |
| [`Scenarios/`](Scenarios/) | The three samples' agents: a writer, a publisher with sample 06's tools plus a tool that waits for the workflow, and a travel planner with sample 07's tools. A notifier and a content management system that deduplicate by idempotency key |
| [`Hosting/`](Hosting/) | Two in-process silos that share one journal store. A scripted streaming model that can hold any attempt of any step before any fragment, and rejects a conversation whose tool calls lack results, as model providers do. Points inside durable tools where a test can crash a silo ([`ToolProbe`](Hosting/ToolProbe.cs)). Spike S3's resume cursor and resilient reader, and a transcript of what a client shows |
| [`Tests/`](Tests/) | One class per scenario: [`HumanInTheLoopTests`](Tests/HumanInTheLoopTests.cs) (8), [`LongRunningToolTests`](Tests/LongRunningToolTests.cs) (6) and [`ReliableStreamingTests`](Tests/ReliableStreamingTests.cs) (5) |

## Results

| Acceptance criterion | Result | Evidence |
|---|---|---|
| The three scenarios pass | ✅ | The tables below: the samples' flows, and their crash and cancellation variants |
| Gap list captured as acceptance tests for Phases 2–3 | ✅ | [The gap list](#the-gap-list-acceptance-tests-for-phases-2-and-3), added to P2-14 and P3-09 in the implementation plan |

### Scenario 1: human in the loop, with a deadline (sample 05)

A workflow drafts an article with the writer agent, then asks a reviewer, round after round, until the reviewer approves it, a review times out, or the rounds run out.

| Behavior | MAF's durable extension | Oagents | Test |
|---|---|---|---|
| Reject with feedback, rewrite, approve, publish | ✅ An orchestration; `WaitForExternalEvent` with a timeout; the writer's session entity keeps the first draft | ✅ The same flow. The writer's session kept the first round, so the rewrite saw the first draft and the feedback | `TheReviewerRejectsThenApprovesAndTheRewriteIsPublished` |
| No answer before the deadline | ✅ The wait throws, and the sample fails the orchestration with a `TimeoutException` | ✅ The deadline wins its race with the signal; the workflow tells the reviewer and ends `TimedOut`. A response once it has ended is rejected (`TaskCompleted`) | `AReviewWhichMissesItsDeadlineTimesOut` |
| A response after the deadline, while the workflow still runs | ◐ Raising an event reports nothing; the event waits in the queue, unread | ✅ The review API refuses it: `Closed`. The round's signal itself keeps its latch after the deadline, until the workflow ends, so a direct signal is still accepted, though no code reads it | `AfterTheDeadlineTheReviewApiIsClosedThoughTheSignalStaysOpen` |
| A response just before the deadline, whose wait the deadline overtakes | ◐ Raising an event reports nothing, so a response that loses to the timer isn't told so | ✅ The review API took the response (`Accepted`), but the deadline won the round's race: its resume was recorded before the signal's wait resumed. The round's closing step found the API's record, and the workflow published. Without that step, it timed out | `AResponseTheReviewApiTookStandsThoughTheDeadlineWinsTheRace` |
| A silo crash while the workflow waits | ✅ The orchestration replays its history | ✅ The response activates the workflow on the other silo. Nothing ran twice: one draft, one notification, one publication | `ASiloCrashWhileAwaitingReviewLosesNothing` |
| The deadline passes after a crash, with nobody calling | ✅ A durable timer | ✅ A durable delay. Its wake-up is a Durable Job, whose shard the surviving silo adopts when the crashed one is declared dead | `TheDeadlineOutlivesASiloCrash` |
| A repeated response, as from a client that retries | ❌ Durable Task queues events that arrive while nothing waits for their name, and the next wait for the name takes one. The sample uses one name for every round, so the repeat answers round 2 | ✅ Each round waits for its own occurrence of the signal, which keeps its first value. The repeat is `Duplicate`; a different late answer to round 1 is `Conflict`; round 2 still waits | `ARepeatedResponseCannotAnswerTheNextRound` |
| Cancelling the workflow while the writer drafts | ◐ The orchestration can be terminated, which runs no code of it; the agent's run in flight isn't stopped, because durable agent runs can't be cancelled | ✅ The cancellation, with its reason, reaches the writer's model call; the writer's turn and the workflow end `Cancelled` with the reason, the writer's log keeps the request it was answering, and nothing is published | `CancellingTheWorkflowStopsTheWriterMidDraft` |

### Scenario 2: long-running tools (sample 06)

A publisher agent starts the content workflow with a tool, then, in later turns, reads its status and passes on the reviewer's feedback.

| Behavior | MAF's durable extension | Oagents | Test |
|---|---|---|---|
| Start, reject, approve, report the status | ✅ | ✅ Each turn calls the model twice; one workflow; one publication | `ThePublisherStartsAWorkflowAndPassesOnTheReviewersFeedback` |
| A crash inside the start tool, after the start | ◐ The run runs again: the model and the tool again. Starting the orchestration commits with the run, so the lost attempt started nothing, and there is one workflow | ✅ The tool runs again, and its recorded start reaches the same workflow, named after the model's call: one workflow, and no second model call. Naming the workflow randomly instead started a second one | `ACrashInsideTheStartToolDoesNotStartASecondWorkflow` |
| A crash inside the feedback tool, after the send, once the workflow has moved to round 2 | ❌ The run runs again and raises the event again: `RaiseOrchestrationEventAsync` is a client call, outside the run's transaction. The repeat waits in the queue and answers round 2 | ✅ The send runs again, to round 1, which a recorded step read; the workflow reports a duplicate, and round 2 still waits. Reading the round outside a step instead rejected round 2 unseen | `ACrashInsideTheFeedbackToolSendsToTheRoundItRead` |
| A tool waits for the workflow's outcome | ❌ A run is one entity operation, which can't wait durably; the sample returns at once and lets the user poll | ✅ The turn parks in the tool, holding no thread or activation, survives a crash of its silo, and answers once the workflow ends | `ALongRunningToolParksTheTurnUntilTheWorkflowEnds` |
| Another message while a tool waits | ❌ A run can't wait, and a session's runs are serialized entity operations | ✅ The agent answers. That turn's model call doesn't see the waiting turn, whose tool call has no result yet; the waiting turn's answer sees both turns, whole | `TheAgentAnswersOtherMessagesWhileAToolIsParked` |
| Cancelling the waiting turn | ❌ No cancellation | ✅ The turn ends `Cancelled`, giving its tool call a result, so the session's next turn works. The workflow is a detached task, so it carries on and publishes | `CancellingAParkedTurnLeavesItsWorkflowRunning` |

### Scenario 3: reliable streaming (sample 07)

A travel planner calls two tools, then streams a long itinerary. The client starts the run fire-and-forget, reads the stream from a cursor, stops, and resumes.

| Behavior | MAF's durable extension | Oagents | Test |
|---|---|---|---|
| Read with a cursor, stop, resume | ✅ An application's Redis Streams handler; the entry ID is the cursor; the reader polls every second | ✅ The conversation log's draft; spike S3's resume token is the cursor; reads are pushed, with keep-alives. Each fragment shown once and in order; the reply is the committed message | `AnInterruptedReaderResumesFromItsCursor` |
| A silo crash mid-stream | ❌ The run runs again from the start: the first model call and both tools again. The handler appends the second attempt to the same stream after the first attempt's fragments, with no marker, so a reader shows the beginning twice | ✅ The reader is told the draft was lost, then the replacement streams on the same read. The tools and the first model call aren't repeated; the interrupted model call runs again | `ASiloCrashMidStreamResumesWithoutRepeatingTheToolsOrTheFirstModelCall` |
| Cancelling mid-stream | ❌ No cancellation | ✅ The draft is abandoned with `Cancelled: {reason}`, and the turn ends `Cancelled` | `CancellingAStreamingTurnReportsItsAbandonedDraft` |
| A client that returns after the turn | ◐ The stream expires after its TTL (10 minutes in the sample); then only the session's state holds the reply | ✅ From a cursor inside the draft: the commit, then the reply, with nothing repeated. From the start: the whole conversation. Nothing expires; retention is a history policy (P2-08) | `AClientWhichComesBackAfterTheTurnGetsTheReply` |

## Semantic differences

The item asked for the differences in per-step recording, cancellation and streaming. Each row cites the extension at `f3dfdd8`.

| | MAF's durable extension | Oagents (spikes S1, S3 and S7) |
|---|---|---|
| **What is recorded** | An agent's run is one entity operation, whose state commits at its end. Tool effects and external history writes aren't part of that transaction, and tools "still need their own idempotency guarantees" ([`README.md`](https://github.com/microsoft/agent-framework-durable-extension/blob/f3dfdd8/dotnet/src/Microsoft.Agents.AI.DurableTask/README.md) lines 76–78) | Every model call and every tool call is a step, recorded once. A crash repeats only the step it interrupted, and a repeated tool call carries the same idempotency key |
| **What a tool can do durably** | Start an orchestration, which commits with the run ([`DurableAgentContext.cs`](https://github.com/microsoft/agent-framework-durable-extension/blob/f3dfdd8/dotnet/src/Microsoft.Agents.AI.DurableTask/DurableAgentContext.cs) line 86). Reading a status and raising an event are client calls (lines 106–121), repeated when the run runs again | A durable tool starts detached work and waits for it as part of the turn's execution, so a replay repeats neither. It reads changing state and sends signals in recorded steps |
| **Waiting** | A run can't wait durably: a tool that waited would hold the session's operation | A tool can park the turn on a child task, a signal or a delay, for days, across crashes |
| **Turns of one session** | Serialized: a session's runs are entity operations, one at a time | A parked turn holds no activation, so other turns run meanwhile; each model call sees whole turns |
| **Cancellation** | Unsupported for durable agent runs ([`DurableAIAgent.cs`](https://github.com/microsoft/agent-framework-durable-extension/blob/f3dfdd8/dotnet/src/Microsoft.Agents.AI.DurableTask/DurableAIAgent.cs) line 196); a cancelled invocation stays retryable rather than ending ([`README.md`](https://github.com/microsoft/agent-framework-durable-extension/blob/f3dfdd8/dotnet/src/Microsoft.Agents.AI.DurableTask/README.md) lines 80–82). An orchestration can be terminated, which runs none of its code | Durable and cooperative, with a reason, down the tree of tasks, including to agent turns on other grains. Cleanup runs in shielded steps, and detached tasks carry on |
| **External events** | Queued by name; the next wait for the name takes one ([Durable Task documentation](https://learn.microsoft.com/azure/durable-task/common/durable-task-external-events)). Raising one reports nothing about how the orchestration handles it | A signal keeps the first value per name and task; `For(occurrence)` names each round's own signal. A repeat is `Duplicate` and a different value `Conflict`; once the task has ended, an occurrence without a value rejects a signal (`TaskCompleted`). After a deadline, an occurrence stays open while the task runs, and a signal recorded before the deadline can still lose the race to it. A client, or a step through an ordinary grain method, learns the outcome; a durable execution's own send to another grain doesn't |
| **Streaming** | Clients can't stream from a durable agent ([`DurableAIAgentProxy.cs`](https://github.com/microsoft/agent-framework-durable-extension/blob/f3dfdd8/dotnet/src/Microsoft.Agents.AI.DurableTask/DurableAIAgentProxy.cs) line 108). An `IAgentResponseHandler` gets the run's updates inside the entity operation, which commits only after the handler consumed them all ([`AgentEntity.cs`](https://github.com/microsoft/agent-framework-durable-extension/blob/f3dfdd8/dotnet/src/Microsoft.Agents.AI.DurableTask/AgentEntity.cs) lines 596–600). Sample 07's handler writes Redis Streams, one per conversation, with a TTL, read by polling | Drafts of the journaled conversation log, never journaled themselves. A lost draft is reported with its reason; the committed message is authoritative; reads are pushed and resume from a cursor; no Redis |
| **Progress** | A custom status: one value of at most 16 KB, with no history (sample 06, line 78) | Progress events journaled on the workflow's grain |
| **Infrastructure** | Durable Task Scheduler, or its emulator; Redis for streaming | The Orleans cluster and its journal storage |

## How it works

- **Durable tools.** A durable tool is an `async DurableTask<string>` function. The turn awaits it under the ID `tool-{call ID}`, which makes it a child execution of the turn with its own recorded result, then records that result in the conversation in a shielded step. A crash inside the tool replays the tool's body, whose durable operations return what they recorded:
  - `StartAsync` starts the workflow as a detached root task under a fixed root ID, on a grain named after the model's call. Orleans records a detached start under its target and root ID, so a replay must compute the same ones to find the record: the model's call ID, which the recorded response fixes, provides them. Named randomly, the replay started a second workflow.
  - `SubmitFeedbackAsync` reads the round under review in one recorded step, then sends the feedback in another, through the workflow's review API, an ordinary method of its grain. The API signals the run with `IDurableTaskManager.TrySignalAsync` and returns a `FeedbackResult` (`Accepted`, `Duplicate`, `Conflict` or `Closed`), so the tool can tell the user the truth. A durable execution's own signal to another grain would commit with the turn but couldn't see a rejection. If a crash interrupts the send step, it runs again, and the API reports the repeat as a duplicate.
  - `RunAndWaitAsync` starts the workflow and awaits it: the turn parks until the workflow ends.
- **Reading state in a durable tool.** Code between durable operations runs again on every replay. If a tool read live state directly, such as the round under review, a replay after the workflow moved on would send to the next round. Orleans' analyzers flag such code: grain state (`ORLEANS0200`), non-deterministic values (`ORLEANS0201`) and awaited calls (`ORLEANS0202`) outside steps. Suppressing `ORLEANS0202` to read the round outside a step, the crash test rejected round 2 unseen.
- **The conversation a model call sees.**
  - A turn records its user message in its first step, so a turn that a workflow starts directly shows what it answers even when it ends before its model answers.
  - A turn that ends with tool calls unanswered (cancelled, failed, at its step limit) gives each a result saying so, before its end, so the session's history stays valid.
  - A parked turn holds no activation, so other turns of the session can run. A model call sees the ended turns, each whole and in the order the turns began, then its own turn; a turn still running elsewhere is left out.
  - The scripted model rejects a conversation in which a tool call lacks its result, as model providers do, so every test checks these rules.
- **Review rounds.** Round *n* waits with `Feedback.For(n).TryWaitAsync(deadline)`, a race between the signal and a durable delay. The deadline is computed from the execution's logical time, so a replay computes the same one, and a delay keeps the due time it recorded first. Orleans' analyzer flags a repeated wait for one signal name (`ORLEANS0214`).
- **Closing a round.** A round's signal stays open after its deadline while the workflow runs on, so the review API decides which answers count. It records an answer only for the round under review, before its deadline by the Durable Jobs clock, and returns `Closed` otherwise. When the deadline wins the race, the round closes in a step, `close-{n}`, which honours an answer the API recorded and otherwise records the timeout. The race can't settle this alone:
  - It goes to the input recorded first, and a signal's wait is recorded only when its execution resumes, in a request on the grain.
  - The deadline's resume needs no request: the grain's message pump records it, even while a request awaits.
  - So an answer that the API took before the deadline loses if the API's request is still open at the deadline, as during its journal write.

  The API and the closing step are both requests on the non-reentrant grain, so one sees the other's record, and they agree on whether the round was answered.
- **One reply streams at a time.** A model step is one segment of its turn's execution, and a segment is a request on the agent's grain, which isn't reentrant. So a session streams one draft at a time, even while its turns overlap, and the resume cursor, which tracks one draft, stays valid. Marked `[Reentrant]`, the grain streamed two drafts at once.
- **Workflow status.** A durable task body can't poll a task: the runtime throws "A durable task body can't poll a task". The status tool, which runs in a step, calls the workflow's grain, whose ordinary method reads its run through `IDurableTaskManager`. That read passes `PollTimeout = 0`: by default, a status poll of a pending task waits up to 5 s for a change.
- **Cancellation.** Cancelling the workflow's root task cancels the writer's turn, an attached child on another grain. The writer's model call observes the step's cancellation token, its draft is abandoned with the reason, and its turn returns `Cancelled`. The workflow then records the reason in a shielded step.
- **Test seams.** Durable tools pass [`ToolProbe`](Hosting/ToolProbe.cs) points in their steps (`started`, `sent`), where a test holds a call to crash a silo inside the tool, and counts the passes. The scripted model can hold any attempt of any step before any fragment. The content services can hold an expiry notice, and the review API once it accepted an answer, which keeps its request open as a slow journal write does.
- **How the tests were checked.** Each fix was undone, and its test failed:
  - without results for unanswered calls, the turn after a cancelled one failed: "tool calls without results";
  - with unfinished turns in the history, the turn sent while a tool waited failed the same way;
  - without the recorded user message, the cancelled writer turn's log lost the reviewer's feedback;
  - with the round read outside a step (and `ORLEANS0202` suppressed), the replay rejected round 2;
  - with a random workflow name, the crash started a second workflow;
  - with the closing step ignoring the API's record, the workflow timed out after the API had accepted the answer;
  - with the agent's grain marked `[Reentrant]`, a session streamed two drafts at once.

## The gap list: acceptance tests for Phases 2 and 3

Each row is a behavior that MAF's durable extension doesn't offer, or a rule this spike found, as an acceptance test for the item that productizes it. The implementation plan adds them to P2-14 and P3-09; the items in the last column own the behavior.

| # | Acceptance test | Shown by | Owner |
|---|---|---|---|
| 1 | A crash after a tool call, before the model's answer, repeats neither the completed model call nor the tool | `ASiloCrashMidStream…` | P2-03 |
| 2 | A crash inside a durable tool, after it started work, starts nothing twice: the start is recorded under a target and root ID derived from the model's call | `ACrashInsideTheStartTool…`, `ALongRunningToolParks…` | P2-06 |
| 3 | A durable tool reads changing state in a recorded step, and sends in another that reports the target's answer: a crash after the send, once the target has moved on, sends to what the first run read, and the repeat is a duplicate | `ACrashInsideTheFeedbackTool…` | P2-06 |
| 4 | A long-running tool parks its turn until the work ends, across a crash; cancelling the parked turn ends only its wait | `ALongRunningToolParks…`, `CancellingAParkedTurn…` | P2-06 |
| 5 | Each approval or review waits for its own signal: a repeat is a duplicate and a different answer a conflict, so none answers another round; an answer once the task has ended is rejected. The signal accepts an answer after the deadline unread while the task runs on, and the deadline can beat an answer recorded first, so the approval API closes requests at their deadline, and a request closes in a step that honours every answer the API took | `ARepeatedResponse…`, `AReviewWhichMissesItsDeadline…`, `AfterTheDeadlineTheReviewApi…`, `AResponseTheReviewApiTook…` | P2-07, P3-05 |
| 6 | A deadline fires after its silo crashed, with nobody calling | `TheDeadlineOutlivesASiloCrash` | P2-07, P3-05 |
| 7 | A crash mid-stream reports the lost draft and streams the replacement, repeating no completed step; cancellation reports `Cancelled: {reason}`; a late reader gets the committed reply; a session streams one reply at a time | `ReliableStreamingTests` | P2-03, P2-10 |
| 8 | Cancelling a workflow cancels the agent turn it waits for, which ends with the reason and keeps the request it was answering; the workflow records it in a shielded step | `CancellingTheWorkflowStops…` | P2-03, P3-01 |
| 9 | A workflow's progress is journaled events, and its status is read through an ordinary grain method without waiting | `ThePublisherStarts…` (the status tool) | P3-01 |
| 10 | A turn that ends gives each unanswered tool call a result, so the session's next turn works; the agent answers while a tool is parked, and each model call sees whole turns | `CancellingAParkedTurn…`, `TheAgentAnswersOtherMessages…` | P2-03 |

## Problems found, and how they're handled

| # | Problem | Handling | Status |
|---|---|---|---|
| 1 | Samples 05 and 06 wait for every round under one event name, which Durable Task queues: a repeated response, or one that a re-run tool raises again, answers the next round | Oagents waits for each round's own signal (`DurableSignal.For`), which keeps one value | **Not in Oagents;** upstream issue 4 |
| 2 | Sample 07's handler keys its stream by conversation and marks no attempts: after a crash the next attempt's text follows the lost one's, and a second turn's reader that starts at the beginning stops at the first turn's end marker | Drafts per reply, abandonment events, and turn IDs on every entry | **Not in Oagents;** upstream issue 5 |
| 3 | A durable task body can't poll a task, and a step is one: the status tool failed until it went through the workflow's grain | Tools that observe tasks call an ordinary grain method, which reads the task through `IDurableTaskManager` | **Design:** a rule for P2-04 and P2-06 tools |
| 4 | A status poll of a pending task waits up to 5 s by default. The workflow's status read took 5 s, so the suite took 3 min 48 s instead of 18 s, and a 3 s deadline passed between two reads | `PollingOptions { PollTimeout = TimeSpan.Zero }` for status reads | **Fixed in the prototype;** upstream issue 1 |
| 5 | Code in a durable tool that reads changing state outside a step diverges on replay | Read changing state in recorded steps (gap 3). Orleans' analyzers flag such reads (`ORLEANS0200`–`0202`); Oagents builds with warnings as errors | **Caught by Orleans' analyzers** |
| 6 | A crash also interrupts the writer's model call when the writer shares the crashed silo; that call runs again | Expected: the step in flight is at-least-once (spike S1). The tests count the writer's turns, not its model calls | **By design** |
| 7 | A turn that ended with tool calls unanswered left them without results, which model providers reject, so every later turn of the session would fail | The turn's end gives each unanswered call a result; the scripted model rejects such conversations, as providers do | **Fixed in the prototype;** P2-03 |
| 8 | A turn that a workflow started directly committed its user message only with its first model response, so a turn cancelled during that call lost the request | The turn records its user message in its first step | **Fixed in the prototype;** P2-03 |
| 9 | A parked turn lets other turns of its session run. A model call then saw another turn's unanswered tool call, or its own turn split by another's entries | A model call sees the ended turns, each whole, then its own | **Fixed in the prototype;** P2-03 decides whether to keep this or serialize turns per session |
| 10 | A signal keeps its latch after its deadline: while the task runs on, a late answer is accepted, and nothing reads it | The review API takes an answer only for the round under review, before its deadline, and returns `Closed` otherwise; an escalation waits for a new occurrence | **Fixed in the prototype;** P2-07, P3-05; upstream issue 2 |
| 11 | A durable execution's signal to another grain can't see the target's answer, so the feedback tool reported success whatever the workflow did with it | The tool sends from a step, through the review API, an ordinary method of the workflow's grain, which returns a `FeedbackResult` | **Fixed in the prototype;** P2-06; upstream issue 2 |
| 12 | A signal recorded before its deadline can lose the race: its wait is recorded when the execution resumes, in a request on the grain, and the deadline's resume needs none. An answer that the review API had accepted went unread, and the workflow timed out | When the deadline wins, the round closes in a step that honours an answer the API recorded; the API and the step exclude each other on the grain | **Fixed in the prototype;** P2-07, P3-05; upstream issue 3 |
| 13 | Overlapping turns of a session could stream two drafts at once, while the resume cursor tracks one | The agent's grain isn't reentrant, so one model step, and one draft, runs at a time; a reentrant grain would need a cursor per draft | **Holds in the prototype;** P2-03, P2-10 |

## Recommendations

- **Design plan:**
  - §5.1 Tools: durable tools; long-running tools that park the turn while the agent answers other messages; each model call sees whole turns.
  - §5.1 Approvals and §6.5 Human tasks: one signal occurrence per request, with its deadline; an API that closes requests at their deadline, and a closing step that honours every decision the API took.
  - §5.1 Streaming: a session streams one reply at a time.
  - §5.2: the differences above, now shown rather than argued.
  - §16: late answers that a signal accepts after its deadline, and answers recorded before it that lose the race.
- **P2-03:** the turn rules: record the user message first; give unanswered tool calls a result when a turn ends; build each model call's history from whole turns, or serialize turns per session; keep the agent's grain non-reentrant, so a session streams one reply at a time. Cancellation reaches child turns on other grains; a cancelled turn records its end in shielded steps.
- **P2-06** builds on durable tools:
  - a tool kind whose calls are part of the turn's durable execution;
  - starts named after the model's call;
  - reads of changing state, and signals, in recorded steps, the signals through calls that return the target's answer;
  - turns that park.
  
  MCP Tasks and `Orleans.Durable.Http` are durable tools of that kind.
- **P2-07 and P3-05:** an approval or human task is one occurrence of a signal (`ApprovalDecision.For(requestId)`), raced against a durable deadline. The API closes a request at its deadline and rejects answers to closed requests, because the signal itself stays open while the task runs on; an escalation waits for a new occurrence. When the deadline wins, the request closes in a step that honours a decision the API took, because a signal recorded before the deadline can lose the race. A deadline's failover takes as long as Durable Jobs takes to adopt the crashed silo's shard, which happens when membership declares the silo dead (spike S4 measured that).
- **P2-10:** one reply streams per session at a time, which the resume token's single draft position relies on; a reentrant agent grain would need a position per draft.
- **P3-01:** workflow progress as journaled events (the run's durable log), and status from an ordinary grain method with a zero poll timeout.
- **P2-14 and P3-09:** the gap list's tests, beside the scenarios they already list.
- **P0-10:** file the five upstream issues.
- **Limits of this spike:**
  - The extension wasn't run: its behavior comes from its source and documentation, cited above.
  - Crashes are in-process silo kills on one machine, the journal store is shared memory, and the model is scripted.
  - The three samples' flows are reproduced, not their console interaction.

## Running it

```bash
dotnet test --project spikes/S7-MafParity
```
