# Spike S1: durable agent turn with recorded model and tool steps

- **Item:** P0-03 (#125). **Informs:** [ADR-0014](../../docs/vnext/adr/0014-explicit-turn-engine.md) (explicit turn engine) and the [ADR-0001](../../docs/vnext/adr/0001-durable-first.md) go/no-go (P0-10).
- **Built on:** Orleans `10.0.0-nightly.20261130.2`, `Microsoft.Orleans.Durable` `…alpha.1` (dotnet/orleans `8ff8c03`), `Microsoft.Extensions.AI.Abstractions` 11.0.1.
- **Verdict:** the turn engine of ADR-0014 works on Orleans durable tasks. All acceptance criteria pass; three problems need follow-up, none blocking.

## What was built

| File | Contents |
|---|---|
| [`TurnAgentGrain.cs`](TurnAgentGrain.cs) | The prototype: an explicit loop on M.E.AI types in a `DurableGrain`. Each model call and each tool call is a recorded step, `await DurableTask.Run<T>(…).WithId(name)`; a cancelled turn returns its reason |
| [`ScriptedChatClient.cs`](ScriptedChatClient.cs), [`SpikeTools.cs`](SpikeTools.cs) | A scripted `IChatClient` and real `AIFunction` tools that count their calls; a test can hold a tool mid-call |
| [`DurableTurnCluster.cs`](DurableTurnCluster.cs) | A two-silo in-process cluster whose silos share one journal store, standing in for durable storage |
| [`JournalEntries.cs`](JournalEntries.cs) | Reads a grain's raw journal (JSON Lines) |
| [`DurableTurnTests.cs`](DurableTurnTests.cs) | The acceptance tests and the measurement |

## Results

| Acceptance criterion | Result | Evidence (`DurableTurnTests`) |
|---|---|---|
| Killing the silo mid-turn resumes the turn on another silo without calling the model again or re-running completed tools | ✅ | `SiloCrashMidTurn…`: with the second tool held, the silo is killed. The turn finishes on the other silo with the right answer: 2 model calls in total, the completed lookup ran once, the interrupted inventory check started twice and completed once |
| Cancelling a running turn ends it cleanly, with the reason journaled | ✅ | `CancellingATurn…`: the held tool observes the cancellation, the model isn't called again, and the turn returns `Cancelled` with the reason. The runtime journals the reason on the turn and on the interrupted step, and a new activation returns the same outcome |
| The journal shows each step once | ✅ | One `TaskCompleted` event and one `$task-results` journal entry for each of the five tasks |

## How durable turns behave

- **Steps.** A step is a child execution. A replay returns its recorded result, or rethrows its recorded failure, without running it again. The code between steps runs again on every replay, so it must be deterministic: here it rebuilds the conversation from recorded results. Steps are named with `WithId`; tool steps take the model's call ID, which the recorded response fixes.
- **One write per step.** A step's creation, completion and result commit in a single journal write when it completes: 24 appends for 22 steps, plus the turn's start and end. Its start is not journaled, so a step that a crash interrupts leaves no trace and runs again. Execution is exactly-once for completed steps and at-least-once for the step in flight.
- **Recovery.** After a crash, the execution resumes as soon as a caller polls the task (as the test does) or, otherwise, when Durable Jobs wakes the grain. That happens `RunnableExecutionWakeupDelay` (30 s by default) after the silo is declared dead. Failure detection dominates real failover time.
- **Cancellation.** Cooperative: `CancelAsync(reason)` cancels the step tokens down the tree. The runtime journals `CancellationReason` on the task and on its running children, and the body reads it from `DurableTask.Current.TaskCancellationReason` and decides the outcome. A canceled response carries no reason, so the turn returns its reason in its own result.
- **Journal format.** Task metadata is JSON. Requests and results are Orleans-serialized and stored as base64, and they embed CLR type and assembly names, for example `Microsoft.Extensions.AI.ChatResponse,Microsoft.Extensions.AI.Abstractions`.
- **Microsoft.Extensions.AI types** record as step results through Orleans' System.Text.Json codec with `AIJsonUtilities.DefaultOptions` (`AddJsonSerializer`). Tool-call contents survive the round trip, including after a replay.

## Measurements

From `MeasuresTheCostOfRecordedSteps`, a turn of 20 tool calls and 2 model calls, three runs on an Apple M-series laptop:

| Metric | Value |
|---|---|
| Runtime overhead per recorded step, in-memory journal storage | 0.16–0.18 ms |
| Journal appends per step | 1.09 |
| Journal bytes per step | about 1.2 KB for short tool results; model steps grow with the response, and base64 adds a third |

With real storage, every step adds one storage write to the turn's latency, which is small next to a model call. Spike S4 (P0-06) and the Phase 0 baseline (P0-10) measure real storage on Kubernetes.

## Problems found

1. **The durable task replay analyzer crashes** (`AD0001`, an `IndexOutOfRangeException` in `DurableTaskReplayAnalyzer.BodyAnalysis.Region.ComputeSuccessors`, line 1153) when this turn loop passes lambdas to `DurableTask.Run`. It analyzes a lambda's control-flow graph with a handler region whose first block lies outside that graph. Smaller loops with lambdas don't reproduce it. Workaround: named local functions, which the prototype uses. To report upstream with the original body and the stack trace (P0-10).
2. **Journaled payloads embed CLR type names.** Renaming or moving a type in a request or result breaks the recovery of pending turns and retained results, and an upgrade of `Microsoft.Extensions.AI` that moves a type would do the same. P1-04 and P2-03 should give Oagents' own journaled types Orleans `[Alias]` names, and record model responses as Oagents-owned, versioned records rather than as `ChatResponse`.
3. **Task state isn't readable from other languages.** Only the metadata is JSON; payloads are Orleans binary. Readers in other languages should consume the journal tap's CloudEvents, not raw task state. The design plan (§4.5, §8) should say so.

## Recommendations

- **ADR-0014: Accepted**, confirmed by this spike.
- **ADR-0001:** S1 supports go. P0-10 decides, together with the other spikes.
- **For P2-03 (durable turns):**
  - Give tools an idempotency key derived from the task (`{grainId}/{taskId}/{incarnation}`), since a step in flight during a crash runs again.
  - Decide whether a side-effecting tool call journals its intent before it runs. That would record attempted calls for audit, at the cost of one more write per call.
  - Run parallel tool calls with `DurableTask.WhenAll`, which names its inputs by index under one `WithId`, and map results back to call IDs by position.
  - Choose `RunnableExecutionWakeupDelay` deliberately.
  - Keep the conversation in an `IDurableLog<ChatMessage>` (P2-08) instead of rebuilding it from step results.
- **Limits of this spike:** the crash is an in-process silo kill, and the journal store is shared memory. Real process kills and real storage come with P1-15 (chaos tests) and P0-06 (Kubernetes).

## Running it

```bash
dotnet test --project spikes/S1-DurableTurn
dotnet test --project spikes/S1-DurableTurn --output Detailed   # also prints the measurement
```
