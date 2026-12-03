# ADR-0014: An explicit turn engine on `Microsoft.Extensions.AI` types

- **Status:** Accepted, confirmed by spike S1 ([findings](../../../spikes/S1-DurableTurn/FINDINGS.md))
- **Date:** 2026-12-02
- **Decision log:** D14 in the [design plan](../02-design-plan.md#15-decisions-to-make-together)
- **Backlog:** P0-03 (spike S1), P2-02 (turn engine), P2-03 (durable turns)

## Context

`FunctionInvokingChatClient` in `Microsoft.Extensions.AI` runs the loop between the model and the tools inside a single call. Oagents needs more from a turn ([design plan §5.1](../02-design-plan.md#51-chatagent)):

- Each model response and tool result is recorded once in the journal, so a turn that crashes resumes without calling the model again or repeating tool side effects. MAF's Durable Task extension lacks this and re-executes the run ([analysis §3.7](../01-analysis.md#37-the-durable-task-extension-microsoftagent-framework-durable-extension)).
- Tool approvals wait durably, possibly for days.
- Budgets are checked between steps.
- Turns can be cancelled durably, with a reason.

## Decision

Oagents owns the loop: build the context → call the model → check the requested tools against policy → wait for approvals → execute the tools (in parallel where allowed) → append the results → repeat until done or a budget is reached. Each step is a recorded durable-task step. The loop uses M.E.AI types (`IChatClient`, `ChatMessage`, `AIFunction`) and M.E.AI middleware for everything below it.

## Consequences

- Per-step durability, approvals, budgets and per-step telemetry.
- Oagents maintains the loop (iteration limits, parallel calls, error handling, tool modes) and follows M.E.AI's evolution.
- `FunctionInvokingChatClient` must not be in an agent's client pipeline, because it would hide the steps.

## Alternatives considered

- **`FunctionInvokingChatClient`:** less code, but steps aren't recorded individually and approvals can't wait durably.

## Confirmation

Spike S1 ([findings](../../../spikes/S1-DurableTurn/FINDINGS.md)) confirmed it on Orleans durable tasks. A silo killed mid-turn resumes the turn on another silo without calling the model again or re-running completed tools, and a cancelled turn journals its reason. The prototype also shows what P2-03 productizes:
- tool calls carry an idempotency key that is the same on every attempt, so an interrupted side effect isn't repeated;
- journaled types carry Orleans aliases, and model responses are journaled in Oagents-owned records;
- steps are named local functions until the replay analyzer handles lambdas in loops.

Spike S3 ([findings](../../../spikes/S3-Streaming/FINDINGS.md)) showed that a recorded model step can stream. The step writes the model's fragments to a draft on the conversation log, and commits the reply in its final synchronous code, in the same journal write as its recorded result. Streaming therefore adds no journal writes, and a step that a crash interrupts streams again, in a new draft.

Spike S7 ([findings](../../../spikes/S7-MafParity/FINDINGS.md)) ran the human-in-the-loop, long-running tool and reliable streaming scenarios of MAF's Durable Task extension on the engine, with crash and cancellation variants. All pass; where the extension runs a whole run again after a crash, the engine repeats only the interrupted step. The spike adds a second kind of tool, which P2-06 productizes: a durable tool is part of the turn's durable execution, so what it starts and waits for is recorded, it reads and sends in recorded steps, and it can park the turn until long-running work ends. It also sets rules for the engine, which P2-03 takes on: a turn records its user message first, gives each unanswered tool call a result when it ends, and builds each model call's history from whole turns, because a parked turn lets other turns of the session run. The agent's grain stays non-reentrant, so a session streams one reply at a time.
