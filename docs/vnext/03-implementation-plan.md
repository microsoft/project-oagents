# Oagents vNext — Implementation Plan & Backlog

> **Status:** Draft v0.1 · **Date:** 2026-12-02
> **Inputs:** [`02-design-plan.md`](02-design-plan.md) (design, decisions D1–D19), [`01-analysis.md`](01-analysis.md)
> This file is the source of truth for the backlog in the GitHub project [Oagents vNext](https://github.com/orgs/microsoft/projects/2585). Each `## EPIC` and each `###` entry is a **draft item** whose title starts with its stable key (e.g. `P1-06 · …`); "Depends on" refers to those keys. Drafts are converted to issues when work starts.

## Conventions

- **Branching:** all vNext work merges into the `vNext` integration branch (cut from `main` at `f877baa`); every PR targets `vNext`, not `main`.
- **Project fields:** every item has **Phase** (`P0`–`P6`, `PX`), **Kind** (`Epic`, `Task`, `Spike`, `ADR`) and **Area** (its primary area); group the board by Phase for a milestone-style view.
- **On conversion to an issue:** apply the labels listed on the item's `Labels:` line plus `vnext` and its phase label (`phase-0` … `phase-6`, `cross-cutting`; epics also `epic`), set the matching repo milestone (`vNext P0 — Decisions & spikes`, …), and attach it as a sub-issue of its epic.
- **Area labels:** `area:runtime`, `area:ai`, `area:workflows`, `area:declarative`, `area:k8s`, `area:observability`, `area:interop`, `area:security`, `area:devex`, `area:docs`; plus `spike` and `adr` where relevant.
- **Design references** (`Design: §4.3`) point to sections of `02-design-plan.md`.
- **Definition of done** for every task: code + tests (unit and, where relevant, integration on the in-process test cluster), OTel instrumentation for new runtime paths, docs/samples updated, no new analyzer warnings.
- **Sequencing:** Phase 0 gates everything (D1 go/no-go). Phase 5 (Kubernetes) starts alongside Phase 1 so every feature is exercised on a real cluster in CI.

<!-- BACKLOG:START -->

## EPIC P0 · Phase 0 — Decisions & spikes
Labels: phase-0

Validate the durable-first foundation (D1: `net11.0` + `Microsoft.Orleans.Durable`) and settle the remaining open decisions before building.

**Exit criteria**
- [ ] Go/no-go on Orleans.Durable recorded (fallback D1-b documented)
- [ ] Performance baseline published
- [ ] ADRs accepted for all decisions D1–D19

### P0-01 · Restructure the repository and build infrastructure for vNext
Labels: area:devex
Depends on: —
Design: §3.1, §13

Set up the vNext solution so every later task lands in the right place.

**Scope**
- New layout: `src/` (Abstractions, Runtime, AI, Workflows, Declarative, Gateway, AgentFramework, Testing, Aspire.Hosting), `samples/`, `deploy/`, `docs/vnext/`; move the current code to `legacy/` (or a long-lived branch).
- `global.json` (.NET 11 SDK), `Directory.Build.props` (`net11.0`, nullable, warnings as errors, analyzers), Central Package Management, `NuGet.config` with package source mapping and the pinned Orleans nightly feed.
- GitHub Actions build + test on PRs targeting the `vNext` integration branch (actions pinned to SHAs, per repo convention); `vNext` protected like `main` (one approving review).

**Acceptance criteria**
- [ ] `dotnet build` and `dotnet test` are green in CI for PRs into `vNext`
- [ ] `vNext` has branch protection equivalent to `main`
- [ ] `Microsoft.Orleans.Durable` restores from the pinned nightly feed
- [ ] Legacy code builds in isolation or is archived

### P0-02 · Record architecture decisions (ADRs)
Labels: adr, area:docs
Depends on: —
Design: §15

Turn the decision log into ADRs that later work can cite.

**Scope**
- ADR template and `docs/vnext/adr/`.
- Accepted ADRs for D1 (durable-first), D3 (M.E.AI core + MAF bridge), D7 (registry + CRDs), D16 (`Oagents.*`).
- Proposed-default ADRs for D2, D4, D5, D8–D15, D17–D19; D6 is written after spike S6.

**Acceptance criteria**
- [ ] ADRs merged and linked from the design plan's decision log

### P0-03 · Spike S1: durable agent turn with recorded model and tool steps
Labels: spike, area:runtime, area:ai
Depends on: P0-01
Design: §5.1, §4.5

Prove that an agent turn can run as an Orleans Durable Task with each model and tool call recorded exactly once.

**Scope**
- Prototype grain whose turn runs as a durable task; model call and tool calls as recorded steps (`DurableTask.Run` / `RunInline`); fake chat client with call counters.
- Durable cancellation with a reason.

**Acceptance criteria**
- [ ] Killing the silo mid-turn resumes the turn on another silo without re-calling the model or re-executing completed tools (verified by counters)
- [ ] Cancelling a running turn ends it cleanly with the reason journaled
- [ ] Journal shows each step once; findings written up

### P0-04 · Spike S2: pub/sub over durable inbox/outbox vs NATS JetStream
Labels: spike, area:runtime
Depends on: P0-01
Design: §4.3

Choose transport defaults (D4) and the ordered-topic design (D15) with numbers.

**Scope**
- Topic fan-out via publisher outbox → subscriber inboxes vs the Orleans NATS JetStream stream provider.
- Measure throughput, p50/p99 latency, ordering behavior, backpressure, dead letters and recovery after a crash on a 3-silo cluster.

**Acceptance criteria**
- [ ] Benchmark report with numbers and test harness checked in
- [ ] Recommendation for D4 and D15 recorded

### P0-05 · Spike S3: durable streaming drafts to SSE / AG-UI with resume
Labels: spike, area:ai, area:interop
Depends on: P0-01
Design: §5.1 (Streaming)

Validate token streaming through `IDurableLog` drafts end to end.

**Scope**
- Drafts on a conversation log → gateway SSE; client reconnect resumes from `(epoch, sequence, draftId)`; AG-UI 1.0 event mapping.

**Acceptance criteria**
- [ ] Disconnecting mid-stream and reconnecting loses and duplicates nothing
- [ ] Abandoned drafts are reported to readers
- [ ] Streaming overhead measured

### P0-06 · Spike S4: Orleans on Kubernetes with KEDA autoscaling
Labels: spike, area:k8s
Depends on: P0-01
Design: §9.1, §9.2

Validate the deployment model that Phase 5 productizes.

**Scope**
- kind cluster; silos configured from the downward API (no `Hosting.Kubernetes` package, no K8s API access); Redis or PostgreSQL membership.
- Rollout settings: `maxUnavailable: 0`, surge 1, PDB, grace period above host shutdown timeout, `preStop` drain.
- KEDA `ScaledObject` on inbox depth via Prometheus.

**Acceptance criteria**
- [ ] Rolling update and scale-in drain lose no messages
- [ ] KEDA scales out under load and back in one pod at a time
- [ ] Manifests captured for Phase 5

### P0-07 · Spike S5: declarative agent from YAML on a generic grain with version pinning
Labels: spike, area:declarative
Depends on: P0-01
Design: §7.2

Prove runtime registration without redeploying.

**Scope**
- Minimal `Agent` YAML → generic `DeclarativeAgent` grain (agent type + key encoded in the grain key).
- Registry storing immutable versions; running sessions pinned; new sessions get the active version.

**Acceptance criteria**
- [ ] Register v1, start a session, register v2: the old session stays on v1, a new session runs v2
- [ ] Rollback to v1 works

### P0-08 · Spike S6: expression language — CEL vs Power Fx in .NET
Labels: spike, adr, area:declarative
Depends on: —
Design: §15 (D6)

Decide D6 for workflow conditions, approval rules and policies.

**Scope**
- Evaluate .NET CEL implementations against `Microsoft.PowerFx`: maturity, performance, sandboxing/limits, error messages, cross-language portability, how reliably LLMs author it, MAF compatibility.

**Acceptance criteria**
- [ ] Comparison report
- [ ] D6 recorded as an ADR

### P0-09 · Spike S7: MAF Durable Task extension parity scenarios
Labels: spike, area:ai
Depends on: P0-03
Design: §5.2

Show Oagents' semantics against MAF's durable extension on its own scenarios.

**Scope**
- Re-implement the extension's HITL-with-timeout, long-running-tool and reliable-streaming scenarios on the S1 prototype; document semantic differences (per-step recording, cancellation, streaming).

**Acceptance criteria**
- [ ] The three scenarios pass
- [ ] Gap list captured as acceptance tests for Phases 2–3

### P0-10 · Phase 0 review: Orleans.Durable go/no-go and performance baseline
Labels: adr
Depends on: P0-03, P0-04, P0-05, P0-06, P0-07, P0-08, P0-09
Design: §14, §16

Consolidate the spikes into decisions.

**Scope**
- Go/no-go on D1 (fallback D1-b documented); publish the performance baseline; update the design plan; file upstream issues/feedback on `dotnet/orleans`.

**Acceptance criteria**
- [ ] Decision recorded
- [ ] Baseline numbers published
- [ ] Upstream issues filed for gaps found

## EPIC P1 · Phase 1 — Core runtime
Labels: phase-1

Event-driven, durable agent runtime on Orleans with no LLM dependency: identity, envelope, routing, journaled state, effectively-once messaging, schedules, telemetry and a test kit.

**Exit criteria**
- [ ] Marketing sample ported to vNext
- [ ] Chaos test (silo kills under load) loses and duplicates no events

### P1-01 · Oagents.Abstractions: identity, topics and the event envelope
Labels: area:runtime
Depends on: P0-01
Design: §4.1, §4.2

The Orleans-free contracts every other package builds on.

**Scope**
- `AgentId(type, key)` with validation and grain-id mapping rules; `TopicId(type, source)`.
- `AgentEvent` CloudEvents 1.0 envelope (`id`, `type`, `source`, `subject`, `time`, `dataschema`, `data`) with extensions `traceparent`, `correlationid`, `causationid`, `tenantid`, `sessionid`, `actor`, `deliverat`.
- Handler interfaces (`IHandle<T>`, `IHandleRequest<TReq,TRes>`) and the `IAgentClient` API.

**Acceptance criteria**
- [ ] Public API reviewed
- [ ] JSON and protobuf envelope round-trip tests; CloudEvents conformance tests
- [ ] No Orleans dependency

### P1-02 · Agent base grain and AgentContext
Labels: area:runtime
Depends on: P1-01
Design: §4.4, §4.5

The programming model for code-defined agents.

**Scope**
- `Agent` base class on a grain with `IDurableStateManager`; `AgentContext` (state, publish, send, schedule, logger, clock).
- Turn semantics: non-reentrant by default, interleaving opt-in for read-only queries.
- Handler commit rule: async work first, then stage state + outgoing events → one journal write.
- `IAgentIdResolver` for code-defined vs declarative grain types.

**Acceptance criteria**
- [ ] Integration tests on the test cluster
- [ ] Inbox completion, state and outbox commit atomically (verified in the journal)

### P1-03 · Source generator for handlers, subscriptions and event types
Labels: area:runtime, area:devex
Depends on: P1-01
Design: §4.4

No reflection on the hot path; AOT/trim friendly.

**Scope**
- Incremental generator: handler dispatch tables, `[Agent]` / `[Subscribe]` / `[EventType]` metadata, event-type registration, JSON Schema emission.
- Analyzers for invalid handler signatures.

**Acceptance criteria**
- [ ] Generated dispatch used by the runtime; snapshot tests for generator output
- [ ] Diagnostics for invalid handlers

### P1-04 · Event-type registry and versioned schemas with compatibility fixtures
Labels: area:runtime
Depends on: P1-03
Design: §4.2, §4.5

Contracts that survive evolution and other languages.

**Scope**
- Registry: event type → schema id → CLR type (or JSON for declarative agents); schemas via `JsonSchemaExporter`.
- Versioned types (`.v1`, `.v2`) and upcasters; versioned state schemas with old/current/future/pruned fixtures and a compatibility harness (adopted from MAF's durable extension).

**Acceptance criteria**
- [ ] Schema compatibility suite runs in CI and flags breaking changes

### P1-05 · Subscription registry and per-silo routing tables
Labels: area:runtime
Depends on: P1-02
Design: §4.3

Topic routing without a hot spot.

**Scope**
- Journaled `SubscriptionRegistry` grain; type, prefix and fixed subscriptions; dynamic subscribe/unsubscribe API.
- Versioned immutable routing tables propagated to every silo (broadcast channel); tenant isolation in routing.

**Acceptance criteria**
- [ ] Publish-time routing makes no registry call
- [ ] Propagation latency measured; add/remove under load tested

### P1-06 · Durable transport: publish and commands over inbox/outbox
Labels: area:runtime
Depends on: P1-05, P0-04
Design: §4.3

The default, effectively-once transport.

**Scope**
- Publish → resolve subscribers → stage outbox messages; inbox dedup; dead letters (API + metrics) with redrive; backpressure; `DeliverAt` scheduled delivery.
- Opt-in ordered topics (sequence numbers + reorder sink) per the S2 findings.

**Acceptance criteria**
- [ ] Effectively-once handling verified under crashes
- [ ] Dead-letter redrive works; ordered-topic tests pass

### P1-07 · Stream and ephemeral transports (NATS JetStream, broadcast)
Labels: area:runtime, area:interop
Depends on: P1-06
Design: §4.3, §4.5

External and high-volume topics, plus the journal tap.

**Scope**
- `stream` transport over Orleans persistent streams (NATS JetStream default; Event Hubs option) with a consumer dedup window; ingress bridge for external CloudEvents.
- Outbox-driven journal tap exporting committed events; `ephemeral` transport over broadcast channels.

**Acceptance criteria**
- [ ] External producer → agent via NATS works end to end
- [ ] Journal tap exports committed events without dual writes
- [ ] Transport configurable per topic

### P1-08 · Direct calls and durable child calls between agents
Labels: area:runtime
Depends on: P1-02
Design: §4.6

Request/response between agents.

**Scope**
- `Ask<TReq,TRes>` as a plain grain call with deadlines and cancellation; durable child calls inside durable tasks; error model.

**Acceptance criteria**
- [ ] Tests for timeouts, cancellation propagation and a crash during a durable call

### P1-09 · Schedules, timers and durable wake-ups
Labels: area:runtime
Depends on: P1-06
Design: §4.7

Time-based behavior for autonomous agents.

**Scope**
- `ctx.Schedule(event, at)` via `DeliverAt`; cron schedules via chained Durable Jobs (`[Schedule]` / `spec.schedule`); deadlines; controllable time in tests.

**Acceptance criteria**
- [ ] Schedules survive silo restarts
- [ ] Cron correctness tests including time zones and DST

### P1-10 · Interceptors and policy hooks
Labels: area:runtime, area:security
Depends on: P1-06
Design: §4.8

Cross-cutting policy on every message.

**Scope**
- Inbound/outbound interceptor pipeline (grain call filters + messaging): authorize publish/subscribe/send, redact, rate-limit, drop, enrich; propagate actor and tenant context.

**Acceptance criteria**
- [ ] Deny-by-policy tests
- [ ] Overhead benchmarked

### P1-11 · Telemetry baseline (OpenTelemetry)
Labels: area:observability
Depends on: P1-06
Design: §10

Observable by default from the first release.

**Scope**
- ActivitySources and spans `oagents.publish`, `oagents.handle`, `oagents.journal.write`; `traceparent` through outbox/inbox; span links for fan-out.
- Meters for events, handlers, activations, dead letters and inbox depth; Orleans meters/ActivitySources + `AddActivityPropagation()`; pinned GenAI semconv version.

**Acceptance criteria**
- [ ] An end-to-end trace across three agents is visible in the Aspire dashboard / Tempo
- [ ] Metrics scrape correctly in Prometheus

### P1-12 · Oagents.Testing v1
Labels: area:devex
Depends on: P1-02
Design: §12

Deterministic tests for every later phase.

**Scope**
- Test host on the Orleans in-process test cluster with volatile journal storage; fake and replay chat clients; journal and event assertions; fake `TimeProvider`; chaos helpers (kill a silo).

**Acceptance criteria**
- [ ] Used by all runtime tests and documented

### P1-13 · Aspire integration for local development
Labels: area:devex
Depends on: P1-07
Design: §9.5

One command to run a local cluster.

**Scope**
- `Oagents.Aspire.Hosting` AppHost extensions (silos, gateway, Redis, NATS, OTel dashboard) on `Aspire.Hosting.Orleans`; starter template.

**Acceptance criteria**
- [ ] Running the AppHost starts a working local cluster

### P1-14 · Port the marketing sample (choreography)
Labels: area:devex
Depends on: P1-06, P1-13
Design: §12

Today's choreography sample on the vNext runtime.

**Scope**
- Writer, Auditor, GraphicDesigner and CommunityManager with typed events, subscriptions and the durable transport (temporary fake/simple model calls until Phase 2).

**Acceptance criteria**
- [ ] Runs locally via Aspire; README updated

### P1-15 · Chaos test: no lost or duplicated events under silo kills
Labels: area:runtime, area:k8s
Depends on: P1-06, P0-06
Design: §14

Continuous proof of the durability guarantee.

**Scope**
- Automated load test that kills silos while agents exchange events; verifies per-agent effectively-once effects and zero loss.

**Acceptance criteria**
- [ ] Runs nightly in CI on kind with zero loss or duplication

## EPIC P2 · Phase 2 — AI agents
Labels: phase-2

`ChatAgent` on `Microsoft.Extensions.AI` with durable, cancellable, streaming turns, tools, MCP, approvals, memory and budgets — plus the MAF bridge.

**Exit criteria**
- [ ] Support-center sample ported
- [ ] Crash-resume and cancellation of turns verified
- [ ] MAF durable-extension agent scenarios pass with stronger guarantees

### P2-01 · ModelProvider registry and IChatClient pipeline
Labels: area:ai
Depends on: P1-02
Design: §5.1

Models as configuration, not code.

**Scope**
- `ModelProvider` definitions → keyed `IChatClient` (M.E.AI providers: Azure OpenAI, OpenAI, Foundry, Ollama…); workload-identity auth.
- Per-agent middleware: OTel (GenAI semconv), rate limiting, caching, content-safety hook.

**Acceptance criteria**
- [ ] Two providers configurable without code changes
- [ ] GenAI spans and token metrics emitted

### P2-02 · ChatAgent and turn engine
Labels: area:ai
Depends on: P2-01
Design: §5.1, §15 (D14)

The explicit, Oagents-owned agent loop using M.E.AI types.

**Scope**
- Loop: build context → model call → tool policy → approvals → tool execution (parallel where allowed) → append → repeat until done or budget hit.
- `ChatAgentBuilder` API; journal entries and telemetry per step.

**Acceptance criteria**
- [ ] Multi-step tool scenarios pass with the replay chat client
- [ ] Each step visible in the journal and in traces

### P2-03 · Durable turns: recorded steps, resume and cancellation
Labels: area:ai, area:runtime
Depends on: P2-02, P0-03
Design: §5.1

Productize spike S1.

**Scope**
- Each turn runs as a durable task (root id = inbound message id); model responses and tool results recorded once; resume after crash; durable cancellation with a reason; export replay fixtures from journals.

**Acceptance criteria**
- [ ] Killing a silo mid-turn repeats no model or tool calls
- [ ] Cancelling a turn terminates it cleanly

### P2-04 · Function tools and agent-as-tool
Labels: area:ai
Depends on: P2-02
Design: §5.1 (Tools)

**Scope**
- `AIFunction` tools (`AIFunctionFactory`), schemas, parallel calls, error surfacing to the model.
- Agent-as-tool (durable call to another `AgentId`); workflow-as-tool hook for Phase 3.

**Acceptance criteria**
- [ ] Agent-as-tool survives a crash of either agent

### P2-05 · MCP client and ToolServer registry
Labels: area:ai, area:interop, area:security
Depends on: P2-04
Design: §5.1 (Tools), §11

**Scope**
- `ToolServer` definitions; MCP `2026-07-28` (stateless HTTP) via the C# SDK 2.x; OAuth / workload-identity auth; per-agent tool allowlists; discovery vs invocation consent; trace context in `_meta`.

**Acceptance criteria**
- [ ] Agent uses tools from an MCP server with an allowlist enforced
- [ ] Traces connect the agent turn to the MCP server span

### P2-06 · Long-running tools
Labels: area:ai
Depends on: P2-03, P2-05
Design: §5.1 (Tools)

**Scope**
- MCP Tasks extension and `Orleans.Durable.Http` (idempotency keys, webhooks): the turn parks durably until the tool completes; timeouts.

**Acceptance criteria**
- [ ] A tool that completes hours later resumes the turn, including across silo restarts

### P2-07 · Tool approvals (human-in-the-loop)
Labels: area:ai, area:security
Depends on: P2-03
Design: §5.1 (Approvals), §11

**Scope**
- Policy `always | never | when(expr)`; `approval.requested` event; `DurableSignal<ApprovalDecision>` wait with timeout and escalation; approver identity journaled; approve/deny API.

**Acceptance criteria**
- [ ] Approval waits survive restarts; timeout escalates; decisions are auditable

### P2-08 · Conversation history, compaction and retention
Labels: area:ai
Depends on: P2-02
Design: §5.1 (History & memory), §4.5

**Scope**
- Conversation as `IDurableLog<ChatMessage>`; history policies (token budget, summarization, pinned facts); journal-owned vs external history provider; retention separate from session TTL.
- Context providers for long-term memory (`Microsoft.Extensions.VectorData`, Mem0, entity state).

**Acceptance criteria**
- [ ] Long conversations stay within token budget
- [ ] Retention policy removes history without breaking sessions

### P2-09 · Structured output and budgets
Labels: area:ai
Depends on: P2-02
Design: §5.1, §4.7

**Scope**
- JSON Schema response formats and `ChatAgent<TOutput>`.
- Token, cost, turn and wall-clock budgets at agent, session and tenant level; `budget.exhausted` events; cost metrics by agent/tenant/model.

**Acceptance criteria**
- [ ] Budget overrun stops the turn and emits the event
- [ ] Cost metrics visible in Prometheus

### P2-10 · Streaming drafts to clients
Labels: area:ai, area:interop
Depends on: P2-02, P0-05
Design: §5.1 (Streaming)

Productize spike S3.

**Scope**
- Tokens written as drafts on the conversation log; resumable watch API consumed by the gateway.

**Acceptance criteria**
- [ ] Reconnecting clients resume without loss or duplication

### P2-11 · Gateway v1: HTTP/SSE API with authentication
Labels: area:interop, area:security
Depends on: P2-10, P2-07
Design: §3, §9.3

**Scope**
- ASP.NET Core gateway: send / publish / ask endpoints, SSE streams, approvals API; OIDC/JWT authentication; Orleans client or co-hosted mode.

**Acceptance criteria**
- [ ] Authenticated end-to-end chat with streaming and an approval round-trip

### P2-12 · MAF bridge (Oagents.AgentFramework)
Labels: area:ai, area:interop
Depends on: P2-03
Design: §5.2

**Scope**
- Host any MAF `AIAgent` in a grain (session snapshot per turn; per-step recording when its `IChatClient`/tools are wrapped).
- `OagentsAIAgent : AIAgent` so MAF code can call Oagents agents.

**Acceptance criteria**
- [ ] A MAF `ChatClientAgent` runs durably in Oagents
- [ ] A MAF workflow calls an Oagents agent

### P2-13 · Port the support-center sample (router, handoff, HITL)
Labels: area:devex
Depends on: P2-11
Design: §12

**Scope**
- Dispatcher as router pattern, specialist agents, approvals for sensitive actions, streaming UI.

**Acceptance criteria**
- [ ] Runs locally via Aspire; README updated

### P2-14 · Acceptance tests: MAF durable-extension agent scenarios
Labels: area:ai
Depends on: P2-06, P2-07, P2-10, P0-09
Design: §5.2

**Scope**
- Single agent, chaining, concurrency, conditionals, HITL, long-running tools, reliable streaming, custom history, history retention — each with crash and cancellation variants.

**Acceptance criteria**
- [ ] All scenarios green in CI

## EPIC P3 · Phase 3 — Workflows & autonomy
Labels: phase-3

Durable workflows (code and graph), the orchestration pattern library, human tasks and the autonomous agent loop.

**Exit criteria**
- [ ] gh-flow autonomous dev team with approvals runs on vNext
- [ ] MAF durable-extension workflow scenarios pass

### P3-01 · Durable workflow engine (code-first)
Labels: area:workflows
Depends on: P2-03
Design: §6.2

**Scope**
- `Workflow<TIn,TOut>` on durable tasks; run grains keyed by run id; `Agent<T>(…).AskAsync`; combinators; `GetVersion`; outputs and progress via the run's durable log; `invoke_workflow` spans.

**Acceptance criteria**
- [ ] Fan-out/fan-in, timers and crash-resume tests pass
- [ ] Runs pinned to their code version

### P3-02 · Graph workflow model and interpreter core
Labels: area:workflows, area:declarative
Depends on: P3-01, P0-08
Design: §6.2, §7.1

**Scope**
- Node types: `agent`, `tool`, `when`/`switch`, `parallel` (join all/any/quorum), bounded `foreach`/`loop`, `human`, `wait`, `emit`, `set`, `subworkflow`, `end`; executed as a durable task; expressions per D6.

**Acceptance criteria**
- [ ] Graph built in C# executes durably; malformed graphs rejected

### P3-03 · Patterns: sequential, concurrent, router, handoff
Labels: area:workflows
Depends on: P3-01
Design: §6.3

**Scope**
- Pattern APIs usable from code and (later) YAML; router productizes today's Dispatcher.

**Acceptance criteria**
- [ ] Each pattern has a sample and tests

### P3-04 · Patterns: group chat, reviewer loop, planner/magentic
Labels: area:workflows
Depends on: P3-03
Design: §6.3

**Scope**
- Group chat (round-robin/selector/manager) with composable termination; generator–critic reviewer loop; planner with task and progress ledgers, stall detection and replanning.

**Acceptance criteria**
- [ ] Each pattern has a sample and tests; ledgers inspectable in the journal

### P3-05 · Human tasks (approvals, input requests, reviews)
Labels: area:workflows, area:security
Depends on: P2-07
Design: §6.5

**Scope**
- Durable human-task records (assignees, deadline, payload schema, UI hints); API and `human.task.created` events; escalation; notifications via tools.

**Acceptance criteria**
- [ ] Workflow waits days for a human task and escalates on timeout

### P3-06 · Autonomous agent loop
Labels: area:workflows, area:ai
Depends on: P3-01, P1-09
Design: §6.4

**Scope**
- Goals, policy and an inspectable task/progress ledger; durable plan → act → observe → reflect loop with sleeps, wake-ups from subscriptions and follow-ups; budgets and escalation; continue-as-new style history rollover.

**Acceptance criteria**
- [ ] A standing agent runs for days, survives restarts and stays within budget

### P3-07 · Sagas and process managers for choreography
Labels: area:workflows, area:runtime
Depends on: P1-06
Design: §6.1

**Scope**
- Correlation and causation helpers, compensation steps, process-manager agents for long multi-agent processes.

**Acceptance criteria**
- [ ] A failed step triggers compensations; sample included

### P3-08 · Port the gh-flow sample (autonomous dev team)
Labels: area:devex
Depends on: P3-04, P3-05, P3-06
Design: §12

**Scope**
- Product manager, dev lead, developer and reviewer agents with approvals and GitHub tools (via MCP).

**Acceptance criteria**
- [ ] Runs locally via Aspire; README updated

### P3-09 · Acceptance tests: MAF durable-extension workflow scenarios
Labels: area:workflows
Depends on: P3-02
Design: §5.2

**Scope**
- Sequential, concurrent, conditional edges, events, shared state, sub-workflows, HITL and switch routing — with crash variants.

**Acceptance criteria**
- [ ] All scenarios green in CI

## EPIC P4 · Phase 4 — Declarative & dynamic agents
Labels: phase-4

Agents and workflows as versioned data: schemas, registry, admission, rollout, the generic declarative agent, the interpreter, and tooling for coding agents.

**Exit criteria**
- [ ] A coding agent generates, validates and registers a working multi-agent workflow at runtime

### P4-01 · Resource models and JSON Schemas for all kinds
Labels: area:declarative
Depends on: P1-04
Design: §7.1

**Scope**
- `Agent`, `Workflow`, `EventType`, `ModelProvider`, `ToolServer`, `AgentPolicy`, `Topic` under `oagents.io/v1alpha1`; C# models; generated and published JSON Schemas; examples.

**Acceptance criteria**
- [ ] Schemas published and validated against examples in CI

### P4-02 · Definition registry: immutable versions, rollout and rollback
Labels: area:declarative
Depends on: P4-01, P0-07
Design: §7.2

**Scope**
- Journaled `DefinitionRegistry`; content hash + semver; rollout strategies (new instances only, canary by key hash, all + migration); pinning; rollback.

**Acceptance criteria**
- [ ] Canary rollout and rollback tested; running sessions keep their version

### P4-03 · Validation and admission pipeline
Labels: area:declarative, area:security
Depends on: P4-02
Design: §7.2, §11

**Scope**
- Schema validation → semantic validation (references resolve, expressions compile, loops bounded) → policy admission (`AgentPolicy`) → optional evaluation gate (shadow/replay) → optional human approval.

**Acceptance criteria**
- [ ] Invalid or non-compliant definitions are rejected with actionable errors

### P4-04 · DeclarativeAgent generic grain
Labels: area:declarative, area:ai
Depends on: P4-02, P2-02
Design: §7.2

**Scope**
- One grain type hosts any declarative agent; loads its pinned version on activation; builds the `ChatAgent` pipeline (model, tools, history, budgets, subscriptions).

**Acceptance criteria**
- [ ] A YAML-defined agent behaves like its code-defined equivalent in tests

### P4-05 · Declarative workflow interpreter
Labels: area:declarative, area:workflows
Depends on: P4-02, P3-02
Design: §7.1, §7.2

**Scope**
- YAML `Workflow` → graph model → durable execution; triggers from topics; run keys from event subjects.

**Acceptance criteria**
- [ ] The claims-processing example from the design plan runs end to end

### P4-06 · oagents CLI
Labels: area:devex, area:declarative
Depends on: P4-03
Design: §7.3

**Scope**
- `validate`, `diff`, `register`, `rollout`, `replay`, `eval` against a cluster or offline.

**Acceptance criteria**
- [ ] Usable in CI pipelines; documented

### P4-07 · Oagents MCP server for coding agents
Labels: area:declarative, area:interop, area:security
Depends on: P4-03
Design: §7.3

**Scope**
- MCP tools: list/describe agents and event types, validate, register, run test events, get run trace, rollout — authorized and approval-gated.
- Instructions/skill bundle so coding agents author definitions correctly.

**Acceptance criteria**
- [ ] A coding agent registers a valid agent through the MCP server; privileged actions require approval

### P4-08 · MAF declarative YAML import/export
Labels: area:declarative, area:interop
Depends on: P4-04
Design: §7.3, §15 (D19)

**Scope**
- Import/export MAF `kind: Prompt` agents; mapped subset of MAF workflow actions; documented unsupported fields.

**Acceptance criteria**
- [ ] MAF sample agents import and run

### P4-09 · DevUI v1
Labels: area:devex, area:observability
Depends on: P4-02, P2-11
Design: §10 (DevUI)

**Scope**
- Event timeline per agent/session from journals; durable execution trees; approve/deny; dead-letter redrive; what-if replay against a new definition version.

**Acceptance criteria**
- [ ] Usable against local and Kubernetes clusters

### P4-10 · Sample: a coding agent builds and registers a workflow at runtime
Labels: area:devex, area:declarative
Depends on: P4-07, P4-05
Design: §7.3

**Scope**
- From a business-process description, a coding agent generates event types, agents and a workflow, validates them, tests in shadow mode and registers them.

**Acceptance criteria**
- [ ] Reproducible walkthrough in the docs

## EPIC P5 · Phase 5 — Kubernetes platform
Labels: phase-5

Kubernetes-native operation: Helm, operator and CRDs, KEDA autoscaling, network security, identity, gateway and sandbox integration, and the observability stack. Starts alongside Phase 1.

**Exit criteria**
- [ ] Production-like install on AKS/EKS/kind with autoscaling, policies and dashboards

### P5-01 · Container images and Helm chart
Labels: area:k8s
Depends on: P0-06
Design: §9.1

**Scope**
- Images for silos and gateway; chart with silo pools, downward-API configuration, rollout settings, PDBs, probes; values for membership, journal storage and streams.

**Acceptance criteria**
- [ ] `helm install` brings up a working cluster on kind and AKS

### P5-02 · Operator, CRDs and validating webhooks
Labels: area:k8s, area:declarative
Depends on: P5-01, P4-02
Design: §9.4, §15 (D7, D8)

**Scope**
- CRDs `OagentsCluster`, `Agent`, `Workflow`, `EventType`, `ModelProvider`, `ToolServer`, `AgentPolicy`; reconcile into the registry; status and conditions; .NET operator.

**Acceptance criteria**
- [ ] `kubectl apply` of an `Agent` registers it; status reflects the active version

### P5-03 · KEDA autoscaling on agent signals
Labels: area:k8s, area:observability
Depends on: P5-01, P1-11
Design: §9.2

**Scope**
- `ScaledObject`s per pool on inbox depth, runnable executions, active turns and broker lag; conservative scale-in policy.

**Acceptance criteria**
- [ ] Load test shows scale-out and safe scale-in without message loss

### P5-04 · Network security: NetworkPolicies, Orleans TLS, mesh guidance
Labels: area:k8s, area:security
Depends on: P5-01
Design: §9.3

**Scope**
- Default-deny NetworkPolicies (silo ports restricted to silo pods, egress via gateway); Orleans TLS between silos; documented mesh port exclusions.

**Acceptance criteria**
- [ ] Policies verified in CI; silo traffic encrypted

### P5-05 · Workload identity and agent identity tokens
Labels: area:k8s, area:security
Depends on: P1-10
Design: §9.3, §15 (D17)

**Scope**
- Pod identity (Azure WI, IRSA, GKE WI; SPIFFE or `podCertificate` for mTLS); runtime-minted short-lived agent tokens with agent and on-behalf-of user claims; verification at the gateway and tools.

**Acceptance criteria**
- [ ] A downstream tool authorizes by agent and user identity

### P5-06 · agentgateway integration for LLM, MCP and A2A traffic
Labels: area:k8s, area:security, area:interop
Depends on: P5-05
Design: §9.3, §15 (D18)

**Scope**
- Egress/ingress policies (JWT, CEL authorization, rate limits, MCP tool-level policy); credential injection so agents never hold provider keys.

**Acceptance criteria**
- [ ] A disallowed tool call is blocked at the gateway and visible in traces

### P5-07 · Sandboxed code execution (agent-sandbox / Agent Substrate)
Labels: area:k8s, area:security, area:ai
Depends on: P2-04, P5-01
Design: §9.3

**Scope**
- Code-execution tool backed by agent-sandbox (`SandboxClaim`, warm pools; gVisor/Kata) with Agent Substrate as an alternative; resource and egress limits.

**Acceptance criteria**
- [ ] Model-generated code never runs in silos; sandbox limits enforced

### P5-08 · Observability stack: OTel Collector, dashboards and alerts
Labels: area:observability, area:k8s
Depends on: P1-11
Design: §10

**Scope**
- Collector configuration (k8s attributes, tail sampling, redaction); Prometheus, Tempo and Loki wiring; Grafana dashboards (overview, agents, LLM usage & cost, tools & MCP, workflows & HITL, messaging & backpressure, Orleans, journal); `PrometheusRule` alerts.

**Acceptance criteria**
- [ ] Dashboards and alerts shipped in the chart and populated in a demo cluster

### P5-09 · Upgrade and drain runbooks, chaos tests in CI
Labels: area:k8s
Depends on: P5-01, P1-15
Design: §9.1, §16

**Scope**
- Runbooks for rolling upgrades, blue/green (distinct `ClusterId`), scale-in and storage failover; chaos scenarios in CI on kind.

**Acceptance criteria**
- [ ] Rolling upgrade under load passes in CI with no loss

## EPIC P6 · Phase 6 — Interop & multi-language
Labels: phase-6

Open the runtime to other agents, UIs and languages: A2A, OpenAI Responses, AG-UI, MCP exposure, kagent, the worker protocol and a Python prototype.

**Exit criteria**
- [ ] An external A2A agent (e.g., from kagent) and a Python worker participate in a durable workflow

### P6-01 · A2A 1.0 server and client
Labels: area:interop
Depends on: P2-11
Design: §8, §9.3

**Scope**
- Expose agents over A2A with signed agent cards generated from definitions; `contextId` ↔ session key; tasks and streaming; proxy grain acting as client for remote A2A agents.

**Acceptance criteria**
- [ ] Conformance against the A2A 1.0 test suite or reference agents

### P6-02 · OpenAI Responses and AG-UI 1.0 endpoints
Labels: area:interop
Depends on: P2-11
Design: §3

**Scope**
- Responses-compatible API and AG-UI 1.0 (interrupt/resume, reasoning events) backed by agent grains and durable drafts.

**Acceptance criteria**
- [ ] Standard clients work unmodified against Oagents

### P6-03 · Expose agents as MCP tools
Labels: area:interop
Depends on: P2-11
Design: §3

**Scope**
- MCP server exposing selected agents/workflows as tools (stateless MCP, Tasks extension for long runs).

**Acceptance criteria**
- [ ] An MCP client invokes an Oagents agent as a tool

### P6-04 · kagent interoperability
Labels: area:interop, area:k8s
Depends on: P6-01
Design: §1, §15 (D18)

**Scope**
- kagent agents call Oagents agents and vice versa over A2A; evaluate running Oagents as a kagent Harness.

**Acceptance criteria**
- [ ] Bidirectional A2A demo; Harness evaluation documented

### P6-05 · Worker protocol v1 spec and conformance tests (A2A-first)
Labels: area:interop
Depends on: P6-01
Design: §8

**Scope**
- Evaluate A2A's proto/gRPC binding first; specify only what it lacks (delivery acks, leases, state deltas, flow control, auth); `.proto` + spec + conformance tests; `RemoteAgent` proxy grain.

**Acceptance criteria**
- [ ] Spec reviewed; conformance suite runnable against any worker

### P6-06 · Python worker SDK prototype
Labels: area:interop
Depends on: P6-05
Design: §8

**Scope**
- Minimal Python worker implementing the protocol; sample agent participating in a durable workflow.

**Acceptance criteria**
- [ ] Python agent passes the conformance suite

### P6-07 · AsyncAPI export for topics and event types
Labels: area:interop, area:docs
Depends on: P1-04
Design: §8

**Scope**
- Generate AsyncAPI 3.1 documents from the topic and event-type registries.

**Acceptance criteria**
- [ ] Generated documents validate and render

### P6-08 · Evaluate executing MAF workflows on Oagents
Labels: area:interop, area:workflows
Depends on: P3-02
Design: §15 (D19)

**Scope**
- Prototype an `IWorkflowExecutionEnvironment` that runs MAF `Workflow` graphs on Orleans durable tasks; assess fidelity and effort.

**Acceptance criteria**
- [ ] Recommendation recorded as an ADR

## EPIC PX · Cross-cutting — Docs, security, performance, templates
Labels: cross-cutting

Work that spans all phases.

**Exit criteria**
- [ ] Docs, threat model, performance baselines and templates in place for the first preview

### PX-01 · Documentation site and migration guide
Labels: area:docs
Depends on: P0-02
Design: §13

**Scope**
- Docs site structure (concepts, guides, reference, ADRs); migration guide from current Oagents (`Event`/`AiAgent<T>` → vNext).

**Acceptance criteria**
- [ ] Docs published per preview; migration guide covers the three legacy samples

### PX-02 · Threat model and security review
Labels: area:security
Depends on: P0-02
Design: §11

**Scope**
- Threat model (runtime-registered agents, tool use, prompt injection, tenant isolation, identity, journal PII with crypto-shredding); review before the first preview.

**Acceptance criteria**
- [ ] Threat model documented; findings tracked as issues

### PX-03 · Performance benchmark suite and published baselines
Labels: area:runtime
Depends on: P0-10
Design: §14

**Scope**
- Benchmarks for publish/handle throughput, latency, activation density (agents per silo), journal write cost, recovery time; tracked per release.

**Acceptance criteria**
- [ ] Benchmarks run in CI with published baselines

### PX-04 · Templates: dotnet new oagents-app / oagents-agent
Labels: area:devex
Depends on: P1-13
Design: §12

**Scope**
- Project and item templates including Aspire AppHost, a sample agent, tests and deployment manifests.

**Acceptance criteria**
- [ ] `dotnet new oagents-app` runs locally out of the box

<!-- BACKLOG:END -->
