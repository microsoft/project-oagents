# Spike S1: durable agent turn with recorded model and tool steps

- **Item:** P0-03 (#125). **Informs:** [ADR-0014](../../docs/vnext/adr/0014-explicit-turn-engine.md) (explicit turn engine) and the [ADR-0001](../../docs/vnext/adr/0001-durable-first.md) go/no-go (P0-10).
- **Built on:** Orleans `10.0.0-nightly.20261130.2`, `Microsoft.Orleans.Durable` `…alpha.1` (dotnet/orleans `8ff8c03`), `Microsoft.Extensions.AI.Abstractions` 11.0.1.
- **Verdict:** the turn engine of ADR-0014 works on Orleans durable tasks. All acceptance criteria pass. Of the four problems the spike found, the prototype fixes two, the design fixes one, and two upstream issues are [drafted](UPSTREAM.md).

## What was built

| File | Contents |
|---|---|
| [`TurnAgentGrain.cs`](TurnAgentGrain.cs) | The prototype: an explicit loop on M.E.AI types in a `DurableGrain`. Each model call and each tool call is a recorded step, `await DurableTask.Run<T>(…).WithId(name)`. Tool calls carry an idempotency key, journaled types have aliases, and a cancelled turn returns its reason |
| [`SpikeTools.cs`](SpikeTools.cs), [`InventoryService.cs`](InventoryService.cs) | Real `AIFunction` tools that count their calls: a lookup, and a reservation in a fake external service that de-duplicates by idempotency key. A test can hold a call before or after its side effect |
| [`ScriptedChatClient.cs`](ScriptedChatClient.cs) | A scripted `IChatClient` that counts its calls |
| [`DurableTurnCluster.cs`](DurableTurnCluster.cs) | A two-silo in-process cluster whose silos share one journal store, standing in for durable storage |
| [`JournalEntries.cs`](JournalEntries.cs) | Reads a grain's raw journal (JSON Lines) and decodes its payloads |
| [`DurableTurnTests.cs`](DurableTurnTests.cs) | The acceptance tests, the alias test and the measurement |

## Results

| Acceptance criterion | Result | Evidence (`DurableTurnTests`) |
|---|---|---|
| Killing the silo mid-turn resumes the turn on another silo without calling the model again or re-running completed tools | ✅ | `SiloCrashMidTurn…`: the reservation is held after its side effect and the silo is killed. The turn finishes on the other silo with the right answer and 2 model calls in total. The completed lookup ran once. The interrupted reservation ran again with the same idempotency key, so the service holds one reservation |
| Cancelling a running turn ends it cleanly, with the reason journaled | ✅ | `CancellingATurn…`: the held tool observes the cancellation before reserving, the model isn't called again, and the turn returns `Cancelled` with the reason. The runtime journals the reason on the turn and on the interrupted step, and a new activation returns the same outcome |
| The journal shows each step once | ✅ | One `TaskCompleted` event and one `$task-results` journal entry for each of the five tasks |

## How durable turns behave

- **Steps.** A step is a child execution. A replay returns its recorded result, or rethrows its recorded failure, without running it again. The code between steps runs again on every replay, so it must be deterministic: here it rebuilds the conversation from recorded results. Steps are named with `WithId`; tool steps take the model's call ID, which the recorded response fixes.
- **One write per step.** A step's creation, completion and result commit in a single journal write when it completes. Its start is not journaled, so a step that a crash interrupts leaves no trace and runs again. Execution is exactly-once for completed steps and at-least-once for the step in flight.
- **Idempotency keys.** A step that runs again keeps its task ID and its run's incarnation, so `{grainId}/{DurableTask.Current.Id}/{DurableTask.Current.Incarnation:N}` is the same on every attempt and different for a new run of the same turn ID. The prototype passes it to tools in `AIFunctionArguments.Context["oagents.idempotency-key"]`.
- **Recovery.** After a crash, the execution resumes as soon as a caller polls the task (as the test does) or, otherwise, when Durable Jobs wakes the grain. That happens `RunnableExecutionWakeupDelay` (30 s by default) after the silo is declared dead. Failure detection dominates real failover time.
- **Cancellation.** Cooperative: `CancelAsync(reason)` cancels the step tokens down the tree. The runtime journals `CancellationReason` on the task and on its running children, and the body reads it from `DurableTask.Current.TaskCancellationReason` and decides the outcome. A canceled response carries no reason, so the turn returns its reason in its own result.
- **Journal format.** Task metadata is JSON. Requests and results are Orleans-serialized and stored as base64. Payloads name their types by Orleans alias when the type has one, and by CLR type and assembly name otherwise.

## Measurements

From `MeasuresTheCostOfRecordedSteps`, a turn of 20 tool calls and 2 model calls, several runs on an Apple M-series laptop:

| Metric | Value |
|---|---|
| Runtime overhead per recorded step, in-memory journal storage | 0.15–0.17 ms |
| Journal appends per step | 1.09 |
| Journal bytes per step | about 1.3 KB for short tool results; model steps grow with the response, and base64 adds a third |

With real storage, every step adds one storage write to the turn's latency, which is small next to a model call. Spike S4 (P0-06) and the Phase 0 baseline (P0-10) measure real storage on Kubernetes.

## Problems found, and how they're fixed

| # | Problem | Fix | Status |
|---|---|---|---|
| 1 | A step that a crash interrupts runs again, so a tool's side effect can happen twice | Each tool call gets an idempotency key that is the same on every attempt. The crash test holds the reservation after its side effect, and the service keeps one reservation | **Fixed in the prototype.** P2-03 to P2-05 pass the key on to real tools (an `Idempotency-Key` header for HTTP, `_meta` for MCP); a tool that ignores it stays at-least-once |
| 2 | The replay analyzer crashes (`AD0001`) on a `DurableTask.Run` lambda inside a `foreach`, or inside a loop in a `try` region | Named local functions instead of lambdas. A minimal repro is drafted in [`UPSTREAM.md`](UPSTREAM.md) | **Worked around**; to report upstream |
| 3 | Journaled payloads named types by CLR name, so renaming a type, or an M.E.AI upgrade that moves one, would break the recovery of pending turns | Orleans `[Alias]` on journaled types and on the grain interface and method; model responses journaled as `ModelResponse`, M.E.AI's JSON in an Oagents-owned, versioned record. `JournaledPayloadsNameTypesByAlias` asserts that payloads hold no CLR names | **Fixed in the prototype.** One gap remains in Orleans: the recorded method identity names the grain interface by CLR name, ignoring its alias, so Oagents keeps durable entry points on its own runtime interfaces and never on application-defined ones. Drafted in [`UPSTREAM.md`](UPSTREAM.md) |
| 4 | Task state can't be read from other languages: payloads are Orleans binary | The raw journal is Orleans' internal format, like a database's log. Other languages read the journal tap's CloudEvents, whose payloads have JSON Schemas; the journaled model responses themselves are M.E.AI JSON | **Fixed in the design:** design plan §4.5 and §8, and ADR-0005 |

## Recommendations

- **ADR-0014: Accepted**, confirmed by this spike.
- **ADR-0001:** S1 supports go. P0-10 decides, together with the other spikes.
- **For P2-03 (durable turns):**
  - Productize the idempotency key, the aliases and the `ModelResponse` record from this prototype.
  - Decide whether a side-effecting tool call journals its intent before it runs. That would record attempted calls for audit, at the cost of one more write per call.
  - Run parallel tool calls with `DurableTask.WhenAll`, which names its inputs by index under one `WithId`, and map results back to call IDs by position.
  - Choose `RunnableExecutionWakeupDelay` deliberately.
  - Keep the conversation in an `IDurableLog<ChatMessage>` (P2-08) instead of rebuilding it from step results.
- **For P0-10:** file the two drafted upstream issues.
- **Limits of this spike:** the crash is an in-process silo kill, and the journal store is shared memory. Real process kills and real storage come with P1-15 (chaos tests) and P0-06 (Kubernetes).

## Running it

```bash
dotnet test --project spikes/S1-DurableTurn
dotnet test --project spikes/S1-DurableTurn --output Detailed   # also prints the measurement
```
