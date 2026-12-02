# Oagents vNext — Deep Analysis

> **Status:** Draft v0.2 for iteration · **Date:** 2026-12-02 · v0.2 adds the MAF Durable Task extension (§3.7) and the landscape research (§5)
> **Companion:** [`02-design-plan.md`](02-design-plan.md) (the proposed architecture and roadmap)

**Sources analyzed (pinned)**

| Source | Version / commit | Notes |
|---|---|---|
| `microsoft/autogen` | `8390985` (2026-11-12) | **Archived.** README points to MAF as successor |
| `microsoft/agent-framework` (MAF) | `1fc99f2` (2026-12-02); releases .NET `1.28.0`, Python `1.26.0` | 56 ADRs in `docs/decisions` |
| `microsoft/agent-framework-durable-extension` | `f3dfdd8` (2026-11-09); release `v1.16.0` | Durable agents and workflows on Durable Task, moved out of MAF core |
| `dotnet/orleans` | `v10.4.2` stable (2026-10-30) + `main` | `main` adds `Microsoft.Orleans.Durable` (alpha, `net11.0`, not yet on NuGet) |
| .NET | 11.0.0 GA (2026-11-10, STS to 2028-11); 10.0 LTS; **8.0 and 9.0 are EOL** | Current Oagents targets `net8.0` |
| Protocols & standards | A2A spec `1.0.1` (.NET SDK `1.0.0-preview4`) · MCP spec `2026-07-28` (C# SDK `2.4.0`) · AG-UI `1.0` · OTel GenAI semconv `v0.1.0` (Development) · CloudEvents `1.0.2` · AsyncAPI `3.1.0` | See §5 |
| Kubernetes ecosystem | kagent `1.0.1` · Agent Substrate `1.0.1` · agentgateway `1.8.1` · agent-sandbox `1.0.12` · KEDA `2.21.1` · Aspire `17` (`Aspire.Hosting.Orleans` 17.0.0) | See §5 |
| `microsoft/project-oagents` | `e4d2623` | Baseline |

---

## 0. Key findings (TL;DR)

1. **AutoGen is archived.** Its lasting contribution is the *event-driven core model*: `AgentId(type,key)`, `TopicId(type,source)`, subscriptions that map a topic's *source* to an agent *key*, the split between direct send (RPC) and publish (events), a CloudEvents envelope, and protobuf type names for cross-language messaging. Everything above that (teams, Magentic-One) is built from those primitives.
2. **AutoGen .NET's Orleans gateway used Orleans as a registry only.** Agents lived in gRPC workers; Orleans grains held worker/subscription registries and a 5-second message buffer. No durable delivery, no event sourcing, state as JSON snapshots, and several unfinished paths (`TODO: Activate the worker: load state`, `NotImplementedException` in group chat). The "agents are grains" idea from Oagents never made it in.
3. **MAF is an excellent agent *library*, not a distributed runtime.** `AIAgent` on top of `Microsoft.Extensions.AI` (`IChatClient`), tools/MCP/skills/CodeAct, middleware, context providers, tool approvals, an in-process Pregel-style workflow engine with checkpoint *snapshots*, declarative YAML for agents and workflows (Power Fx), and protocol hosting (A2A, AG-UI, OpenAI Responses). No actor model, no event sourcing, no Kubernetes story, and declarative agents are startup-time registrations.
4. **MAF's durability lives in a separate Durable Task extension** — and it has real gaps. Each agent session is a Durable Task *entity* holding a versioned state snapshot; multi-agent flows and workflows are orchestrations. Individual model/tool steps are **not recorded** (a crash re-executes the run and can repeat tool side effects), durable runs **cannot be cancelled**, streaming needs an app-level Redis add-on, and it requires an external backend (Durable Task Scheduler). Worth adopting: versioned state schemas with cross-language fixtures, explicit history ownership and retention policies.
5. **Orleans grew exactly the substrate Oagents needs — very recently.** `Microsoft.Orleans.Durable` (alpha, `net11.0`; consolidated on `main` 2026-11-21, Durable Tasks landed 2026-11-20, not yet on NuGet) adds **Journaling** (event-sourced durable collections, an append-only `IDurableLog<T>` with *streaming drafts* and resumable watch streams), **Durable Messaging** (transactional inbox/outbox per grain, dedup, retries, dead letters, scheduled delivery), **Durable Jobs** (sharded one-time timers), and **Durable Tasks** (Temporal-style replayed executions with signals, durable delays, combinators, versioning, and Roslyn analyzers). Orleans also ships a NATS JetStream stream provider in-tree.
6. **The Kubernetes agent ecosystem matured in Q4 2026** — kagent 1.0 (CNCF; CRDs + A2A gateway over Agent Substrate's sandboxed actors), agentgateway 1.8 (LLM/MCP/A2A-aware Gateway API proxy with CEL authorization), agent-sandbox 1.0 (gVisor/Kata sandboxes), A2A 1.0, MCP `2026-07-28` (stateless core), AG-UI 1.0. Oagents should **integrate** with these for gateway, sandboxing and protocols, and differentiate on durable, event-sourced, stateful agent execution.
7. **There is still a clear gap.** No mainstream framework combines virtual actors + event sourcing + in-cluster durable execution + Kubernetes-native operations for agents (Dapr Agents comes closest conceptually, Python-only). That is the niche for Oagents.
8. **Oagents today is a prototype** (~15 core files, `net8.0` (EOL), Semantic Kernel 1.10, Orleans 8.1, untyped `Dictionary<string,string>` events, whole-state persistence, Dapr variant). A clean vNext break is warranted; the *ideas* (agents as grains, event-driven by default, implicit stream subscriptions keyed by session) are the right ones.

---

## 1. Oagents today (baseline)

| Area | Current implementation | Assessment |
|---|---|---|
| Agent model | `Agent : Grain, IGrainWithStringKey`; on activation subscribes to stream `StreamId.Create(Namespace, grainKey)`; agents use `[ImplicitStreamSubscription(ns)]` | Right instinct (agents = grains, event-driven, keyed by session). Every agent type in a namespace receives every event and filters with `switch (item.Type)` → no routing model, wasted LLM calls (`"NOTFORME"` prompts in samples) |
| Events | `Event { Type, Subject, Dictionary<string,string> Data }` | Untyped; no id, time, source, correlation, schema, or trace context |
| Publishing | `PublishEvent(ns, id, Event)` → Orleans stream | Fire-and-forget; delivery depends on the stream provider (memory streams in samples) |
| AI | `AiAgent<T>` coupled to Semantic Kernel 1.10: `CallFunction(template)`, `AddKnowledge` via SK memory | Prompt-template calls only; no tool loop, MCP, streaming, structured output |
| State | `IPersistentState<AgentState<T>>` with full chat history + data, written after each call | Whole-state rewrites; unbounded history; no journal/audit |
| Hosting | Samples use `UseLocalhostClustering`, memory streams, ACA via `azd`, App Insights | No K8s, no OTel, no Prometheus/Grafana |
| Orchestration | Emergent choreography between agents (Writer → Auditor → Writer); Dispatcher with `[DispatcherChoice]` attributes for LLM intent routing | Nice patterns worth productizing (router, reviewer loop) |
| Variants | `Oagents.Dapr` (actors + pub/sub) | Divides focus; Dapr Agents now covers that space |

---

## 2. AutoGen

### 2.1 Core model (Python `autogen-core`, the most mature part)

- **Agents & runtime.** `RoutedAgent` dispatches typed messages to handlers (`@message_handler`, `@event`, `@rpc`). `AgentRuntime` exposes `send_message` (request/response), `publish_message` (one-way broadcast), `register_factory`, `add_subscription`, and agent/runtime `save_state`/`load_state`. `MessageContext` carries sender, topic, message id, `is_rpc`, cancellation. `InterventionHandler`s can rewrite or drop (`DropMessage`) messages (a hook for policy).
- **Topics & subscriptions (the key idea).** `TopicId(type, source)`: *type* = what happened, *source* = the context it happened in. `TypeSubscription(topic_type → agent_type)` routes to `AgentId(agent_type, key = topic.source)`. Publishing `TopicId("chat.message", "session-42")` therefore reaches the `"session-42"` instance of each subscribed agent type. `TypePrefixSubscription` enables prefix matching. This gives per-session/per-tenant/per-entity instance scoping *without* putting scope into payloads.

```text
publish(msg, TopicId(type="orders.created", source="cust-17"))
        │  subscriptions: orders.created → billing, orders.created → audit
        ▼
AgentId("billing","cust-17")   AgentId("audit","cust-17")   ← instances created on demand
send(msg, AgentId("pricing","cust-17")) ──► response (RPC)
```

- **Runtime semantics.** `SingleThreadedAgentRuntime` = one asyncio queue, receipt-order delivery, `run_until_idle`; explicitly *not* for high throughput. Tracing context is carried in a message envelope (`_telemetry.py`).
- **Distributed runtime.** `GrpcWorkerAgentRuntime` ↔ `GrpcWorkerAgentRuntimeHost`: a transport, not a durability layer (insecure channel by default, retries on `UNAVAILABLE`, no persistence, single host).

### 2.2 .NET `Microsoft.AutoGen.*` — the Orleans gateway work

```text
 .NET / Python worker ──gRPC OpenChannel + OpenControlChannel──► RuntimeGateway.Grpc ──grain calls──► RegistryGrain        (workers, agent types, subscriptions; persisted)
 (factories + agent instances)        CloudEvents + RPC                                          └──► MessageRegistryGrain (bounded per-topic buffer, ~5s, dead letters)
```

| Topic | What exists | Gaps found |
|---|---|---|
| Identity | `AgentId(Type, Key)` rendered `type/key`; type regex-validated (`Contracts/AgentId.cs`) | — |
| Routing | `TopicId(Type, Source="default")`, `TypeSubscription`, `TypePrefixSubscription`; in-proc publish iterates subscriptions, lazily creates agents, skips self-delivery | `TopicId.IsWildcardMatch` TODO; in-proc direct send sets `IsRpc = false` |
| Envelope | CloudEvents: `type`←topic type, `source`←topic source, `id`←message id, proto payload, `dataschema`←proto full name, sender type/key as extension attrs (`Core.Grpc/CloudEventExtensions.cs`) | `CloudEventSurrogate` TODO for remaining props |
| Type system | `ProtobufTypeNameResolver` → `Descriptor.FullName` = portable cross-language type name; state is JSON | Non-proto messages rejected |
| Orleans usage | Only `IRegistryGrain` and `IMessageRegistryGrain`; random compatible worker chosen per type; `(type,key)→worker` map in memory; workers purged after 1 min | **Agents are not grains**; no streams, reminders, or Orleans placement for agents; HA/failover of in-memory maps unaddressed |
| State | `ISaveState` JSON snapshots; whole-runtime save/load | `TODO: Activate the worker: load state`; no journal, no versioned migrations |
| Delivery | In-proc `ConcurrentQueue`; gateway bounded buffer | No acks, dedup, ordering, backpressure, or exactly-once story |
| Security | — | No worker authn/authz on the gateway |
| AgentChat (.NET) | Group chat scaffolding, round robin, termination, state | `GroupChatManagerBase` throws `NotImplementedException` |
| Hosting | `AgentsAppBuilder` (assembly scanning, inferred subscriptions), Aspire bits, trace context in CloudEvents | `InProcessRuntime`: `// TODO: Bind tracing`, cancellation TODOs |

**Lesson:** the *contracts* were good (identity, topics, envelope, portable type names); the runtime made Orleans a sidecar registry instead of the agent host, and never reached durability. For vNext, invert it: **agents are grains** in-cluster; foreign-language agents attach through proxy grains (see design plan §8).

### 2.3 AgentChat, teams and Magentic-One

- Teams are *patterns on top of the core*, not a second engine: `BaseGroupChat` creates a group topic, a manager topic, one topic per participant and an output topic; participant containers subscribe to their own + group topic; the manager selects the next speaker. Variants differ only in control policy: `RoundRobinGroupChat`, `SelectorGroupChat` (LLM picks speaker), `Swarm` (handoff messages), `MagenticOneGroupChat`, `GraphFlow`/`DiGraphBuilder`.
- Termination conditions compose with `|` and `&` (max messages, text mention, token usage, timeout, external, handoff, source match…).
- **Magentic-One** = the canonical autonomous loop: task ledger (facts, plan) + progress ledger (is the request satisfied? are we looping? who's next?), stall counter → replan, turn/stall budgets. The reusable idea is *explicit, persisted control state*, not the prompts.
- Human-in-the-loop is modeled as a `UserProxyAgent`, a handoff to a user, or external termination.

### 2.4 Declarative component model

`ComponentModel { provider, component_type, version, component_version, config }` with `dump_component`/`load_component`, `_to_config`/`_from_config`, versioned migrations (`_from_config_past_version`), JSON Schema generation (`component-schema-gen`). AutoGen Studio builds and runs whole teams from these documents. Provider strings are Python import paths; loading is restricted to allow-listed namespaces (`AUTOGEN_ALLOWED_PROVIDER_NAMESPACES`) — a guardrail, not a sandbox.

### 2.5 Keep / avoid

| Keep | Avoid |
|---|---|
| `AgentId(type,key)`; `TopicId(type,source)`; source→key routing | Runtime that *transports* but doesn't *persist* |
| Separate send (RPC) vs publish (events) | Snapshot-only state; in-memory registries for routing |
| CloudEvents envelope; portable schema-based type names | Provider strings that load arbitrary code from definitions |
| Teams as policies over pub/sub; composable termination | Unauthenticated gRPC gateway |
| Explicit ledgers for autonomous loops; budgets | Two parallel APIs (old `AutoGen.Core` vs `Microsoft.AutoGen`) |
| Replay chat client for deterministic tests | Shipping orchestration with `NotImplementedException` paths |

---

## 3. Microsoft Agent Framework (MAF)

### 3.1 Agent abstraction and packages

- `AIAgent` (`Microsoft.Agents.AI.Abstractions`): `CreateSessionAsync`, `SerializeSessionAsync`/`DeserializeSessionAsync` (agent-specific JSON), `RunAsync` → `AgentResponse`, `RunStreamingAsync` → `IAsyncEnumerable<AgentResponseUpdate>`. Only dependency: `Microsoft.Extensions.AI.Abstractions`.
- `ChatClientAgent` (`Microsoft.Agents.AI`) adapts any `IChatClient` (`.AsAIAgent(...)`), with function invocation middleware (`FunctionInvocationDelegatingAgent`), structured output, run context, feature collections.

| Package | Purpose | Stability (csproj markers) |
|---|---|---|
| `Microsoft.Agents.AI.Abstractions` | `AIAgent`, `AgentSession`, responses | Released |
| `Microsoft.Agents.AI` | `ChatClientAgent`, middleware, builders | Released |
| `Microsoft.Agents.AI.Workflows` (+ `.Declarative`) | Executor graph, checkpointing, YAML workflows | Released / mixed |
| `Microsoft.Agents.AI.Hosting` (+ AspNetCore, A2A, AGUI) | `AddAIAgent`, session stores, protocol endpoints | Preview |
| `Microsoft.Agents.AI.Hosting.OpenAI` | OpenAI Responses-compatible hosting (`IResponsesService`) | Alpha |
| `Microsoft.Agents.AI.Mcp` | MCP client, MCP-backed skills | Alpha |
| `Microsoft.Agents.AI.AgentHooks` | Hook/gating enforcement | Alpha |
| `.Hyperlight` / `.LocalCodeAct` / `.Tools.Shell` | CodeAct and shell execution | Preview |
| `.CosmosNoSql` / `.Valkey` / `.Mem0` | Session/memory stores | Preview/alpha |
| `.Purview` | Governance integration | — |

### 3.2 Tools, safety and governance

Function tools are `AIFunction`s (M.E.AI). MCP integration with explicit session-lifetime ADRs (workflow-owned / invocation-owned sessions). "Agent Skills" are discoverable bundles of instructions/resources/capabilities (incl. MCP-sourced). Code execution via Hyperlight micro-VMs, local CodeAct, or Docker shell. Middleware at agent and function level; **tool approval** (HITL) is a first-class concept (ADR 0006; ADR 0049 deals with *unanswered* approvals). Prompt-injection defense (ADR 0024), host-owned HTTP/MCP **destination allowlists** (ADRs 0049/0055) and separate consent for MCP *discovery* vs *invocation* (ADR 0056). Purview for data governance.

### 3.3 Sessions, memory, context

`AgentSession` + `ChatHistoryProvider` (reducers/compaction) + `AIContextProvider` (memory/RAG injection). Hosting adds `AgentSessionStore` (in-memory, Cosmos, Valkey) and `IsolationKeyScopedAgentSessionStore` for per-user isolation. These are **snapshots**, not an event history.

### 3.4 Workflows

```text
Superstep k: run eligible executors on their inbound messages ─► collect outbound messages
             ─► barrier (commit edge/state) ─► Superstep k+1 delivers them   (Pregel/BSP)
```

- `Executor`s with typed handlers (`[MessageHandler]` + source generator); `WorkflowBuilder` with direct, conditional, switch, fan-out and fan-in edges; sub-workflows; agents as executors.
- Events: executor invoked/completed, superstep completed, `RequestInfoEvent`, `WorkflowOutputEvent`, agent run updates. `InProcessExecution` modes: off-thread (streaming), lockstep, concurrent.
- **Checkpointing:** `Checkpoint(stepNumber, WorkflowInfo, RunnerStateData, stateData, edgeStateData, parent)`; stores: in-memory/JSON, file, Cosmos NoSQL, Foundry; `ResumeAsync`/`ResumeStreamingAsync`; parent links give "time travel" to a prior snapshot.
- **HITL:** `RequestPort` emits `ExternalRequest`; caller replies with `ExternalResponse(PortInfo, RequestId, Data)`; pending requests are included in checkpoints.
- **Seam:** `IWorkflowExecutionEnvironment` — only an in-process implementation ships.
- **Orchestrations:** Sequential, Concurrent, Handoff, GroupChat (manager), Magentic — built on the workflow engine.

### 3.5 Declarative agents and workflows

```yaml
kind: Prompt                      # agent
name: Assistant
instructions: You are a helpful assistant...
model: { options: { temperature: 0.9, chatToolMode: auto } }
tools:
  - kind: function
    name: GetWeather
    parameters: { properties: { location: { kind: string, required: true } } }
```

```yaml
kind: Workflow                    # workflow (Power Fx expressions, scopes Local/System/Topic)
trigger:
  kind: OnConversationStart
  id: demo
  actions:
    - kind: InvokeAzureAgent
      id: ask
      agent: { name: StudentAgent }
    - kind: SetVariable
      id: inc
      variable: Local.TurnCount
      value: =Local.TurnCount + 1
    - kind: ConditionGroup
      id: loop
      conditions:
        - condition: =Local.TurnCount < 4
          actions: [ { kind: GotoAction, id: again, actionId: ask } ]
```

Action catalog includes `SendActivity`, `InvokeAzureAgent`, `SetVariable(s)`, `ConditionGroup`, `Foreach`, `GotoAction`, `Question`, `RequestExternalInput`, `Break/ContinueLoop`, `EndWorkflow/Conversation`, HTTP/MCP/function tool actions. Security is host policy (allowlists), not YAML trust. **No canonical JSON Schema** was found in `declarative-agents/`; definitions are schema-by-example and tied to Copilot Studio/Foundry semantics.

### 3.6 Hosting, protocols, durability, observability

- **Hosting:** `AddAIAgent` (DI, startup-time), session stores, channels, identity context, per-user isolation. Protocols: **A2A** server, **AG-UI**, **OpenAI Responses**. Notably, `IResponsesService` docs mention Orleans grains as a possible backing implementation.
- **Durability:** moved to `microsoft/agent-framework-durable-extension` — analyzed in §3.7.
- **Observability:** opt-in `OpenTelemetryAgent` wrapper (`.UseOpenTelemetry()`), `invoke_agent` spans + token/duration metrics, sensitive content opt-in (ADR 0003).
- **Distributed/K8s:** no actor runtime, no Kubernetes operator/Helm/KEDA guidance; cross-process = A2A.

### 3.7 The Durable Task extension (`microsoft/agent-framework-durable-extension`)

Packages: `Microsoft.Agents.AI.DurableTask` (self-hosted console/containers/AKS), `Microsoft.Agents.AI.Hosting.AzureFunctions`, Python `agent-framework-durabletask` / `-azurefunctions`.

```text
caller / orchestration ──► Durable Task client ──► backend: Durable Task Scheduler (managed) / emulator
                                                          │
                 ┌────────────────────────────────────────┼──────────────────────────────┐
          agent entity per session                  orchestrations                   activities
   AgentEntity : TaskEntity<DurableAgentState>   (multi-agent flows, workflow runs)  (workflow executors)
          id: dafx-v2-{agent}, key = session
 optional app add-on: response handler ──► Redis Streams ──► reconnecting reader (sample 07)
```

| Aspect | How it works | Assessment for Oagents |
|---|---|---|
| Agent durability | Each session is a Durable Task **entity** (`dafx-v2-{name}`, key = session key; public form `@name@key`; legacy `dafx-{name}` still routed). Runs are serialized entity operations; state is a **versioned snapshot** (`DurableAgentState`) including conversation history | Snapshot per session, not an event journal |
| Run semantics | Model and tool calls run inside the entity operation; individual steps are **not recorded**. A crash can re-execute the run and **repeat tool side effects** — the README tells tool authors to make tools idempotent | Oagents' durable turns record each model/tool step once |
| Cancellation & streaming | Durable-agent cancellation is unsupported (`DurableAIAgent`); the proxy throws for streaming. "Reliable streaming" (sample 07) is an app-level Redis Streams handler with cursor resume, polling and TTL | Oagents: cancellable turns; journal-native drafts with `(epoch, sequence)` resume |
| Multi-agent | Caller-written orchestrations: chaining, fan-out/fan-in, conditionals, HITL via `WaitForExternalEvent` + durable timer; long-running tools moved behind durable boundaries (sample 06); agent-as-MCP-tool on Functions | Same patterns map to Durable Tasks + `DurableSignal` |
| Workflows | MAF workflows mapped onto orchestrations (runner/client), executors as activities, edge routers; orchestration history replaces checkpoints; determinism rules apply | Good precedent for mapping graph workflows onto durable execution |
| History | Entity-owned or custom history provider (conflicting ownership rejected); history retention separate from entity TTL; ADR 0032 (durable-thread compaction) is the only ADR | Adopt explicit ownership + retention policies |
| Schemas | `schemas/durable-agent-entity-state.json` with shared .NET/Python fixtures (1.2/2.0, lossless/pruned) and compatibility tests; workflow output formats are *not* asserted equal across languages | **Adopt**: versioned state schemas + cross-language fixtures |
| Hosting | Workers in containers/AKS or Azure Functions; requires Durable Task Scheduler (or emulator) | External backend; no K8s-native control plane, autoscaling contract, or runtime declarative registration |

**Takeaway:** MAF's durable story is "durable sessions + orchestrations on an external engine". Oagents can offer strictly stronger semantics (per-step recording, cancellation, journal-native streaming, transactional messaging) with no external engine — and should use the extension's sample scenarios as acceptance tests.

### 3.8 Keep / mirror / differ

| Reuse directly | Mirror (compat layer) | Do differently in Oagents |
|---|---|---|
| `Microsoft.Extensions.AI` (`IChatClient`, `AIFunction`, middleware) | Prompt-agent YAML fields (`name`, `description`, `instructions`, `model`, `tools`) via import/export | Agents are addressable, durable virtual actors (MAF agents are objects) |
| MCP C# SDK; A2A SDK | Workflow concepts: typed executors, request ports, outputs, events | Event-sourced journals instead of snapshot checkpoints |
| Optionally host MAF `AIAgent`s inside Oagents grains (adapter) | Orchestration pattern names and semantics | Durable execution *in-cluster* (Orleans Durable Tasks) instead of an external Durable Task backend |
| Safety ideas: approval, allowlists, discovery vs invoke consent | Durable-extension sample scenarios as acceptance tests | Runtime registration with versioned rollout and admission, not startup DI |
| Durable extension: versioned state schemas with cross-language fixtures; history ownership and retention policies | | Per-step recorded, cancellable durable turns; journal-native resumable streaming |
| | | Kubernetes-native operations (operator, CRDs, KEDA, policies) |

---

## 4. Orleans 10.x and `Microsoft.Orleans.Durable` — the substrate

### 4.1 Stable Orleans 10.4 (relevant highlights)

- Clustering providers: Azure Table, Cosmos DB, Redis, ADO.NET (incl. PostgreSQL), DynamoDB, Consul, ZooKeeper, Cassandra, Firestore; membership consistency hardened in 10.4. No single recommended provider — "pick one you already operate reliably".
- **Kubernetes guidance (Orleans docs, Aug 2026):** configure silos from the downward API (`POD_NAME`, `POD_IP`, cluster/service ids); `Microsoft.Orleans.Hosting.Kubernetes` "isn't generally recommended" (fits one Deployment per cluster; lists/watches/labels pods, needs pod RBAC; still needs a clustering provider). Rollout: `maxUnavailable: 0`, surge 1, PDB, pod grace period (150 s) above host shutdown timeout (120 s), no CPU limits, scale in one pod at a time, distinct `ClusterId` for blue/green. Silos talk pod-IP to pod-IP on 11111/30000 — never via a Service VIP; exclude these ports from mesh interception unless the mesh preserves Orleans' long-lived TCP semantics.
- Placement & load: resource-optimized placement is the default (since 9.2); silo-metadata placement filters and role-based placement; the activation **rebalancer and repartitioner are experimental** (`ORLEANSEXP002`/`001`); memory-based activation shedding is **off by default**; the docs point to the platform autoscaler for capacity.
- Streaming providers — stable: Memory, Azure Queue, Event Hubs (rewindable), Kinesis (rewindable), SQS; alpha: ADO.NET, **NATS JetStream**, Redis Streams (rewindable). Kafka and Service Bus are not built in (community Kafka provider is stale). No exactly-once delivery. 10.4 adds per-subscription start positions (`Latest`, `EarliestAvailable`). Broadcast channels are non-persistent, best effort.
- Persistence: Azure, Cosmos, ADO.NET, Redis, DynamoDB, memory; transactions; reminders (stable recurring scheduler). Classic `Orleans.EventSourcing` (`JournaledGrain<TState,TEvent>`) remains supported, but its built-in log-consistency providers are snapshot, whole-log-in-one-record ("isn't an append-optimized production event store") or custom; a community KurrentDB provider exists (preview).
- Observability: meter `Microsoft.Orleans` (hyphenated instrument names, normalized to underscores by Prometheus exporters); 10.4 made request latency a native histogram and renamed `type` → `grain_type` (dashboard-breaking); ActivitySources `Microsoft.Orleans.Application`, `.Runtime`, `.Lifecycle`, `.Storage`, `.DurableJobs`; `AddActivityPropagation()` carries W3C context across grain calls.
- Aspire: `Aspire.Hosting.Orleans` 17.0.0 (Aspire 17, 2026-11-18) models clustering/storage/streams; publishing to Kubernetes via `Aspire.Hosting.Kubernetes` (Helm). Orleans docs list AI-agent sessions as a canonical grain scenario.
- Serialization: NativeAOT building blocks, opt-in serializer hot reload.

### 4.2 `Microsoft.Orleans.Durable` (alpha, `net11.0`, on `main`)

| Feature | What it gives | Why it matters for agents |
|---|---|---|
| **Journaling** (`IDurableStateManager`) | Event-sourced durable components: `IDurableDictionary`, `List`, `Queue`, `Set`, `Value`, `Log`, `TaskCompletionSource`, `PersistentState`. Ordered journal, snapshots by thresholds, JSON Lines format (`[stateId,["set","alpha",1]]`), recovery before `OnActivateAsync`, storage providers: Azure Blob (append-blob WAL + checkpoints), Azure Table, S3 (incl. Express One Zone), Redis, volatile | Agent state = replayable journal: audit, time-travel, debugging. Small incremental writes instead of whole-state rewrites |
| `IDurableLog<T>` + **drafts** + watch streams | Append-only log with epochs/sequences; `BeginDraft` streams uncommitted items to readers with `includeDrafts`; `Commit`/`Abandon`; readers resume from `(epoch, sequence)`; `CaughtUp`/`Trimmed`/`Reset`/`Sealed` | **Durable, resumable token streaming** of LLM output; conversation history as a log; UI reconnects without losing the stream |
| **Durable Messaging** (`IInbox`/`IOutbox`) | Per-grain transactional outbox → receiver inbox; at-least-once + dedup by `MessageId` (7-day window); retries with backoff (6 h budget), dead letters, backpressure (`MaxCapacity`), scheduled delivery (`DeliverAt`); outgoing messages + state changes commit in **one journal write**; metrics for depth | Effectively-once event handling for agents; no lost or duplicated events across crashes; built-in backpressure; delayed events for autonomy |
| **Durable Jobs** | Sharded, rebalanced one-time jobs with retries | Durable timers: deadlines, follow-ups, "wake me in 3 days" |
| **Durable Tasks** (`DurableGrain`, `DurableTask<T>`) | Replayed executions: steps (`DurableTask.Run`), inline effects (`RunInline`), child tasks on other grains, detached tasks, `WhenAny`/`Race`/`WaitAsync`, durable `Delay`/`DelayUntil`, **`DurableSignal<T>`** (external events, e.g. approvals), cancellation with reasons, `GetVersion` for code evolution, task references/addresses, subscriptions; Roslyn analyzers (replay, identity, state mutation, versioning) | Crash-proof agent loops (each LLM/tool call recorded once), durable workflows, HITL approvals that wait for days, sagas/compensation — all inside the Orleans cluster |
| **`Orleans.Durable.Http`** | Long-running HTTP operations with idempotency keys, webhooks, Nexus-style endpoints | Long-running tools and external callbacks that resume durable executions |

**Maturity and risk.** PR #11717 (merged 2026-11-21) consolidated Journaling, Durable Jobs, Messaging and Durable Tasks into `Microsoft.Orleans.Durable` (+ `.Abstractions`, `.AzureStorage`, `.S3`, `.Redis`) — all `net11.0`-only and `-alpha.1`; Durable Tasks landed 2026-11-20 (PR #10680). The consolidated package is **not on NuGet yet** (404 on 2026-12-02); the previously published `Microsoft.Orleans.Journaling` / `DurableJobs` / `Streaming.NATS` are `10.4.2-alpha.1`. Nightly builds: `https://pkgs.dev.azure.com/dnceng/public/_packaging/orleans-nightly/nuget/v3/index.json`. APIs and persisted formats may still change; no ADO.NET/PostgreSQL journal provider yet. → Adopt behind a thin seam, pin versions, gate on Phase-0 spikes, engage upstream (design plan, decision D1).

---

## 5. Landscape: Kubernetes-native agents, protocols and standards

### 5.1 Kubernetes-native agent platforms and components

| Project | Status (Dec 2026) | What it is | Relevance to Oagents |
|---|---|---|---|
| **kagent** (CNCF Sandbox) | 1.0.1 (2026-11-12) | Kubernetes control plane for agents. CRDs (`api.kagent.dev/v1alpha3`): `Agent`, `AgentTemplate`, `Harness`, `SandboxTemplate`, `EgressPolicy`, `ModelConfig`, `ModelProviderConfig`, `RemoteMCPServer`. Controller + PostgreSQL (sessions, tasks, history) + Agent Substrate actors; runtimes chosen by Harness (Go/Python ADK, Codex, Claude, custom); A2A gateway `/agents/{ns}/{name}` with session id = A2A `contextId` | Closest K8s-native peer, thin on durable stateful execution. Integrate via A2A; borrow CRD ergonomics; evaluate running Oagents as a custom Harness |
| **Agent Substrate** (CNCF Sandbox) | 1.0.1 (2026-11-20) | Maps many suspendable "actors" onto warm sandboxed worker pods (gVisor / Cloud Hypervisor); per-actor SPIFFE identity; egress gateway injects credentials | Sandboxed *compute* for untrusted harnesses and code — complementary to Orleans' *stateful* actors |
| **agentgateway** (AAIF / Linux Foundation) | 1.8.1 (2026-12-01) | Rust proxy for LLM, MCP (federation/virtualization) and A2A traffic; Gateway API conformant; `AgentgatewayPolicy`: JWT/API-key auth, CEL authorization, ext-auth, rate limits, MCP/AI backends, tracing; Istio ambient integration | Ingress/egress policy for agents, models and tools — don't re-implement this inside silos |
| **agent-sandbox** (kubernetes-sigs) | 1.0.12; APIs `v1beta1` | `Sandbox`, `SandboxTemplate`, `SandboxClaim`, `SandboxWarmPool`; isolation via gVisor/Kata `RuntimeClass` | Backend for code-execution tools |
| **Gateway API Inference Extension** | 1.6.2 | `InferencePool` routing for self-hosted models (full endpoint picker moved to llm-d) | Only relevant for self-hosted models |
| **Dapr Agents** | 1.1.1 (1.0 GA 2026-03) | Python framework; `DurableAgent` on Dapr Workflows (event-sourced replay) + actors, pub/sub, state stores | Closest conceptual peer; no .NET support found |
| **KEDA** | 2.21.1 | Scalers incl. Prometheus, Kafka, Event Hubs, NATS JetStream, Redis Streams, Temporal | Autoscaling on agent-level signals; Orleans docs offer no KEDA guidance (community scalers only) |

### 5.2 Identity and policy

- **Workload identity:** projected service-account tokens and `podCertificate` (X.509; stable in Kubernetes 1.37), SPIRE (CNCF graduated). **A pod hosts many agents, so pod identity cannot be agent identity:** use SPIFFE/`podCertificate` for pod mTLS and carry agent + user identity as signed token claims. Agent-identity standards are early IETF drafts (`draft-klrc-aiagent-auth`, `draft-ni-wimse-ai-agent-identity`, WIMSE WG; AAIF Identity & Trust WG). A2A 1.0 adds signed Agent Cards.
- **Policy:** Kyverno and OPA (both CNCF graduated) for admission; Cilium (graduated) for NetworkPolicy/eBPF; Istio ambient for mTLS and L4 authz — validate against Orleans' long-lived TCP connections or exclude Orleans ports.

### 5.3 Protocols and standards

| Standard | Status | Notes for Oagents |
|---|---|---|
| **A2A** | Spec 1.0.1 (AAIF/Linux Foundation); proto is normative; JSON-RPC, gRPC and REST bindings; 1.0 added `tasks/list`, multi-tenancy, version negotiation, signed cards | .NET SDK `A2A` is `1.0.0-preview4` (prerelease) with ASP.NET Core and gRPC packages. `contextId` ↔ session grain key |
| **MCP** | Spec `2026-07-28` (AAIF): **stateless core** (no `initialize`, no session id), `server/discover`, `subscriptions/listen`; Tasks became the `io.modelcontextprotocol/tasks` extension; multi-round-trip requests replace server-initiated elicitation/sampling; `_meta` carries OTel trace context; Client ID Metadata Documents replace dynamic client registration | C# SDK 2.4.0 is stable (v2 aligned with the spec; Tasks/Apps/Skills extension packages). Stateless MCP fits grain-per-session routing |
| **AG-UI** | 1.0 (2026-09-17): frozen spec, JSON Schema, HTTP+Protobuf binding; interrupt/resume, sub-agent and reasoning events | .NET `AGUI.Server` 1.0.1; the front-end protocol for streaming + HITL |
| **OTel GenAI semantic conventions** | Moved to `open-telemetry/semantic-conventions-genai` (v0.1.0, 2026-11-21), status **Development** — breaking changes still happen | Spans: `create_agent`, `invoke_agent`, `invoke_workflow`, `execute_tool`, `plan`; A2A spans `{a2a.method.name}`, MCP spans `{mcp.method.name} {target}`. Attributes: `gen_ai.operation.name`, `gen_ai.agent.id/name/version/description`, `gen_ai.conversation.id`, `gen_ai.provider.name`, `gen_ai.usage.*`. Metrics: `gen_ai.invoke_agent.duration`, `…inference_calls`, `…tool_calls`, `gen_ai.client.inference.usage.*`. **Pin the version** |
| **CloudEvents** | 1.0.2 (CNCF graduated); protobuf format in the spec repo; .NET SDK 2.9.0 | The event envelope |
| **AsyncAPI** | 3.1.0 | Documenting topics and event schemas |

### 5.4 Durable-execution comparators

- **Temporal** (MIT; server 1.32.2; .NET SDK 1.22.0): positions strongly for agents — OpenAI Agents SDK integration (GA), Google ADK, Workflow Streams (preview), Worker Versioning (GA), Nexus. A credible fallback for workflows, but one more system to operate.
- **Restate** (BSL 1.1; 1.8.x): journaled "durable agents", keyed Virtual Objects for sessions; no .NET SDK found.
- **Dapr Workflows / Dapr Agents:** event-sourced replay on Dapr sidecars; Python agents.
- **MAF Durable Task extension:** see §3.7.
- **Orleans Durable Tasks:** the same replay model *inside* the actor runtime — nothing extra to operate, but alpha.

---

## 6. Synthesis — the absolute minimum feature set for an agentic framework (2026)

Both AutoGen (by the end of its life) and MAF converged on the same core. A framework missing any **Tier 0** item is not credible today; **Tier 1** is needed for production; **Tier 2** is where Oagents differentiates.

| # | Capability | AutoGen | MAF | Oagents today | Tier |
|---|---|---|---|---|---|
| 1 | **Agent identity & lifecycle** (addressable instances, activation, passivation) | ✅ `AgentId`, factories | ◐ object + session, no addressing | ◐ grain key | 0 |
| 2 | **Model abstraction** (provider-agnostic chat, streaming, tool calls, structured output, middleware) | ✅ | ✅ M.E.AI | ◐ SK prompt calls | 0 |
| 3 | **Tool calling loop** (typed functions, schemas, iteration limits, parallel calls) | ✅ | ✅ | ❌ | 0 |
| 4 | **MCP client** (tools from MCP servers, lifecycle, auth) | ✅ | ✅ | ❌ | 0 |
| 5 | **Sessions, history & context** (persisted threads, compaction, memory/RAG providers) | ✅ | ✅ | ◐ unbounded history | 0 |
| 6 | **Agent messaging: direct (RPC) + publish/subscribe** with scoped routing, correlation, cancellation | ✅ | ❌ (in-proc graphs; A2A) | ◐ publish only | 0 |
| 7 | **Orchestration patterns** (sequential, concurrent, conditional, handoff, group chat, planner/magentic) | ✅ | ✅ | ◐ ad hoc | 0 |
| 8 | **Human-in-the-loop** (tool approvals, input requests, pause/resume) | ✅ | ✅ | ❌ | 0 |
| 9 | **Streaming** (tokens + intermediate events to clients) | ✅ | ✅ | ◐ SignalR in samples | 0 |
| 10 | **Observability** (OTel traces/metrics/logs, GenAI conventions, propagation across agents) | ◐ | ✅ | ◐ App Insights | 0 |
| 11 | **Deterministic testing** (in-memory runtime, replay/fake model clients) | ✅ | ✅ | ❌ | 0 |
| 12 | **Durability** (survive restarts mid-run, timers, resumable executions) | ◐ snapshots | ✅ checkpoints; durable ext. (entity snapshots — runs may re-execute) | ◐ state only | 1 |
| 13 | **Declarative definitions** (schema, validation, versioning) | ✅ components | ✅ YAML | ❌ | 1 |
| 14 | **Interop protocols** (A2A; OpenAI Responses / AG-UI for clients; expose as MCP) | ◐ own gRPC | ✅ | ❌ | 1 |
| 15 | **Safety & governance** (guardrail middleware, approval policy, egress allowlists, budgets, audit) | ◐ | ✅ | ❌ | 1 |
| 16 | **Hosting** (HTTP/gRPC endpoints, auth, config, health) | ◐ | ✅ | ◐ | 1 |
| 17 | **Code-execution sandbox** | ✅ | ✅ | ❌ | 1 |
| 18 | **Distributed runtime** (location transparency, elastic scale) | ◐ transport only | ❌ | ✅ Orleans | 2 |
| 19 | **Event sourcing** of agent state and interactions | ❌ | ❌ | ❌ | 2 |
| 20 | **In-cluster durable execution** for agent loops & workflows | ❌ | ◐ external DTS | ❌ | 2 |
| 21 | **Effectively-once messaging** (transactional outbox/inbox) | ❌ | ❌ | ❌ | 2 |
| 22 | **Autonomy primitives** (durable timers, schedules, goals, budgets, wake-ups) | ◐ Magentic loop | ◐ | ❌ | 2 |
| 23 | **Kubernetes-native** (operator/CRDs, autoscaling, identity, network policy) | ❌ | ❌ | ❌ | 2 |
| 24 | **Runtime registration** of generated agents/workflows with admission & versioned rollout | ◐ Studio | ❌ startup DI | ❌ | 2 |
| 25 | **Cross-language agents** via a language-neutral protocol | ◐ gRPC + proto | ◐ separate SDKs + A2A | ❌ | 2 (design now) |

**Deliberately *not* part of the minimum:** own model-provider SDKs (use M.E.AI providers), own vector-store abstraction (use `Microsoft.Extensions.VectorData`), a no-code studio, RL/benchmark labs, every orchestration variant, Python parity on day one.

---

## 7. Where Oagents can excel

1. **Agents as durable virtual actors.** Millions of long-lived, mostly idle agents (per customer, per case, per device, per session) that cost nothing while passivated and wake on events or timers — "digital-twin agents". Neither MAF nor AutoGen can do this.
2. **Event-sourced by default.** Every input, model call, tool call, decision and state change is a journal entry: audit, compliance, replay, time-travel debugging, projections, evaluation datasets — for free.
3. **Crash-proof autonomy in-cluster.** Agent loops and workflows as Orleans Durable Tasks: each LLM/tool step recorded once, durable sleeps, signals for approvals, cancellation, no external orchestrator to operate — closing exactly the gaps of MAF's Durable Task extension.
4. **Effectively-once choreography.** Transactional outbox/inbox makes event-driven multi-agent systems reliable, not just reactive.
5. **Kubernetes-native operations.** Agents, workflows, models, tool servers and policies as CRDs; KEDA scaling on agent-level signals; workload identity; network policy; GitOps.
6. **Runtime-generated agents, safely.** A coding agent can author definitions, validate them against schemas and policy, evaluate them in shadow mode, and roll them out as immutable versions — without redeploying the cluster.
