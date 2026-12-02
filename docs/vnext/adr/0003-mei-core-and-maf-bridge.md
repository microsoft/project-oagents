# ADR-0003: `Microsoft.Extensions.AI` core with a bidirectional MAF bridge

- **Status:** Accepted
- **Date:** 2026-12-02
- **Decision log:** D3 in the [design plan](../02-design-plan.md#15-decisions-to-make-together)
- **Backlog:** P2-01, P2-02 (core on M.E.AI), P2-12 (MAF bridge), P4-08 (MAF YAML import)

## Context

Microsoft Agent Framework (MAF) is an excellent agent library built on `Microsoft.Extensions.AI` (M.E.AI): tools, MCP, middleware, approvals, an in-process workflow engine and protocol hosting. It is not a distributed runtime: agents are objects with session snapshots, and its durability lives in a separate Durable Task extension that doesn't record individual model or tool steps ([analysis §3](../01-analysis.md#3-microsoft-agent-framework-maf)). Oagents has to own the agent turn, to journal each step and to support durable approvals, budgets and cancellation ([ADR-0014](0014-explicit-turn-engine.md)), while staying useful to teams that already use MAF.

## Decision

`Oagents.AI` builds on `Microsoft.Extensions.AI` only: `IChatClient`, `ChatMessage`, `AIFunction`, `ChatOptions` and M.E.AI middleware. A separate package, `Oagents.AgentFramework`, bridges both ways: grains host MAF `AIAgent`s, and `OagentsAIAgent` exposes Oagents agents to MAF as `AIAgent`s. The declarative layer imports and exports MAF prompt-agent YAML ([ADR-0019](0019-maf-workflow-compatibility.md)).

## Consequences

- The core has no MAF dependency, and it uses the same model providers and tools as MAF through the shared M.E.AI ecosystem.
- MAF users can host their agents on Oagents and call Oagents agents from MAF workflows.
- Oagents maintains its own `ChatAgent` and turn engine instead of reusing MAF's.
- A MAF agent hosted through the bridge gets per-step recording only when its `IChatClient` and tools are wrapped by Oagents ([design plan §5.2](../02-design-plan.md#52-maf-bridge-oagentsagentframework)).
- Oagents tracks M.E.AI releases.

## Alternatives considered

- **Build agents on MAF's `AIAgent` and `ChatClientAgent`:** a faster start, but the turn loop, the snapshot session model and the middleware would be MAF's. Per-step journaling, durable approvals and budgets would become workarounds, and the runtime's core would follow MAF's release cadence.

## Confirmation

P2-12 shows a MAF agent hosted in a grain, and an Oagents agent used from a MAF workflow.
