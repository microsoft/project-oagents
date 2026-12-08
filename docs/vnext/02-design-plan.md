# Oagents vNext — Design Plan

> **Status:** Draft v0.39 — for iteration together · **Date:** 2026-12-08 · v0.2 incorporated the MAF Durable Task extension and the landscape research; v0.3 recorded the first decisions (§15); v0.4 makes the marketing sample the canonical end-to-end sample (§14.1); v0.5 fixes event type names (D20) and adds real-model evaluation to testing (§12); v0.6 links the decision log to the ADRs (§15); v0.7 folds in spike S1: D14 confirmed (§15), the raw journal is internal and journaled types carry aliases (§4.5), tool idempotency keys (§5.1); v0.8 folds in spike S2: D4 and D15 accepted (§15), handler-failure containment, backpressure and the state of the NATS provider (§4.3), the journal tap's own stream (§4.5); v0.9 folds in spike S3: provisional fragments and an authoritative commit, native resume vs AG-UI attach, keep-alives on reads (§5.1, §16); v0.10 folds in spike S4: Kubernetes deployment validated, failure detection for frozen nodes, scaling on saturation rather than backlog, the OTLP metrics pipeline, Redis journals' memory, inbox deduplication records (§9, §10, §16); v0.11 folds in spike S5: declarative agents registered at runtime on one generic grain, content-addressed versions, sessions pinned to a copy, YAML 1.2 and a schema generated from the C# model (§4.1, §7, §8, §16); v0.12 folds in spike S6: D6 decided, CEL for every expression on Celly ([ADR-0006](adr/0006-expression-language.md)), expressions typed by schemas, bounded and deterministic, MAF's Power Fx translated on import (§4.3, §4.8, §7, §8, §15, §16); v0.13 folds in spike S7: MAF's durable extension scenarios on the turn engine, durable tools and long-running tools that park a turn while the agent answers other messages, one signal occurrence per approval or human task, closed at its deadline in a step that honours the decisions its API took, and one reply streaming per session at a time (§5.1, §5.2, §6.5, §16); v0.14 records the Phase 0 review: a go on D1, the performance baseline and the upstream issues (§14, §15, §16, §17); v0.15 records the identity rules and the envelope's formats that P1-01 implements (§4.1, §4.2); v0.16 records the agent grain that P1-02 implements: grain types, dispatch, turns and events in the journal (§4.1, §4.4, §4.5); v0.17 records the subscription registry and routing tables that P1-05 implements: kinds, tenancy, and propagation by long poll rather than broadcast channels (§3, §4.1, §4.3); v0.18 records the first part of P1-06: handler failures contained in place or by a restart, retry policies, dead letters and their redrive, the transport's defaults, and Oagents' first metrics (§4.3, §10); v0.19 records the second: events journaled once for all their receivers, identities checked where events are staged, and ordered topics with their gap timeout, bound and metrics (§4.3, §10); v0.20 records the first part of P1-03: event types and subscriptions declared with attributes, which a source generator registers for each assembly, and every process adds for the agents it finds (§4.2, §4.3, §4.4, §12); v0.21 records the second: analyzers that report, where code writes them, names that the runtime would refuse, agent classes that it couldn't host as written, and durable state that it doesn't see (§4.3, §4.4, §12); v0.22 records the first part of P1-12: the test cluster, which records journals and deliveries, injects faults and runs the agents' time on a fake clock; the replay chat client comes with the turn engine whose steps it replays (§2, §12); v0.23 records the second: the fake chat client, which answers from scripts, as a model does, and records the requests it gets (§12); v0.24 records the first part of P1-07: stream topics on Oagents' own NATS JetStream integration, published straight from clients and through agents' outboxes, dispatched to each subscriber once by the cluster's dispatchers, ingress from producers outside the cluster, and the quarantine (§3, §3.1, §4.3, §8, §15, §16); v0.25 records the second part: the journal tap, which has every event that an agent's turn commits, through its outbox, in structured JSON (§3.1, §4.5, §8, §15); v0.26 records the third: ephemeral topics on core NATS, which agents publish once their turns commit, without journaling them, and clients publish and watch, best effort (§3, §3.1, §4.3, §8, §15); v0.27 records P1-13: an Aspire hosting integration that runs a cluster's silos and clients with Redis and NATS, and a starter app, on Aspire 17 (§3, §9.5); v0.28 records the first part of P1-08: asks, which agents answer from their state between their events' turns, read-only and at most once, with deadlines and cancellation, and request types that the source generator registers (§4.4, §4.6, §10); v0.29 records the first part of P1-04: the event-type registry, whose schemas come from payloads' JSON contracts, schema ids that events carry as their `dataschema`, the schema compatibility check, which confirms D5, and journals that name no CLR type (§4.2, §4.5, §12, §15); v0.30 records its second part: upcasters, which an event type's next version declares and the runtime applies where it dispatches, request types' response schemas, and schema generator versions (§4.4, §4.5, §4.6); v0.31 records its third part: journals with work pending in every piece of state that Oagents journals, which each build recovers, its own, earlier builds' and a later release's, in both of Orleans' journal formats, snapshotted or not; versioned schemas of what Oagents journals, and state migrations, move to a fourth part (§4.5, §12); v0.32 records its fourth part: state versions, which agent classes migrate their state to as agents activate, and which an earlier release doesn't run; versioned schemas of agents' state move to a fifth part (§4.5); v0.33 records the fifth: the JSON Schemas of agents' state, Oagents' and applications', which the source generator records from agent classes and a test checks against their recorded revisions (§4.5); v0.34 records the first part of P1-09: agents' schedules, one-shot and cron, in time zones and across daylight saving time, journaled with the agent's state and chained by one wake-up per agent, whose occurrences the agent handles as events, and which it can cancel until it handles them (§4.7, §10); v0.35 records its second part: schedules that agent classes declare with `[Schedule]`, which the source generator registers, and every agent of the class keeps from its first activation, as the release that it runs declares them, and the analyzers that check them (§4.4, §4.7); v0.36 records the first part of P1-10: the expression engine, `Oagents.Expressions`, which compiles CEL against variables that JSON Schemas declare, on Celly behind `IExpressionEvaluator`, bounds evaluations' comprehensions by an iteration budget and a deadline, and passes cel-spec's conformance suite and spike S6's corpus in CI (§3.1, §4.8); v0.37 records its second part: policies, `AgentPolicy` rules in CEL on what agents and clients publish, send and ask, what agents receive and what processes subscribe, which fail closed, with tenant isolation among them, and interceptors that let each operation through, change it, drop it or deny it (§4.8); v0.38 records P1-11: Oagents' spans, whose trace context travels in events' `traceparent`, so a chain of events across agents is one trace, `oagents.events.published`, Orleans' meters and sources, Prometheus's names, and the semantic conventions pinned (§4.1, §10); v0.39 records P1-15: the chaos test, in which each of 165,000 deliveries between agents takes effect exactly once while kind's silos are rolled, drained, killed and frozen, nightly in CI (§12)
> **Inputs:** [`01-analysis.md`](01-analysis.md) (AutoGen, MAF, Orleans 10/Durable, landscape)
> **Companions:** [`03-implementation-plan.md`](03-implementation-plan.md) (backlog) · [`adr/`](adr/README.md) (architecture decision records)

---

## 1. Vision and positioning

**Oagents is a distributed, event-sourced runtime for autonomous AI agents and workflows. Agents are durable virtual actors on Orleans that react to events, journal everything they do, and run reliably at any scale on Kubernetes.**

| Compared to | Oagents' stance |
|---|---|
| **Microsoft Agent Framework** | Complementary. MAF is the agent *library* (in-process agents, workflows, hosting adapters). Oagents is the *distributed durable runtime*. Oagents builds on `Microsoft.Extensions.AI` (shared with MAF), can host MAF `AIAgent`s, can be called from MAF, interoperates via A2A, and imports MAF prompt-agent YAML. |
| **MAF Durable Task extension** | Same intent (durable agents and workflows), stronger semantics: per-step recorded turns (no repeated tool effects after a crash), cancellable runs, journal-native resumable streaming, event-sourced state, transactional agent messaging — and no external orchestration backend. Oagents adopts its good ideas (versioned state schemas with cross-language fixtures, explicit history ownership and retention) and uses its sample scenarios as acceptance tests. |
| **AutoGen** | Successor in spirit of the event-driven core (`AgentId`, topics, subscriptions, CloudEvents) — but with agents *as grains*, durable delivery, and event sourcing, which the AutoGen .NET gateway never reached. |
| **Dapr Agents** | Same goal (durable, distributed agents) without a sidecar: an in-process actor runtime, typed .NET APIs, event sourcing as a first-class concept (Dapr Agents is Python-only). |
| **kagent / Agent Substrate** | kagent 1.0 is a Kubernetes control plane (CRDs, A2A gateway) over Agent Substrate's sandboxed compute actors; it is thin on durable, event-sourced, stateful execution. Oagents is runtime *and* operator: integrate via A2A/MCP (and evaluate running as a kagent Harness), use Substrate/agent-sandbox for untrusted code, compete only on durable stateful agents. |
| **Temporal / Restate** | General durable execution. Oagents specializes it for agents: actor identity, conversation journals, recorded LLM/tool steps, approvals — inside the Orleans cluster, nothing extra to operate. |

**Non-goals for v1:** our own model-provider SDKs, vector database abstractions, a no-code studio, a Python runtime, replacing MAF.

---

## 2. Design principles

1. **Event-first.** Every input, output, decision, model call, tool call and state change is an event with a standard envelope.
2. **Durable by default.** Agent state is journaled; event handling is effectively-once; timers survive restarts; there is no memory-only path in production mode.
3. **Virtual actors.** One agent instance = one grain identity: single-threaded turns, location transparency, activate on demand, passivate when idle.
4. **Small core, strict layering.** The runtime has no LLM dependency; AI, workflows, declarative and platform layers sit on top.
5. **Standards over bespoke.** `Microsoft.Extensions.AI` for models/tools, OpenTelemetry for telemetry, CloudEvents for the envelope, JSON Schema for contracts, A2A/MCP for interop, Kubernetes APIs for deployment and policy.
6. **Declarative ≡ code.** Anything common in C# is expressible in YAML. Definitions are data: registered at runtime, versioned immutably, admitted by policy.
7. **Language-neutral contracts from day one** — even though only .NET is implemented now.
8. **Secure by default.** Least-privilege tools, approval gates, egress allowlists, identity on every call, no prompt content in telemetry by default, no code loading from definitions.
9. **Observable by default.** OTel GenAI conventions + Orleans metrics; Prometheus/Grafana dashboards and alerts ship with the product.
10. **Deterministic testability.** In-process test cluster, replay model clients, journal assertions, controllable time.

---

## 3. Architecture overview

```text
 Clients: apps · UIs (SSE / AG-UI) · other agents (A2A) · coding agents (MCP) · event sources (NATS/Kafka/webhooks)
                                   │  Gateway API (TLS, OIDC)
 ┌─────────────────────────────────▼──────────────────────────────────────────────────────────┐
 │ Oagents.Gateway      HTTP/SSE/gRPC API · A2A server · OpenAI Responses · MCP server · authn │
 ├─────────────────────────────────────────────────────────────────────────────────────────────┤
 │ Oagents.Declarative  schemas · definition registry · validation · admission · rollout       │
 ├─────────────────────────────────────────────────────────────────────────────────────────────┤
 │ Oagents.Workflows    durable workflows · pattern library · autonomy loop · human tasks      │
 ├─────────────────────────────────────────────────────────────────────────────────────────────┤
 │ Oagents.AI           ChatAgent · turn engine · tools/MCP · memory · streaming · approvals   │
 ├─────────────────────────────────────────────────────────────────────────────────────────────┤
 │ Oagents.Runtime      AgentId · envelope · topics/routing · journaled state · durable        │
 │                      messaging · RPC · schedules · interceptors/policy · telemetry          │
 ├─────────────────────────────────────────────────────────────────────────────────────────────┤
 │ Orleans 10.x + Microsoft.Orleans.Durable (journaling · inbox/outbox · jobs · durable tasks) │
 │ streams (NATS JetStream / Kafka / Event Hubs) · clustering · placement · reminders          │
 └─────────────────────────────────────────────────────────────────────────────────────────────┘
 Kubernetes: Oagents operator + CRDs · Helm · KEDA · NetworkPolicy · workload identity · egress gateway
 Telemetry:  OTel SDK → OTel Collector → Prometheus (metrics) · Tempo (traces) · Loki (logs) → Grafana
```

### 3.1 Proposed packages

| Package | Contents | Depends on |
|---|---|---|
| `Oagents.Abstractions` | `AgentId`, `TopicId`, `AgentEvent` envelope, handler interfaces, client API (`IAgentClient`) — **no Orleans dependency** | — |
| `Oagents.Runtime` | Agent base grain, routing, subscription registry, durable messaging transport, journaled state helpers, schedules, interceptors, telemetry, source generator | Orleans, Orleans.Durable |
| `Oagents.Expressions` | CEL for conditions, approval rules, policies, filters and mappings ([ADR-0006](adr/0006-expression-language.md)): `IExpressionEvaluator`, with variables typed by their JSON Schemas, and each evaluation's comprehensions bounded by an iteration budget and a deadline ([guide](expressions.md)) | Celly |
| `Oagents.Streams.Nats` | Stream topics on NATS JetStream: publishers, the dispatch consumer, ingress from producers outside the cluster, the quarantine; the journal tap; and ephemeral topics on core NATS ([guide](streams.md)) | Runtime, NATS.Net |
| `Oagents.AI` | `ChatAgent`, turn engine, tools (functions, MCP, agent-as-tool), history policies, context providers, approvals, budgets, streaming | M.E.AI, MCP C# SDK |
| `Oagents.Workflows` | Durable workflow engine (code + graph), pattern library, human tasks, autonomous agent loop | Runtime, AI |
| `Oagents.Declarative` | Resource models + JSON Schemas, registry, validators, admission, rollout, `DeclarativeAgent`, workflow interpreter, MAF YAML import | Workflows |
| `Oagents.Gateway` (`Hosting.AspNetCore`) | REST/SSE/gRPC API, A2A server/client, OpenAI Responses, AG-UI, Oagents MCP server | ASP.NET Core |
| `Oagents.AgentFramework` | Bidirectional MAF bridge (host MAF `AIAgent`s; expose Oagents agents as `AIAgent`) | MAF |
| `Oagents.Testing` | Test cluster: journal and delivery assertions, faults, fake time; fake and replay chat clients | Orleans TestingHost |
| `Oagents.Aspire.Hosting` | AppHost integration for local dev: a cluster's silos and clients, with their membership, journals and NATS ([guide](aspire.md)) | Aspire's Orleans integration |
| `Oagents.Operator` + `deploy/helm` | CRDs, operator, webhooks, Helm chart, dashboards, alerts | K8s |
| `oagents` CLI | `validate`, `diff`, `register`, `rollout`, `replay`, `eval` | Abstractions |

### 3.2 Orleans primitives → Oagents usage

| Orleans primitive | Used for |
|---|---|
| Virtual actors (grains), single activation, turn-based concurrency | Agent instances, workflow runs, registries — no locks, location transparency |
| Grain identity (`GrainId`) | `AgentId(type,key)` mapping; per-session/per-entity/per-tenant scoping |
| Placement (resource-optimized default, silo-metadata filters, role-based), activation rebalancer (experimental), memory-based shedding (opt-in) | Spreading agents across pools (general/GPU/high-mem); rebalancing and shedding as backstops behind KEDA |
| Stateless worker grains | Tool executors, read models, routing caches |
| Journaling (`IDurableStateManager`, `IDurableLog<T>` with drafts) | Event-sourced agent state, conversations, resumable token streaming |
| Durable Messaging (`IInbox`/`IOutbox`) | Effectively-once pub/sub and commands between agents; backpressure; scheduled events |
| Durable Tasks (`DurableTask<T>`, `DurableSignal<T>`, delays, combinators) | Crash-proof agent turns, workflows, approvals, sagas |
| `Orleans.Durable.Http` | Long-running HTTP tools with idempotency keys; webhooks/callbacks that resume durable executions |
| Durable Jobs, reminders | One-time wake-ups, cron-like schedules, deadlines |
| Streams (NATS JetStream, Event Hubs, Kinesis, Redis Streams, …) | High-volume/external topics, journal tap; NATS JetStream through Oagents' own integration over NATS.Net, not Orleans' alpha provider (P1-07). Best-effort UI notifications go on core NATS instead (`ephemeral` topics): broadcast channels reach grains only, one activation per channel, never clients (P1-05) |
| Grain call filters | Policy enforcement, authz, budgets, telemetry |
| Grain interface versioning, rolling upgrades | Zero-downtime deployments on Kubernetes |
| Downward-API silo configuration, Orleans TLS, OTel meters + ActivitySources (`AddActivityPropagation`) | Silos on Kubernetes (no K8s API access needed), silo-to-silo mTLS, metrics and traces |
| Transactions (selective) | Rare cross-agent ACID needs (e.g., shared budget ledgers) |

---

## 4. Core runtime (`Oagents.Runtime`)

### 4.1 Identity

- `AgentId(Type, Key)`: `Type` is a portable name, versionless: a DNS subdomain of at most 63 characters (`translator`, `marketing.writer`), so it can name a Kubernetes resource and fit a label value; `Key` is a string, optionally hierarchical (`tenant-a/session-42`), of at most 1,024 characters with no control characters, and neither `.` nor `..`, which URI paths remove. An id's string form is `{type}/{key}`, split at the first `/`.
- Same mechanism, four usage conventions:
  - **Session agents** — key = conversation/session id (today's Oagents pattern).
  - **Entity agents** — key = business entity id (customer, claim, device); long-lived "digital twins", passivated when idle, woken by events and timers. *The killer use case for Orleans.*
  - **Service agents** — key = `default`; singletons (prefer sharded keys for hot paths).
  - **Task agents** — key = task/run id; ephemeral workers.
- Mapping to Orleans: code-defined agents use their own grain type (`[Agent("billing")]` names it `oagents.agent.billing`), keyed by the agent's key; declarative agents share one generic grain type, `oagents.declarative-agent`, keyed `{type}/{key}` (Orleans maps grain types to classes when silos start). Orleans registers only grain classes that implement a grain interface, so `Agent` implements a marker, `IAgentGrain`: agents receive events through Orleans' messaging extension, not through an interface of their own (P1-02). An `IAgentIdResolver` hides the difference, so a type name is either code-defined or declarative, never both. Orleans' metrics, labeled by grain type, see one type for every declarative agent, so Oagents' metrics carry the agent type (spike S5).
- Tenancy: the tenant is part of the key scope *and* the envelope; routing never crosses tenants, and a policy, `AgentPolicy.TenantIsolation`, keeps direct sends, asks and what agents receive within them (P1-10, [policies](policies.md#keeping-tenants-apart)). An event of a tenant that is routed by its subject reaches the agent keyed `{tenant}/{subject}`, each part escaping `/` and `%` (as `%2F` and `%25`), so tenants that use the same subjects never share an agent, and no subject passes for another tenant's; a subscription can be scoped to one tenant, and a fixed subscription's one agent receives one tenant's events, or only those without a tenant (P1-05). Spans carry the tenant, `oagents.tenant.id` (P1-11).

### 4.2 Event envelope (CloudEvents 1.0 compatible)

| Attribute | Meaning |
|---|---|
| `id` | Unique message id — the deduplication key for inboxes |
| `type` | Event/topic type, reverse-DNS and versioned (D20): `com.contoso.claims.submitted.v1` |
| `source` | Producer URI-reference: `oagents://{cluster}/{agentType}/{key}`, the key escaped as one path segment (`/` becomes `%2F`), or an external system's |
| `subject` | Topic source / scope key (maps to the subscriber's agent key) |
| `time`, `datacontenttype`, `dataschema` | Standard; `dataschema` = schema id from the event-type registry |
| `data` | Payload (JSON by default; protobuf optional) |
| Extensions | `traceparent`/`tracestate` (W3C), `correlationid`, `causationid`, `tenantid`, `sessionid`, `actor` (principal on whose behalf), `deliverat` |

- **Type names (D20):** the reverse-DNS name of the organization that defines the event (as CloudEvents recommends), a dot-separated name ending in a past-tense verb, and the major version: `com.contoso.claims.submitted.v1`. Oagents' own events use `io.oagents.*` (`io.oagents.budget.exhausted.v1`). A compatible payload change keeps the type; a breaking change gets the next major version, published alongside the old one for a transition period. Journals store type names, so the convention is fixed before anything is journaled.
- **Formats:** `Oagents.Abstractions` reads and writes CloudEvents' structured JSON (`application/cloudevents+json`) and protobuf (`application/cloudevents+protobuf`) formats with no dependencies, and its tests check both against the CNCF SDK for .NET, in both directions. The envelope keeps `source` and `dataschema` as the strings it was given, since `System.Uri` changes some (it unescapes `%41` to `A`, and on Unix reads `/a` as a file URI). A payload without a content type is binary. Each format writes only what it reads back: the JSON writer rejects a JSON payload that isn't UTF-8 JSON, or that nests too deep for the 64 levels JSON readers read by default. JSON keeps the string, boolean and integer extensions' types; other extensions (URIs, timestamps, bytes) come back as strings, which protobuf keeps typed. `TopicId` requires D20 type names, but an envelope's `type` can be any CloudEvents type, so events from other systems keep theirs. The envelope neither reads the clock nor makes ids: the runtime supplies `id` and `time`, so durable code replays the same events (P1-01).
- Typed C# payloads are records annotated with `[EventType("com.contoso.claims.submitted.v1")]`, whose JSON contracts come from a source-generated `JsonSerializerContext` that lists them (§4.4, P1-03). Each event type's JSON Schema is generated from its contract (`JsonSchemaExporter`), so that it follows the contract's naming policy, number handling, nullability and converters, with what the exporter leaves out of what the contract writes (properties it doesn't declare, properties it leaves out when null, number types' ranges), and the event-type registry, `IEventTypes`, has it in every silo and client (P1-04, [guide](event-types.md)). A schema's id, `urn:oagents:schema:` and 16 hexadecimal digits of the SHA-256 of the schema's RFC 8785 form without its `$id`, names its content, so every process, and a tool in any language, computes the same one; every event that the runtime creates from a payload carries it as its `dataschema`, which costs 53 bytes in protobuf. Declarative agents work on JSON validated against those schemas.
- Payloads above a threshold are offloaded to blob storage with a reference in the envelope (claim-check pattern).

### 4.3 Topics, subscriptions and delivery

- `TopicId(Type, Source)`. `Publish(event, topic)` → subscriptions match → target `AgentId`s.
- Subscription kinds (v1): **type** (`topicType → agentType`, key = topic source), **prefix** (`prefix* → agentType`, where the prefix is whole segments ending with a dot, such as `com.contoso.marketing.`), **fixed** (`topicType → AgentId`, fan-in to one instance). Type and prefix subscriptions key their agents by the event's subject, so they don't match an event without one, or one whose subject and tenant make no valid key, which reaches fixed subscriptions only: a subscription added at run time never makes publishing fail. Content filters (CEL on envelope attributes, [ADR-0006](adr/0006-expression-language.md)) later.
- Declared by attributes (code: `[Subscribe]` on an agent class or one of its handlers, which the source generator declares as `OagentsOptions.Subscribe` does, §4.4), YAML (declarative), or API (dynamic, e.g., a workflow run listening temporarily).
- **Routing without a hot spot:** a journaled `SubscriptionRegistry` grain is the source of truth for subscriptions made at run time; subscriptions declared in code stay in each process's configuration. Every silo and client holds an immutable, versioned routing table of both, so publish-time routing is local and calls no grain. Each process keeps a long poll waiting at the registry, which answers it with the next version the moment it changes (P1-05): broadcast channels deliver to grains, one activation per channel rather than one per silo, and not to clients at all. The process that subscribes routes with its subscription when the call returns; the others within moments (1 ms at the median, 4 ms at most, in an in-process cluster of three silos and a client). Events published meanwhile, and events already on their way, follow the table in effect where they were published. A poll waits two seconds at most, since Orleans deactivates the registry only once the polls waiting at it end: when the registry's silo stops, the polls hold the registry for a poll at most (2.0–2.1 s in tests), and the calls made meanwhile wait for it, then go to its next activation on another silo. A journal write that fails ends the polls at once, and the registry's next activation recovers without the change.
- **Transports, chosen per topic:**

| Transport | Semantics | Use for |
|---|---|---|
| `durable` *(default)* | Publisher's outbox → each subscriber's inbox; at-least-once + dedup ⇒ effectively-once per subscriber; atomic with the publisher's state | Agent-to-agent choreography, commands, anything that must not be lost |
| `stream` | A persistent stream of the cluster's, which systems outside it publish to and read; at-least-once from the stream, deduplicated by the dispatchers' inboxes, then effectively-once to each subscriber, unordered. **NATS JetStream** is the Kubernetes-native backbone (CNCF, KEDA scaler), through Oagents' own integration over NATS.Net (P1-07; spike S2 found the alpha Orleans provider unfit: a rejected publish is silently lost, default settings stall, crash recovery waits for AckWait, no dead letters, no replay); Event Hubs / Kinesis (stable, rewindable) on cloud later; Kafka needs a provider (not built in) | High volume, ingress from external systems, consumers outside the cluster |
| `ephemeral` | Core NATS subjects, which keep nothing; best effort: an agent's events go once its turn commits, unjournaled, to whoever watches then and in one attempt to each subscriber's inbox | UI notifications, progress, telemetry-like signals; watchers and producers in any language |

- **Stream topics** (P1-07, [guide](streams.md)): `OagentsOptions.AddStreamTopic` makes an event type a stream topic, which can't also be ordered, and silos and clients add the transport, `AddNatsStreams` from `Oagents.Streams.Nats`.
  - **The stream:** each cluster has a JetStream stream, `oagents_{cluster}`, with Limits retention (7 days by default) so that readers outside the cluster can read it too; each event type has its subject, `oagents.{cluster}.events.{type}`, where the cluster name's dots become underscores. Events are in CloudEvents' protobuf format, each with a digest of its source and id as its `Nats-Msg-Id`, so the stream keeps an event published again within its duplicate window (2 minutes) once.
  - **Publishing:** a client's publish returns once the stream has the event, and fails if the stream refuses it. An agent's publish commits with its turn, as any event it sends: its outbox hands the event to one of 32 stream publishers, grains chosen by the event's identity, which answer once the stream has it, and the outbox hands it over again until then, dead-lettering it as undelivered once it gives up (6 hours). So a refusal can't fail the committed turn: it shows in the agent's dead letters.
  - **Delivery:** every silo pulls from the stream's one durable consumer, `dispatch`, which shares the events among them, and hands each event to one of 32 dispatchers, agents of the runtime's chosen by the event's identity, acknowledging it once the dispatcher's inbox has it. A dispatcher's turn resolves the topic's subscribers from its silo's routing table, once the silo has the registry's, and sends each the event as it is, through its outbox: each subscriber gets it once, a slow or failing subscriber holds nothing up in the stream, and an event that a silo took and didn't hand over comes again after `AckWait` (30 seconds), which the dispatcher's inbox recognizes. A silo stamps each hand-over with its own time, since an event's time in the stream can be older than an inbox admits, after an outage. A full inbox turns the event back for the stream to deliver again, after 1 to 30 seconds. With two silos, a silo killed mid-burst lost no event, and each of 400 deliveries was handled once.
  - **Ingress and the quarantine:** producers outside the cluster, in any language, publish CloudEvents in structured JSON, the default, or protobuf, to the type's subject. What the cluster can't take goes, as it was, with its reason and subject, to the quarantine stream, `oagents_{cluster}__quarantine`, under `unreadable`, `refused` or `dead-lettered`, and the stream goes on: messages that aren't events that Oagents reads, events on another type's subject, ordered topics' events, which only agents publish, and events that no inbox admits. Since an event that the stream delivers again holds a place among the consumer's pending events until it's acknowledged, a message that can't be dispatched never comes again for good: the copy keeps the message's headers but NATS's own, which NATS would act on again, and those that NATS.Net won't write, with a one-line reason; a message whose headers NATS.Net can't parse is set aside with the data that the stream has; and one that JetStream refuses for good, as too large, is kept bare, with its reason alone, or else terminated, which NATS announces in an advisory, and the stream keeps it. Other refusals, as of a busy stream (429) or an account out of storage, pass.
  - **Provisioning:** silos create the streams and the consumer when they're missing, as a client that publishes first creates the streams; they never change ones that exist, so NACK can own them, with `Provision` off, when a silo dispatches only once the quarantine exists too.
  - **Bounds:** the stream's `MaxAge` bounds an outage, and the inboxes' deduplication window, 7 hours, how late a repeat is recognized: an event that a silo handed over without acknowledging it, just before every silo stayed down longer than that, can reach its subscribers twice. Binary-mode CloudEvents (`ce-` headers) aren't read yet.
- **Ephemeral topics** (P1-07, part 3, [guide](streams.md#ephemeral-topics)): `OagentsOptions.AddEphemeralTopic` makes an event type an ephemeral topic, which can't also be ordered or a stream topic, and silos and clients add the transport, `AddNatsEphemeralTopics`. Core NATS rather than a path within Orleans: it reaches clients, such as the gateway, and any language, and does the fan-out; broadcast channels reach grains only, and an Orleans hub with client observers would be a hot spot that no other language reaches. So ephemeral topics need NATS, as stream topics do.
  - **Publishing:** an agent's event of an ephemeral topic is written, in the format it goes in, where its handler stages it, and isn't journaled. A state of the agent's journal that journals nothing holds it until the journal write that commits the turn, which captures every state, and releases it once the write is durable (Orleans.Durable's `IStateMachine.OnWriteCompleted`): so a turn that fails, or whose write fails, publishes nothing. The silo's publisher sends the events in order, from a queue of 10,000 events and 64 MiB at most, and drops what doesn't fit, so NATS being away or slow never holds a turn up. A client's publish returns once NATS.Net has taken the event. A handler's events show when it returns, so a model's reply streams through drafts (§5.1), not through an ephemeral topic.
  - **Format:** each event type's subject, `oagents.{cluster}.ephemeral.{type}`, in CloudEvents' structured JSON format, or protobuf for an event that JSON can't write, or that's too large as JSON. A type prefix is a subject wildcard.
  - **Delivery:** the silos share the subjects in a queue group, which each joins once it routes with the registry's subscriptions; the silo that gets an event makes one attempt to deliver it to each subscriber's inbox. An accepted event is handled as any event, retries included, and journaled by the subscriber; nothing tries again otherwise. Only the events of topics that the silo declares ephemeral are taken.
  - **Watching:** `IAgentClient.WatchAsync` watches an ephemeral topic, or the ones that a prefix begins, from when NATS has the subscription; a slow watch loses events, which NATS.Net drops. A watch sees every tenant's events: the subjects are the cluster's private bus, and the gateway passes on only the caller's tenant's.
  - **Metrics:** `oagents.ephemeral.published`, and `oagents.ephemeral.dropped` by stage (`publish`, `dispatch`, `watch`) and reason.
- **Ordering:** Orleans durable messaging does not guarantee order: in spike S2, 80–96 % of burst deliveries arrived out of order, and every retry reorders. Default = unordered (handlers must be order-tolerant). An event type can be ordered (`AddOrderedTopic`, later `ordered: true` in YAML), which S2 validated at about half the burst throughput and a ~1 s stall of the pair per retry ([ADR-0015](adr/0015-topic-ordering.md)). P1-06 builds it:
  - **Numbering:** an agent numbers the events of ordered topics that it sends another agent in one sequence per receiver, carried with its id in two headers. Events from clients, events an agent sends itself, and events with `DeliverAt` aren't ordered.
  - **The reorder buffer:** the receiver hands each sender's numbered events to its handlers in order, one at a time, retries included. An inbox sink holds an event that arrives early, journaling it once; once the agent is done with the one before, handled or dead-lettered, it sends itself the event it held, which the inbox takes like any other, so containment applies to each.
  - **Gaps:** a missing event is awaited for the `OrderingPolicy`'s gap timeout, 5 minutes by default, a few of the outbox's longest retry intervals (64 s), from when the agent first held a later one; the timer is a message the agent sends itself, so it survives restarts. Then the agent gives up: it records the missing numbers as a `Missing` dead letter, and goes on with the events it holds. If the event arrives after all, it's dead-lettered as late, and redriving it handles it out of order.
  - **A bound:** an agent holds 1,000 early events at most by default, and the first early event of each gap; beyond that, the sink turns early events away, as a full inbox does, for their senders to retry. The next event always gets through.
  - **Cost:** an event that arrives in order costs nothing more. One that arrives early is journaled twice, in the buffer and in the inbox once released, and the first early event of a gap three times, since only the dispatcher can start the gap's timer.
- **An event's identity is checked where it's staged:** an event's source and id identify it. Since the runtime knows which events an agent sent that aren't delivered yet, a different event with the identity of one of them is refused where the handler stages it, which can catch the refusal; if it doesn't, the handled event is dead-lettered at once, since retrying can't help. An event the agent sends itself is checked as its turn commits, by the agent's own inbox, which restarts the agent and retries the event (P1-06).
- **Handler failures are contained:** an exception that reaches the inbox fails the activation and dead-letters every message due with it (S2). So the dispatcher catches it, and, when the handler changed no state (`AgentState`'s values and collections count each change, even one that throws partway, and the turn holds its events), completes the delivery and in the same journal write sends the agent a delayed copy that counts the attempt. A `RetryPolicy`, set per agent type or handler, says how many attempts and how long between them: at least a second, doubling, with up to a quarter more at random (by default 10 attempts over about 8.5 minutes). After the last attempt the dispatcher dead-letters that message alone, and a `PermanentFailureException` at once; the agent handles its other events meanwhile (P1-06).
- **A change before a failure is rolled back by a restart:** a change is in the journal's next write whatever happens to the handler that made it, and only restarting the agent discards it. So when a handler changed state before it threw, or its turn failed to commit, the dispatcher lets that one exception through, and contains the failure when the inbox runs the delivery again, without handling the event again. The restart costs a recovery from the journal, and Orleans fails the calls that reach the agent meanwhile, so the client retries a delivery a few times, with the same message. A change made before an await can still be committed by a delivery's journal write while the handler waits, so the commit rule stands: fallible work first, then state changes and events. And the runtime sees only `AgentState`'s changes: durable state that an agent takes from its services commits even when its handler throws, which an analyzer reports (OAG0016, P1-03). Nor does it see a change made in place to an object that the state holds, which the next snapshot writes, so state changes by setting or replacing what it holds. Since its values count their changes, an agent watches them through `AgentState.WatchAsync`, which Orleans' own watch doesn't take.
- **A value the journal can't write fails where it's set:** the journal writes a value only when it commits, unlike a collection, which writes each change as it's made. A value it can't write, such as a NaN in JSON, would fail the batch's write, outside any handler, and the inbox would run the batch again until it gave up on every event in it (S2). So setting a value writes it first, with the journal's own codec, to a buffer that's then dropped: the set throws in its handler before it changes anything, and the failure is contained like any other.
- **Backpressure:** inbox `MaxCapacity` → `Backpressured` → sender retries with exponential backoff, never sooner than ~1 s. Under overload this collapses throughput (S2: 19 instead of 171 deliveries/s), so backpressure is an alarm, not flow control: inboxes hold 10,000 events rather than Orleans' 1,000, and backpressure retries alert, the outboxes' through Orleans' `backpressured` deliveries and the clients' through `oagents.client.backpressure_retries` (P1-06). Inbox depth and event age alert too; spike S4 found inbox depth a poor scaling signal (P5-03).
- **Deduplication window:** an inbox keeps a record of each event it handled, to recognize a repeated delivery, for one to two `DeduplicationWindow`s, and every snapshot writes them all again: 121 bytes each (P1-06). Oagents sets the window an hour above `OutboxRetryTimeout`, which it must exceed: 7 hours rather than Orleans' 7 days, so an agent that handles 10 events a second keeps 30–61 MB of them, rather than 0.7–1.5 GB.
- **Fan-out cost:** each subscriber's inbox journals its copy, and the publisher journals the event once, through an outbox message source that owns every event an agent sends another agent, with a reference for each subscriber: about half a kilobyte, most of it Orleans' outbox entry and its retirement (P1-06). With ten subscribers, the publisher journals 5.7 KB per event for 256-byte data, where a copy for each would cost about what the subscribers' inboxes journal, 10 KB, and 10.7 KB rather than about 60 KB for 4 KB of data; with one, 1.1 and 6.1 KB. So small events at ten subscribers cost 15.7 KB in all, as in spike S2 (16 KB), and large fan-outs cost far less. A `stream` topic's event is journaled by its publisher's outbox as for one receiver, and by its dispatcher, in its inbox and once in its outbox for all the subscribers, whose inboxes journal their copies as before.
- **Dead letters:** each agent keeps, in its journal, the events it couldn't handle, those it couldn't deliver, and the numbers of ordered events that never reached it (30 days and 1,000 of each by default). `IDeadLetters` lists, redrives and discards them, and `oagents.events.handled` counts them as they come, with the outcome `dead_lettered` and a reason, for Grafana to alert on, as `oagents.ordered.gaps` counts the gaps that timed out (P1-06). Redriving an unhandled event hands it to the agent again from its first attempt, out of any ordered sequence; an undelivered one is sent again as the same message, unnumbered, so a receiver that got an earlier attempt handles it once. Missing events can't be redriven: their sender's undelivered dead letters can have them. DevUI shows them later (P4-09).

### 4.4 Programming model (illustrative sketch — final shape decided in Phase 0/1 ADRs)

```csharp
[EventType("com.contoso.orders.created.v1")]   // its JSON contract: the JsonSerializerContext that lists it
public sealed record OrderCreated(string OrderId, decimal Total);

[Agent("billing")]
public sealed class BillingAgent(AgentContext ctx) : Agent(ctx),
    IHandle<OrderCreated>,                     // event (pub/sub), effectively-once
    IHandleRequest<GetBalance, Balance>        // request/response
{
    private readonly IDurableValue<BillingState> _state = ctx.State.GetOrAddValue<BillingState>("billing");

    [Subscribe]                                  // the payload's topic type → billing; key = topic source
    public async ValueTask HandleAsync(OrderCreated evt, EventContext ec)
    {
        var invoice = await _invoicing.CreateAsync(evt, ec.CancellationToken);  // fallible async work first
        _state.Value = _state.Value.Add(invoice);                               // then stage state…
        ec.Publish(new InvoiceIssued(invoice.Id, evt.OrderId));                 // …and outgoing events
    }                                                                           // → one atomic journal write

    public ValueTask<Balance> HandleAsync(GetBalance q, AgentRequestContext rc) => new(_state.Value.Balance);
}
```

- **Dispatch:** a payload type registered with its event type name knows its CLR type, so the runtime finds a handler with a type check (`agent is IHandle<T>`), and falls back to `IHandle<AgentEvent>`, which takes any event as its envelope; an event with neither is dead-lettered. No reflection, AOT-friendly (P1-02). Dispatch stays this type check: generated dispatch tables wait for a benchmark that asks for them.
- **Registrations from attributes:** an incremental source generator, which ships in the runtime's package, registers what each assembly declares with attributes, in a class that `[assembly: OagentsRegistrations]` names (P1-03):
  - the payload types with `[EventType]` that the assembly declares, and those its agents handle from other assemblies, each with its JSON contract: the JSON context of the payload's own assembly that lists it, which the registering assembly must be able to use, so that every assembly, in every process, reads and writes its events alike; `[EventType(…, JsonContext = …)]` names one when several do;
  - its agents' `[Subscribe]`s, as subscriptions declared in code: on an agent class, an event type or a prefix, or with a `Key` one agent; on a handler, its payload's event type;
  - its agent classes' `[Schedule]`s, as schedules declared in code (`OagentsOptions.AddSchedule`), which every agent of the class keeps (§4.7, P1-09);
  - the request types that its agents answer (`IHandleRequest<TRequest, TResponse>`), each with its response's JSON contract: the context of the response's own assembly that lists it, or else of the request's, for a response of the framework's such as `string` or a list; of several, the one that the request's `[EventType(…, JsonContext = …)]` names, or the one that lists the request too. And the requests that they answer while they handle an event, whose handlers have `[Interleave]` (P1-08);
  - the upcasters that lead to the payloads its agents handle: each next version's payload that implements `IUpcastFrom<TPrevious, TSelf>`, down the chain to the first version, with each earlier version's event type and its contract from its own assembly (P1-04).

  Silos and clients add the registrations of every assembly whose agent classes Orleans finds in its type manifest, so a client that references the agents routes with their subscriptions; `OagentsOptions.AddAssembly` adds those of another, such as one with event types and no agents. Every assembly that references the runtime has registrations, even empty, so the runtime refuses an assembly of agents that the generator didn't build, whose attributes would otherwise be lost. The registrations come after the configuration in code, and a payload type registered again keeps its first contract, so one registered in code (`AddEventType`, `Subscribe`) keeps its own. The generator reports what it can't register where it's declared, as compiler diagnostics that `#pragma` and `.editorconfig` configure ([diagnostics](diagnostics.md), OAG0001–OAG0007, for request types OAG0017, OAG0018 and OAG0020, for upcasters OAG0021 and OAG0022, and for schedules OAG0025 and OAG0026). Its analyzers report what the runtime would refuse, or not see, where code writes it: event type names, prefixes and agent types that break their conventions, in attributes and as constant arguments of Oagents' APIs (OAG0008–OAG0011); agent classes without their agent type, or with methods that look like handlers but handle nothing (OAG0012–OAG0014); subscriptions to events that an agent can't handle (OAG0015); durable state that an agent takes from its services (OAG0016); `[Interleave]`s that interleave nothing (OAG0019); and schedules' names and cron expressions that the runtime refuses, and agent classes that declare schedules whose occurrences they don't handle (OAG0027–OAG0029).
- **Turn semantics:** one message at a time per agent instance (non-reentrant by default); read-only queries can opt into interleaving. Orleans' inbox runs handlers one at a time, but outside its request scheduling, so a request could run while a handler awaits: a gate that the inbox's turns take too makes requests wait for the agent's turn, unless the agent type interleaves their type (§4.6, P1-08).
- **Handler commit rule** (from Orleans messaging): do async/fallible work with local values, then stage state + outgoing events synchronously; inbox completion, state and outbox commit in one journal write.
- **Staging:** staged events wait in the turn, and go to the outbox when the handler returns: the outbox writes into the activation's journal buffer, which a delivery interleaving with an awaiting handler persists, so an event staged before an await would otherwise commit even if the handler then threw. What the turn alone can check throws where the handler stages the event: an agent sending itself the event it's handling (an agent gets an event once, so a copy to handle later needs an id of its own), and two different events with one identity. An event the runtime puts in an envelope, from a payload, records its cause and carries over the correlation, tenant, session, actor and trace; an event passed in its envelope is staged as it is, so staging it again delivers it once (P1-02).

### 4.5 State and journaling

- Every agent gets an `IDurableStateManager`. Built-in components: `conversation` (`IDurableLog<ChatMessage>` for AI agents), user state (`IDurableValue<T>`, dictionaries, queues), inbox/outbox, durable task state.
- The journal is the complete causal record of an agent: inputs (inbox records), outputs (outbox), state mutations, recorded model and tool results.
- **Journal tap (optional):** committed domain/audit events are exported as CloudEvents to an external log (NATS JetStream / Event Hubs / Kafka) — for analytics, compliance archives, search, projections and non-.NET consumers. No dual writes: export is driven by the outbox. On NATS the tap publishes through NATS.Net to a stream of its own with Limits retention, which readers can replay; the Orleans provider's WorkQueue stream admits no other consumers (spike S2). P1-07 builds it ([guide](streams.md#the-journal-tap)), with `AddNatsJournalTap` in every silo:
  - **What it has:** every event that an agent's turn commits: those it publishes, on any topic, stream topics included, and those it sends, itself included. The turn hands each to one of 32 tap publishers, grains chosen by the event's identity, through its outbox, in the journal write that commits the turn, so a turn that fails taps nothing. Not the copies that a stream's dispatcher sends a topic's subscribers, nor clients' events, which no journal commits before they reach inboxes: durable ingress would add them.
  - **Format:** the stream `oagents_{cluster}__tap` (Limits retention, 30 days), a subject per event type, `oagents.{cluster}.tap.{type}`, and structured JSON, which any language reads; an event that JSON can't write, or that's too large as JSON, goes as the protobuf its turn committed, and one too large for NATS even so goes without its data, which a header says. A type that a subject can't hold goes on `tap._`.
  - **Guarantees:** at least once, with the stream's message id, and unordered. The outbox catches up on an outage of up to 6 hours, then dead-letters what it couldn't hand over, which redriving taps, within the agent's 1,000 dead letters. While NATS is away, a publish fails at once, and one that NATS doesn't answer fails after `PublishTimeout` (10 seconds), so retries hold nothing meanwhile: the stream's publishes too. The tap is one more receiver, so an event's identity stays in use until the tap has it: while NATS is away, an agent that reuses an identity for another event has it refused.
- Snapshots and compaction via journal thresholds; conversation trimming with summaries.
- **Schema evolution:** a payload's change keeps its event type only if it's compatible both ways with every revision of its schema recorded before: the new readers read the old events, and the old readers the new events, as both happen during a rollout and while old events wait in inboxes, streams and dead letters. A test checks it, `EventTypeSchemas.Verify`, against the revisions that the source tree records, and records new ones when told to; what schemas can't show, such as a renamed optional property, it can't see (P1-04, [guide](event-types.md#the-compatibility-check)); a breaking change is the next major version (`.v1`, `.v2`), published alongside the old. An agent that handles the next version takes the earlier one's events through an upcaster, which the next version's payload declares (`IUpcastFrom`) and the runtime applies where it dispatches, up the chain of versions to the first that the agent handles; the envelope stays as it was published, and subscriptions don't follow upcasters, so an agent that subscribes to one version gets no fact twice from producers that publish both (P1-04, [guide](event-types.md#upcasters)). Each recorded schema follows the rules of the generator version that wrote it, so what a later generator adds isn't a change of the payloads. An agent's state evolves by the same rules: a piece of state whose type changes incompatibly takes a new name, since names are stable (journaling retires removed names after a grace period), and the agent class the next state version, whose migration from the old name the runtime runs as the agent activates, after it recovers its journal and before anything else; the migration commits with the agent's next journal write. The runtime journals each agent's state version, and doesn't activate an agent whose journal a later version wrote, so that no release changes the state of a later version than its own: during a rollout, such an agent's events wait for a silo of the later release; and so the release before a migration must run on an Oagents version that journals state versions (P1-04, [guide](journals.md#migrating-an-agents-state)).
- **Journals that each release recovers** (adopted from MAF's durable extension's versioned state fixtures): a small application leaves work pending in every piece of state that Oagents journals, in Orleans' inboxes, outboxes and Durable Jobs shards, and in events' envelopes, and stops as a deployment stops it; a new cluster recovers a copy of its journals, as of when it stopped, finishes the work and checks it. In both of Orleans' journal formats, with a snapshot after every append or not (pruned), each build recovers its own journals (current), those that earlier builds recorded in the source tree (old), recorded anew when a test finds that the shape of what a build writes changed, and those that a later release would write (future), whose unknown state recovery keeps through snapshots for the journal's retirement grace period, and whose unknown properties and event attributes it ignores. So a later release adds only what an earlier one can ignore, and Orleans upgrades run the recordings (P1-04, part 3, [guide](journals.md)).
- **Versioned state schemas:** every piece of state that agents journal, Oagents' components and applications', has a JSON Schema from the JSON contracts that the JSON journal writes it with, which a test checks both ways against its recorded revisions as event types' are: a change that fails the check needs a migration, and a piece of state's kind never changes. The source generator records the state that each agent class declares, by constant names, as it records event types (OAG0024 reports what it can't), a silo's `IAgentStates` has the schemas, and a silo warns of state that an agent declares and the registrations don't have. A schema describes the state as a JSON document holds it: a value, an array of a collection's items, or of a dictionary's entries with their keys and values. Oagents records its own components' state, and the marketing sample its agents' (P1-04, part 5, [guide](journals.md#the-schemas-of-agents-state)). The envelope is CloudEvents', whose formats CloudEvents specifies: the fixtures cover its compatibility.
- **Events in the journal:** each delivery of an event to an agent is one durable message, whose payload is the event in the CloudEvents protobuf format and whose id is a digest of the event's source and id and the receiver. The inbox's deduplication records stay small, and the JSON journal stores the event as base64, 4/3 of its size whatever its language. A turn's journal write holds the delivery's completion, the state changes and the outgoing messages (P1-02).
- **The raw journal is internal.** Durable task state stores requests and results as Orleans-serialized payloads (spike S1), so the journal is Orleans' format, like a database's log. Other languages read the journal tap's CloudEvents, whose payloads have JSON Schemas.
- **Journaled type names:** every type that a journal stores carries an Orleans `[Alias]`, and third-party types (such as M.E.AI's `ChatResponse`) are journaled inside Oagents-owned, versioned records, so a rename or a dependency upgrade can't break the recovery of pending executions. Orleans records a durable method's identity with the CLR name of its grain interface, so durable entry points live on Oagents-owned runtime interfaces with stable names (spike S1). A test checks that every type and interface that Orleans writes for Oagents has an alias and every grain class its grain type, and that journals in the JSON and binary formats name no type that Orleans serializes for Oagents or an application; errors that a journal keeps as text can name anything (P1-04).
- **History ownership and retention** as explicit policies (from the same source): journal-owned vs external history provider (conflicts rejected); conversation retention separate from agent/session TTL.
- **PII:** immutable journals need **crypto-shredding** (per-subject encryption keys) to support erasure requests; field-level encryption for classified fields.

### 4.6 Direct calls

- **Asks** are plain calls (low latency, not durable) for queries, which agents answer from their state (P1-08, part 1). An agent answers a request type with `IHandleRequest<TRequest, TResponse>`; it asks from its event handlers, `EventContext.AskAsync`, and its request handlers, `AgentRequestContext.AskAsync`, caused by what they handle as a staged event is; and clients ask with `IAgentClient.AskAsync`. An agent can't ask itself: it reads its own state.
- **Request types:** a payload type registered with an event type name, for asks only, with one response type and its JSON contract: `OagentsOptions.AddRequestType`, or the source generator from agents' request handlers (§4.4), in the processes that reference their assembly. A request travels as an event in its envelope, from the asker's source; a request type is never a topic, and publishing or sending one throws. Name it for what's asked, such as `com.contoso.marketing.campaign-view.requested.v1`. The event-type registry has its response's JSON Schema too, which a reference type's null can satisfy, and the schema compatibility check checks it both ways (P1-04).
- **Transport:** a grain extension that every agent installs, whose call interleaves with whatever the agent runs, so that a request waiting for the agent's turn holds up none of its other calls, such as its deliveries. `IAgentGrain` keeps no methods.
- **Turns:** a request waits for the agent's turn behind a gate that the inbox's turns take too, so it reads the state as a whole turn left it, never mid-turn, and runs one at a time with the agent's other requests; at most 1,000 wait. `[Interleave]` on a request handler, or `OagentsOptions.InterleaveRequests`, answers its type while a handler awaits, as for an AI agent's status during a model call: it reads the state as it finds it, so it reads everything before its first await. At most 100 interleaved requests run at once.
- **What a request reads:** the journal writes the state after a batch of events, so a request can read it a little before it's durable; if the write fails, the agent recovers from its journal and handles those events again. A request isn't ordered with the events sent before it: read-your-writes is the asker's, which asks until the answer shows what it sent. A turn that fails fences the agent's requests, `Unavailable`, until the inbox restarts the agent to discard the turn's changes.
- **Read-only:** a request handler that changes the agent's tracked state, or stages events, throws, so nothing it does reaches the journal; values in state stay immutable, since a change in place is one the runtime can't see.
- **Deadlines and cancellation:** a request's token, which its handler sees, cancels when its asker cancels, which Orleans carries to the agent; when the silo stops, so a graceful stop answers waiting requests at once; and at nine tenths of Orleans' response timeout, so the asker hears why rather than timing out. A handler that doesn't stop when its request gives up keeps the agent's turn until it returns, as a handler of its events would, though its answer is lost; one that doesn't return within another deadline restarts the agent, which recovers from its journal without it (`oagents.requests.overdue`). A chain of asks that comes back to an agent whose turn it holds waits until a deadline: agents converse with events, and ask only for what they read.
- **Errors:** at most once, never retried: `AgentRequestException`, whose `Failure` is `NoHandler`, `Unreadable` (the request, or the response where it's read), `Failed` (the handler threw, logged by the agent, with the exception's type and message) or `Unavailable` (stopping, recovering, too many waiting, or past the deadline). A call that gets no answer throws as Orleans does. Authorization of asks comes with P1-10 and P2-11.
- Inside durable code, calls to other agents are **durable child tasks** (recorded, retried across crashes, results delivered through the outbox): P1-08's second part, with the turn engine (P2-03).

### 4.7 Time, schedules and budgets

- **One-shot events:** `ctx.Schedule(event, at)` → a durable message to self with `DeliverAt`, which nothing changes or cancels once its turn commits.
- **Schedules** (P1-09, part 1, [guide](schedules.md)): `ctx.Schedules`, named, one-shot (a deadline, a reminder, a follow-up) or cron, in an IANA time zone, where daylight saving time skips and repeats local times as Vixie cron does (Cronos), with `H` for a value of each agent's own, so that agents with one schedule don't all wake at once. Each occurrence sends the agent an `io.oagents.schedule.triggered.v1` event, which it handles as any other: caused by the event that set the schedule, with its correlation, tenant, session and actor. Handlers set and cancel schedules as they stage events, with their turn; once a turn that cancels or replaces a schedule commits, the agent handles none of what it replaced, even an occurrence that triggered already. Journaled with the agent's state (`oagents.schedules`), and chained by one wake-up per agent, a message to self that the inbox keeps, which Durable Jobs wakes the agent for, as an occurrence comes due: so an agent's schedules take one place in its inbox, and a deadline put off needs no message of its own. Occurrences that came due while the agent couldn't run trigger once it can: a cron schedule's once, for the latest.
- **Declared schedules** (P1-09, part 2, [guide](schedules.md#declaring-schedules)): `[Schedule("digest", "H 9 * * MON-FRI", TimeZone = "Europe/Amsterdam")]` on an agent class, which the source generator registers (§4.4), or `OagentsOptions.AddSchedule` in code: cron schedules that every agent of the class keeps, from its first activation, as the release that it runs declares them. As an agent activates, once its inbox's dead letters are dealt with, its schedules follow its class's declarations, in a journal write of their own if that changes them: one declared as the agent has it goes on as it was; one that it doesn't have, or has otherwise, starts afresh, and the earlier one's occurrences are discarded; and one that the class no longer declares, which the journal marks as the class's, is removed. Handlers read them, but don't set or cancel them, and their occurrences have no cause, so they carry no correlation, tenant, session or actor. A silo that doesn't know a declared schedule's time zone doesn't start. `spec.schedule` gives declarative agents the same (P4).
- **Deadlines in durable code:** `DurableTask.DelayUntil` + `Race` (P2-03).
- **Budgets:** turns, tokens, cost, wall-clock — per agent, session, tenant; enforced by runtime middleware; exhaustion emits `io.oagents.budget.exhausted.v1` for escalation.

### 4.8 Interceptors and policy hooks

Inbound/outbound interceptors (AutoGen's intervention handlers, in the runtime's messaging pipeline: where agents stage events, where clients send them, and where agents' inboxes hand them to handlers): authorize publish/subscribe/send by agent and caller identity, redact, rate-limit, drop, enrich telemetry.

Policies are CEL rules ([ADR-0012](adr/0012-cel-policies.md)), evaluated in process by the expression engine of [ADR-0006](adr/0006-expression-language.md): a rule such as "the caller is in one of two groups" takes about a microsecond (spike S6). A rule on data it didn't expect fails instead of passing, and text comparisons are exact.

- **The expression engine** (P1-10, part 1, [guide](expressions.md)): `Oagents.Expressions`' `IExpressionEvaluator` compiles CEL against variables that JSON Schemas declare, such as an event type's: an object is a struct type whose fields the checker knows, so a misspelled field is an error with its position before anything is evaluated, and a field that a value lacks fails the rule that reads it, as does a value that doesn't match its schema, even where the rule compares it whole. Its environment has the strings, math, optionals, bindings and two-variable comprehension libraries, Kubernetes' list functions, and comparisons across int, uint and double; it has no clock, randomness or identifiers. Every evaluation of an expression with a comprehension is bounded by an iteration budget and a deadline, which the evaluator checks as the expression reads its variables, since Celly's cancellation doesn't stop an evaluation. CI runs cel-spec's conformance suite in that environment, on the pinned Celly, and spike S6's corpus.
- **Policies and interceptors** (P1-10, part 2, [guide](policies.md)): `OagentsOptions.AddPolicy(AgentPolicy)` adds a rule in CEL, with an optional match, event types and message, for some of `AgentOperations`: publish, send, ask, receive and subscribe. Every policy that applies to an operation must allow it, and one that can't be evaluated on what it reads denies it. A rule reads `operation`, `event` (its attributes), `data` (typed by the event type's schema where the type is registered, and compiled for each such type in the policy's scope as the process starts), `sender`, `receiver`, `cause` and `subscription`, each an empty object where it doesn't apply; a check binds only what its rules select, down to the data's properties, which the expression engine reports (`CompiledExpression.SelectedFields`). `IAgentInterceptor`s, services in each process, see the same operations, but subscriptions, before the policies on what goes out and after them on what comes in, and proceed, replace, drop or deny: redaction and enrichment replace, and a rate limit throws, so that the event is retried. Agents' publishes, sends and asks are checked as their handlers stage them, clients' before they send, and what agents receive, events and requests, before their handlers, at each attempt; subscriptions made at run time as `ISubscriptions` makes them. A denial throws `OperationDeniedException` where the operation goes out, which dead-letters a handler's event at once if it escapes; dead-letters an event received, with reason `denied`; and fails a request with `AgentRequestFailure.Denied`. What an agent sends itself, its schedules' occurrences and the runtime's stream agents aren't checked. `AgentPolicy.TenantIsolation` keeps what an agent sends and asks within the tenant of the event that it handles, and what it receives within the tenant that its key names (§4.3). Metric `oagents.interceptions`, logs 1017–1022. A check costs 1.4 to 9 µs with 1 to 10 policies, binding included ([baseline](performance-baseline.md#7-policies-and-interceptors-p1-10)).

---

## 5. AI agents (`Oagents.AI`)

### 5.1 `ChatAgent`

```csharp
[Agent("invoice-assistant")]
[Subscribe("com.contoso.support.invoice.requested.v1")]
public sealed class InvoiceAssistant(AgentContext ctx) : ChatAgent(ctx)
{
    protected override void Configure(ChatAgentBuilder agent) => agent
        .UseModel("gpt-default")                                   // ModelProvider reference → IChatClient
        .WithInstructions("You are the invoice specialist for {{tenant.name}}…")
        .WithTools(AIFunctionFactory.Create(GetInvoiceAsync), McpTools.From("erp-tools"))
        .RequireApproval("create_credit_note", when: "args.amount > 500")
        .WithHistory(maxTokens: 8_000, summarize: true)
        .WithBudget(maxTurns: 8, maxCostUsd: 0.50m);
}
```

- **Built on `Microsoft.Extensions.AI`:** `IChatClient`, `ChatMessage`, `AIFunction`, `ChatOptions`; provider clients from the ecosystem; per-agent middleware (OTel, rate limiting, caching, content safety).
- **Turn engine** (explicit, Oagents-owned loop using M.E.AI types): build context → model call → policy check of requested tools → approvals → execute tools (parallel where allowed) → append → repeat until done or budget hit. Every step emits journal entries and telemetry.
- **Durable turns:** each turn runs as a Durable Task on the agent grain (root id = inbound message id). Model responses and tool results are recorded once; a crash resumes at the last recorded step **without re-calling the model or re-executing tools** — the key gap in MAF's Durable Task extension, where a crash re-executes the run and can repeat tool effects. Turns are cancellable (durable cancellation with a reason). The recorded steps double as the audit trail and as replay fixtures for tests.
- **Tools:** C# functions; MCP servers (via `ToolServer` registry; MCP `2026-07-28` stateless HTTP; workload-identity/OAuth auth; trace context in `_meta`); **agent-as-tool** (durable call to another `AgentId`); **workflow-as-tool**; **long-running tools** via the MCP Tasks extension or `Orleans.Durable.Http` (idempotency keys, webhooks) — the turn parks durably until the result arrives; built-ins (HTTP with egress allowlist, code execution in a sandbox pod). A tool step that a crash interrupts runs again, so every tool call carries an **idempotency key** derived from the step: `{agent grain}/{step task ID}/{run incarnation}`, the same on every attempt. Tools pass it on (an `Idempotency-Key` header for HTTP, `_meta` for MCP); a tool that ignores it is at-least-once (spike S1). Tools come in two kinds (spike S7). A **step tool** runs as one recorded step, as above. A **durable tool** is part of the turn's durable execution: what it starts and waits for is recorded, so a replay repeats neither, and it reads changing state and sends signals in recorded steps, as Orleans' analyzers require. That is how a tool starts a workflow named after the model's call, answers a human task, or parks the turn until a long-running operation ends. A parked turn holds no activation, so the agent answers other messages meanwhile. Each model call sees whole turns, the ended ones and then its own, and a turn that ends with tool calls unanswered gives each a result, so the history stays valid for the model.
- **Structured output:** JSON Schema response formats; `ChatAgent<TOutput>`.
- **History & memory:** conversation in `IDurableLog<ChatMessage>`; pluggable history policies (token budget, summarization, pinned facts); context providers for long-term memory/RAG (`Microsoft.Extensions.VectorData`, Mem0, entity state).
- **Streaming:** the turn's model step writes tokens to a *draft* on the conversation log and commits the reply as one journal entry, in the write that records the step's result. Drafts are never journaled, so a turn's writes don't grow with its length (spike S3). Fragments are provisional and the committed message is authoritative: closing a draft discards the items a reader hasn't read yet, so clients replace the fragments with the message. The gateway streams the log over SSE. Native clients **resume from `epoch:sequence[:draftId:position]`** (`Last-Event-ID`) after disconnects. AG-UI 1.0 has no resumption, so an AG-UI run attaches to its turn (the user message's ID is the turn's ID) and restates the conversation with a `MESSAGES_SNAPSHOT`. Abandoned drafts (model failure, cancellation, lost activation) are reported with their reason. Reads carry keep-alives, so the gateway notices a dead silo within seconds and reads again, which also reactivates the conversation and resumes the turn at once. A session streams one reply at a time: the agent's grain isn't reentrant, so one model step runs at a time, and the token's draft position stays valid while turns overlap (spike S7). No separate Redis add-on (unlike MAF's durable extension sample).
- **Approvals:** tool policy `always | never | when(expr)` → `io.oagents.approval.requested.v1` event + `DurableSignal<ApprovalDecision>` wait with timeout and escalation; decisions are journaled with the approver identity. Each request waits for its own occurrence of the signal (`For(requestId)`), raced against a durable deadline. A repeated decision is a duplicate and a different one a conflict, so no decision can answer another request; Durable Task's external events, queued by name, allow exactly that (spike S7). The signal stays open after its deadline while the task runs on, so the approval API closes a request at its deadline and rejects decisions for closed requests, and an escalation waits for a new occurrence. A signal recorded before the deadline can still lose the race, because its wait is recorded only when the execution resumes, which the grain's other requests can delay; so when the deadline wins, the request closes in a step that honours a decision the API took. A deadline fires after a crash with nobody calling: its wake-up is a Durable Job, whose shard a surviving silo adopts when membership declares the crashed one dead.
- **Prompt-injection hygiene:** tool outputs are marked untrusted (spotlighting/delimiting), and privileged tools cannot be triggered by untrusted content without approval.

### 5.2 MAF bridge (`Oagents.AgentFramework`)

- **Host MAF agents:** a grain hosts any MAF `AIAgent` (Foundry, Copilot Studio, `ChatClientAgent` with MAF middleware). The MAF session is snapshotted into the journal per turn; when the agent uses an `IChatClient` we wrap, steps are recorded too.
- **Expose Oagents agents to MAF:** `OagentsAIAgent : AIAgent` forwards runs to an `AgentId`, so MAF workflows can use distributed, durable Oagents agents.
- **A durable home for MAF agents:** for teams using MAF's Durable Task extension, Oagents offers a superset — per-step recording (when the agent's `IChatClient`/tools are wrapped), cancellation, journal-native streaming — without Durable Task Scheduler. Its sample scenarios (chaining, concurrency, conditionals, HITL, long-running tools, reliable streaming, custom history, history retention) become Oagents acceptance tests. Spike S7 ([findings](../../spikes/S7-MafParity/FINDINGS.md)) ran the human-in-the-loop, long-running tool and reliable streaming scenarios on the S1 turn engine. All three pass, and their crash and cancellation variants show the differences: after a crash the extension runs a whole agent run again, repeating its model calls and its tools' client calls; a run can't wait durably or be cancelled; and streaming goes through an application's Redis handler, which marks no attempts.

---

## 6. Multi-agent orchestration, workflows and autonomy (`Oagents.Workflows`)

### 6.1 Two complementary styles

- **Choreography** (event-driven, today's Oagents strength): agents react to topics; correlation/causation ids; process-manager (saga) agents for long multi-step processes with compensations. Made reliable by durable messaging.
- **Orchestration** (explicit durable workflows): code-first workflows and declarative graph workflows, both executed as Durable Tasks.

### 6.2 Code-first workflow (illustrative)

```csharp
[Workflow("claims-processing")]
public sealed class ClaimsWorkflow(WorkflowContext ctx) : Workflow<Claim, ClaimDecision>(ctx)
{
    public override async DurableTask<ClaimDecision> RunAsync(Claim claim)
    {
        var triage = await Agent<TriageResult>("claims-triage").AskAsync(claim);      // durable child call
        var fraud  = Agent<FraudScore>("fraud-check").AskAsync(claim);
        var policy = Agent<PolicyCheck>("policy-check").AskAsync(claim);
        await DurableTask.WhenAll(fraud, policy);                                       // fan-out / fan-in

        if ((await fraud).Score > 0.8)
        {
            var review = await Human.ApproveAsync("group:claims-reviewers", claim, timeout: TimeSpan.FromDays(2));
            if (!review.Approved) return ClaimDecision.Rejected(review.Reason);
        }
        return await Agent<ClaimDecision>("claims-decider").AskAsync(new(claim, triage, await fraud, await policy));
    }
}
```

- A workflow run is a grain (`key = runId`), pinned to a definition/code version (`GetVersion` for in-flight evolution). Outputs and progress events stream through the run's durable log.
- **Not Pregel/BSP** (unlike MAF): durable async graph execution; determinism comes from replaying recorded results, parallelism from child tasks and combinators.

### 6.3 Pattern library (code and YAML)

Sequential pipeline · Concurrent (map/reduce, voting, mixture-of-agents) · **Router** (LLM or rules; productizes today's Dispatcher) · **Handoff** · **Group chat** (round-robin/selector/manager, composable termination) · **Reviewer loop** (generator–critic, max rounds) · **Planner/Magentic** (task ledger + progress ledger, stall detection, replanning, budgets) · **Supervisor/hierarchical teams**.

### 6.4 Autonomous agents

An `AutonomousAgent` is an entity agent with:
- **Goals** (structured, journaled) and a **policy** (budgets, allowed tools/agents, escalation rules).
- A **durable control loop** — plan → act → observe → reflect — that can sleep (durable delays), wake on events (subscriptions become signals), schedule follow-ups, delegate to other agents/workflows, and request human input.
- An inspectable **task/progress ledger** (Magentic-One idea, persisted).
- Termination: goal satisfied, budget exhausted, cancelled, or escalated. Long-running ("standing") agents periodically roll over their execution history (continue-as-new style) to bound journal growth.

### 6.5 Human tasks (HITL)

One concept for approvals, input requests and reviews: a durable record (id, assignees, deadline, payload schema, UI hints) created by agents/workflows, exposed through the API and as events (`io.oagents.human-task.created.v1`), optionally pushed to Teams/Slack/email via tools; responses arrive as `DurableSignal`s; timeouts trigger escalation paths. Each task waits for its own occurrence of the signal, so a response can't answer another task, and a repeated one is a duplicate (spike S7). The API closes a task at its deadline and rejects late responses, because the signal stays open while the workflow runs on; when the deadline wins, the task closes in a step that honours a response the API took. A workflow's progress is a log of journaled events, read through an ordinary grain method, because durable code can't poll a task.

---

## 7. Declarative and dynamic agents (`Oagents.Declarative`)

### 7.1 Resource model (Kubernetes-style, also usable without Kubernetes)

```yaml
apiVersion: oagents.io/v1alpha1
kind: Agent
metadata:
  name: invoice-agent
  namespace: billing
spec:
  description: Answers invoice questions and issues credit notes.
  model: { ref: gpt-default, options: { temperature: 0.2 } }
  instructions: |
    You are the invoice specialist for {{ tenant.name }}. ...
  tools:
    - mcp: { server: erp-tools, allow: [get_invoice, create_credit_note] }
      approval: { when: "tool.name == 'create_credit_note' && args.amount > 500" }
    - agent: { ref: customer-info }
  subscriptions:
    - topic: com.contoso.support.invoice.requested.v1
  output: { schemaRef: invoice-answer.v1 }
  memory: { history: { maxTokens: 8000, summarize: true } }
  budgets: { maxTurns: 8, maxCostUsd: 0.50, deadline: PT5M }
```

```yaml
apiVersion: oagents.io/v1alpha1
kind: Workflow
metadata: { name: claims-processing }
spec:
  trigger: { topic: com.contoso.claims.submitted.v1 }   # one run per event; run key = event subject
  steps:
    - id: triage
      agent: claims-triage
    - id: checks
      parallel:
        - { id: fraud,  agent: fraud-check }
        - { id: policy, agent: policy-check }
    - id: review
      when: "steps.checks.fraud.score > 0.8"
      human: { approval: { assignees: [group:claims-reviewers], timeout: P2D, onTimeout: escalate } }
    - id: decide
      agent: claims-decider
      input: { claim: "${input}", triage: "${steps.triage}", checks: "${steps.checks}" }
  output: "${steps.decide}"
  budgets: { deadline: P7D, maxCostUsd: 5 }
```

Kinds: `Agent`, `Workflow`, `EventType` (schema + version), `ModelProvider` (endpoint, auth via secret ref or workload identity, deployments, rate limits), `ToolServer` (MCP endpoint, transport, auth, allowlist), `AgentPolicy` (who may invoke/publish, tool and egress restrictions, budget caps, data classification), optional `Topic` (transport, ordering, retention).
Workflow node types: `agent`, `tool`, `when`/`switch`, `parallel` (join: all/any/quorum), `foreach`/`loop` (bounded), `human`, `wait` (event/signal/timer), `emit`, `set`, `subworkflow`, `end`.

Format rules (spike S5):
- **`metadata`** holds only what Kubernetes' `ObjectMeta` lets a resource set, because Kubernetes drops anything else from a custom resource's metadata. A semantic version goes in the label `app.kubernetes.io/version`. How `metadata.namespace` maps onto agent types and tenants is still open (P4-01).
- **YAML follows the 1.2 core schema:** unquoted `no`, `yes` and `on` are strings, as in any YAML 1.2 parser, but booleans to YAML 1.1 parsers such as PyYAML's `safe_load`. Definitions don't allow anchors, aliases, merge keys, tags other than YAML's own, duplicate keys, or more than one document, and their size and depth are bounded.
- **Identity is content:** a definition's digest is the SHA-256 of its canonical JSON (RFC 8785), which formatting, comments and key order don't change.
- **Schemas are generated from the C# models** (`JsonSchemaExporter`, plus attributes for descriptions, patterns and ranges), and validation errors name the line, the column and the property.

Expressions (spike S6, [ADR-0006](adr/0006-expression-language.md)):
- **Expressions are CEL.** A `when` or `approval.when` holds one boolean expression, and a mapping's `${…}` an expression whose value is used as it is.
- **Variables are typed by their JSON Schemas.** An expression that names a field its schema lacks, or compares a number with text, fails registration, with the line and column.
- **`integer` is int and `number` is double:** comparisons across them work (`args.amount > 500`), arithmetic doesn't (`args.amount + 100.0`), and the validator's message says so.
- **A missing field is an error,** unless the expression asks `has()` first: conditions and policies fail closed.
- **Time comes in a variable** (`now`), and there is no randomness, so a workflow that replays gets the same answers.
- **Expressions are bounded:** a cost estimate at registration, from the schemas' `maxItems` and `maxLength` and payload limits, and an iteration budget and a deadline on their comprehensions as they're evaluated ([guide](expressions.md#limits)).

### 7.2 Definition lifecycle — runtime registration without redeploying

```text
author: human · coding agent (Oagents MCP server / CLI) · kubectl/GitOps
  1. schema validation        JSON Schema per kind
  2. semantic validation      refs resolve (models, tools, agents, event types); expressions compile against their schemas, within a cost budget; no unbounded loops
  3. policy admission         AgentPolicy (CEL) and optionally Kyverno/OPA: tools, egress, budget caps, data classes, who may register
  4. evaluation gate (opt.)   run test events in shadow/replay mode; compare to baseline
  5. approval (opt.)          human sign-off for privileged changes
  6. publish                  immutable version (content hash + semver) in the journaled DefinitionRegistry
  7. rollout                  new instances only | canary by key hash | all + migration; running sessions stay pinned; rollback = repoint
  8. observe                  per-version metrics/traces; SLO-based automatic rollback (later)
```

- **Runtime source of truth:** the journaled in-cluster `DefinitionRegistry`. On Kubernetes, CRDs are the authoring surface and the operator reconciles them into the registry (status written back). Without Kubernetes (local dev, tests), the API writes to the registry directly — policy-gated (decision D7).
- **Versions and rollout (spike S5):** the registry is one journaled grain per definition, with an append-only list of revisions. Registering content it already holds adds no revision, so an operator and the API can apply the same content repeatedly. A version label names at most one content. A rollback only points new sessions at an earlier revision; a canary gives a revision to a fixed share of session keys, by a hash of the key.
- **Execution:** one generic `DeclarativeAgent` grain hosts any declarative agent (agent type + key encoded in the grain key). A session's first committed turn pins a copy of the version that the registry gives its key, in the same journal write as the turn; later turns and activations use the copy and never ask the registry again. New sessions read the registry directly: one registry grain served about 200,000 lookups/s in spike S5, so it needs no cache, and a rollout or rollback reaches the next new session at once. Migration re-pins a session to the active version, keeping its history; how pins apply to long-lived entity agents is decided in P4-02. The grain builds the `ChatAgent` pipeline once per version on each silo. The workflow interpreter executes `Workflow` definitions as durable tasks.
- **Subscriptions route by agent type, behavior follows the session's version:** a session pinned to v1 can receive an event that only v2 subscribes to, and must ignore it.
- **Custom logic stays out of YAML:** reference code-defined agent types by name, write tools in any language as MCP servers, or attach out-of-process workers (§8). Definitions never load code.

### 7.3 Authoring kit for coding agents

- Published JSON Schemas for all kinds (generated from the C# models), examples, and a ready-made instructions/skill bundle for coding agents.
- **Oagents MCP server** (in the gateway): `list_agents`, `describe_agent`, `list_event_types`, `validate_definition`, `register_definition`, `run_test_events`, `get_run_trace`, `rollout` — authorized and approval-gated, so a coding agent can analyze a business process, generate agents/workflows/event types, validate, test in shadow mode, and register them.
- `oagents` CLI with the same verbs for CI/CD.
- **MAF compatibility:** import/export of MAF `kind: Prompt` agents; a mapped subset of MAF workflow actions, whose Power Fx expressions are translated to CEL (spike S6 translated 137 of the 138 in MAF's samples and tests).

---

## 8. Cross-language readiness (design now, implement later)

- **Contracts are already language-neutral:** CloudEvents envelope, JSON Schema payloads, YAML definitions, generated **AsyncAPI** documents for topics. The raw journal is not one of them: other languages read the journal tap (§4.5).
- **Stream topics are open to other languages now** (P1-07): any NATS client publishes CloudEvents, in structured JSON or protobuf, to a stream topic's subject for the cluster's agents to handle, and reads the topic's events from the stream (§4.3, [guide](streams.md)). It reads every event that agents commit from the journal tap, as structured JSON (§4.5).
- **Most "other language" needs are covered without a worker SDK:** declarative agents (YAML), tools in any language (MCP servers), agents in any framework (A2A — a proxy grain acts as the A2A client).
- **Expressions are portable:** CEL ([ADR-0006](adr/0006-expression-language.md)) has official implementations in Go, Java, C++, Python and C, and community ones in Rust and JavaScript, so CLIs, editors and workers in other languages can check and evaluate the expressions of definitions.
- **First-class foreign agents (later): Oagents Worker Protocol.** A `RemoteAgent` proxy grain owns identity, inbox/outbox, journal and subscriptions; it forwards each event to an external worker over a gRPC bidi stream (`Connect`, `Register`, `Lease`, `Deliver`, `Ack/Nack`, `Publish`, `Send`, `State`, `Heartbeat`, credit-based flow control, mTLS/SPIFFE or OIDC). The worker is **stateless compute**: it returns events, a state delta and/or a reply, which the proxy commits atomically. This inverts the AutoGen gateway design: Orleans owns state and delivery; workers only compute.
- **Invent as little as possible:** first evaluate A2A 1.0's normative proto and gRPC binding as the remote-agent transport; the worker protocol should only add what A2A lacks (delivery acks, leases, state deltas, flow control).
- **Deliverables now:** `.proto` + protocol spec + conformance test skeleton. SDKs in Phase 6.

---

## 9. Kubernetes platform

### 9.1 Topology

```text
namespace oagents-system
  oagents-operator            reconciles CRDs ↔ registry, manages silo pools, validating webhooks
  otel-collector              (or the platform's existing collector)
namespace <app>
  oagents-silo-<pool>         Deployments of Orleans silos (general · gpu · high-mem …), PDBs
  oagents-gateway             HTTP/SSE/gRPC/A2A/MCP front door (Orleans client or co-hosted)
  KEDA ScaledObjects · NetworkPolicies · ServiceAccounts (workload identity) · HTTPRoute/GRPCRoute
external / managed
  membership (Redis · PostgreSQL · Azure Table · Cosmos DB) · journal storage (Blob · S3-compatible · Redis)
  streams (NATS JetStream · Event Hubs · Kafka) · model endpoints · MCP servers · sandboxes (agent-sandbox / Agent Substrate)
```

- **Silo configuration from the downward API** (`POD_NAME`, `POD_IP`, cluster/service ids), as current Orleans guidance recommends; the `Microsoft.Orleans.Hosting.Kubernetes` package is avoided (it only fits one Deployment per cluster and needs Kubernetes API RBAC), so silo pods need **no service-account token and no K8s API access**. A clustering provider (Redis, PostgreSQL, Azure Table, Cosmos DB…) handles membership. Spike S4 ran this on kind, with membership, journals and Durable Jobs in Redis.
- **Rollout settings** (Orleans guidance): `maxUnavailable: 0`, surge 1, PDB, pod grace period above the host shutdown timeout (e.g. 150 s vs 120 s), `preStop` drain, no CPU limits, scale in one pod at a time; blue/green requires distinct `ClusterId`s; grain interface versioning for rolling upgrades. Journaled state means a drained activation loses nothing. In spike S4, a rolling update and a scale-in that drained three silos at once, both under load, lost and repeated nothing, and the slowest delivery took about a second.
- **Failure detection:** a crashed process restarts in its pod with the same IP, and its new silo declares the old one dead as it joins (1–12 s in spike S4). A node that stops answering without closing connections (frozen, or partitioned) is declared dead only after `MaxProbeTimeout` × `NumMissedProbesLimit`: a minute with Orleans' defaults. Meanwhile, senders' outboxes stall even for receivers on healthy silos (spike S4, upstream issues). The chart exposes these settings. With `ProbeTimeout` at 2 s and `MaxProbeTimeout` at 4 s, spike S4 measured 12 s, though some deliveries still took about 30 s, for a reason not yet traced. Tighter settings tolerate shorter pauses, so P5-09 chooses the chart's defaults under load on AKS. Kubernetes also keeps routing Service traffic to a frozen node's pods until the node is marked NotReady (41–46 s in spike S4), so the gateway's clients need timeouts and retries.
- **Networking:** silos talk pod-IP to pod-IP on 11111/30000 — never advertise a Service VIP; readiness/liveness wired to silo status (ready while the silo is active and not stopping; live while the process answers).
- Silo pools (separate Deployments sharing a `ClusterId`) with placement filtering via silo metadata (e.g., agents that need local GPU models).

### 9.2 Autoscaling

- **KEDA** `ScaledObject`s per pool with Prometheus triggers on **saturation** signals: CPU, memory or activations per silo, turns in flight against their limit, and model-call queue wait. Broker lag (NATS JetStream, Event Hubs, Kafka) is a trigger too. Orleans itself provides no HPA signal, so Oagents exports these metrics deliberately.
- **Inbox depth is not a capacity signal.** Spike S4 scaled from 2 silos to 6 on an inbox backlog of 57,000 messages, and the new silos took none of it. An activation stays on its silo, and each agent works through its inbox at its own pace, so more silos help only new activations. Inbox depth (`orleans_messaging_inbox_depth`) and message age remain alerts for slow or stuck agents. Whether the activation rebalancer or placement should move activations onto new silos is measured on AKS (P5-03).
- Silos push metrics over OTLP, so a dead pod's last gauge value lingers in Prometheus for its 5-minute lookback. Scaling and alert queries take `last_over_time(…[3 export intervals])`.
- Scale in slowly (one pod at a time, long cooldown). The Orleans activation rebalancer (experimental) and opt-in memory-based shedding are backstops, not the scaling mechanism; Karpenter/cluster-autoscaler for nodes.
- Minimum replicas ≥ 2 (durable jobs need live silos); scale-to-zero with external wake is a later option.

### 9.3 Networking, identity and access control

- **Ingress:** Gateway API (`HTTPRoute`/`GRPCRoute`), TLS, OIDC/JWT validation — at the Oagents gateway or delegated to agentgateway.
- **East-west:** silo ports restricted to silo pods by NetworkPolicy (Cilium or any CNI; spike S4 verified it, including Redis, on kind's CNI); silo-to-silo mTLS via **Orleans TLS**. If a mesh (Istio ambient / Linkerd) is present, exclude ports 11111/30000 from interception unless it is validated against Orleans' long-lived TCP connections.
- **Egress:** deny by default; model endpoints, MCP servers and external A2A agents are reached through **agentgateway** (Gateway API conformant; `AgentgatewayPolicy` with JWT, CEL authorization, rate limits, MCP tool-level policy, tracing). Don't re-implement LLM/MCP/A2A traffic policy inside silos — the runtime stamps identity, the gateway enforces.
- **Identity:** a pod hosts many agents, so **pod identity ≠ agent identity**. Pods: ServiceAccount + cloud workload identity (Azure WI, IRSA, GKE WI) for storage/brokers, SPIFFE or `podCertificate` for mTLS. Agents: the runtime mints short-lived signed tokens carrying agent claims (type, version, instance) and the on-behalf-of user (`actor` from the envelope) for downstream authz and audit — tracking the IETF agent-identity drafts (WIMSE). Exposed agents publish signed A2A Agent Cards.
- **Authorization:** Kubernetes RBAC for who may define agents (CRDs); `AgentPolicy` (CEL) at gateway and routing for who may invoke which agents/topics and which tools/agents/topics an agent may use; Kyverno/OPA (both CNCF graduated) optional for CRD admission.
- **Secrets:** Kubernetes Secrets / External Secrets / CSI; definitions only reference secrets; prefer credential injection at the egress gateway so agents never hold provider keys.
- **Code execution:** never in silos. Sandboxes via **agent-sandbox** 1.0 (`Sandbox`, `SandboxTemplate`, `SandboxClaim`, `SandboxWarmPool`; gVisor/Kata `RuntimeClass`) or **Agent Substrate**, behind a code-execution tool.

### 9.4 Operator and CRDs

`OagentsCluster` (silo pools, storage, streams, telemetry), `Agent`, `Workflow`, `EventType`, `ModelProvider`, `ToolServer`, `AgentPolicy` (+ optional `Topic`). Reconcile: validating webhook → sync to registry → status (`observedGeneration`, `activeVersion`, rollout conditions). kagent's CRDs (`ModelConfig`, `ModelProviderConfig`, `RemoteMCPServer`, `EgressPolicy`, `SandboxTemplate`) are prior art for naming and shape.

### 9.5 Local and CI

Aspire 17 AppHost for local development, and as one publishing path to Kubernetes (`Aspire.Hosting.Kubernetes` → Helm); kind/k3d clusters in CI for Helm/operator/KEDA tests; Helm chart + Kustomize overlays.

- **Local development** (P1-13, [guide](aspire.md)): `Oagents.Aspire.Hosting` builds on `Aspire.Hosting.Orleans`. `AddOagents` adds a cluster with a membership store, a journal store and NATS, which its silos and clients reference: silos get Orleans' settings and endpoints, the journals' provider, and the stores' and NATS' connection strings; clients get the membership and NATS; both take the cluster's name as theirs, which the runtime reads from `Oagents:ClusterName`, so clusters that share NATS keep apart; and both start once their stores are ready. Orleans 10 configures journal storage from `Orleans:Journaling`, as it does the membership, so a silo resolves Redis by name for both, and adds in code only what configuration can't: Durable Jobs in the journals, the journal's JSON contracts, Oagents and NATS. The starter (`samples/starter`) runs Redis, NATS, two silos and an API, and its test, in CI, stops each silo in turn while an agent's state carries on.
- **Aspire 17**'s AppHost SDK is obsolete: AppHosts are plain SDK projects with `Aspire.Hosting.AppHost`, `AddDotnetProject` runs their services, and they run on the Aspire CLI's bundle (DCP and the dashboard), which the AppHost's build fetches with `dnx` where no CLI is installed.

---

## 10. Observability (OpenTelemetry → Prometheus · Tempo · Loki → Grafana)

> Prometheus stores metrics only. "Everything via Prometheus and Grafana" is realized as the Grafana LGTM stack: Prometheus (or Mimir) for metrics, Tempo for traces, Loki for logs, Grafana on top, with exemplars linking metrics to traces.

- **Conventions:** OTel GenAI semantic conventions now live in `open-telemetry/semantic-conventions-genai` (v0.1.0, status Development — breaking changes still happen). **Pin a version**, map it in one place, and upgrade deliberately; same for Orleans metric names (10.4 renamed `type` → `grain_type`). Pinned (P1-11, [guide](observability.md#semantic-conventions)): Oagents' spans follow the messaging conventions of semantic conventions v1.45.0, mapped in `OagentsActivities`, and the AI layer's will follow `semantic-conventions-genai` v0.1.0.
- **Traces:** Oagents spans `oagents.publish {topic}`, `oagents.handle {agent.type} {event.type}`, `oagents.journal.write`; from P1-11 ([guide](observability.md#traces)), on the `Oagents.Runtime` activity source, which `OagentsTelemetry` names, with the messaging conventions' attributes: `oagents.publish` and `oagents.send {event type}` (producer: `create` in an agent's turn, `send` in a client), `oagents.ask {request type}` (client), `oagents.handle {agent type} {event type}` (consumer, one for each attempt) and `oagents.answer {agent type} {request type}` (server), with the agent, the target, the event, its tenant, the attempt and the outcome, and errors with their exceptions. An event created from a payload carries its producer's span in its `traceparent`, one passed in its envelope keeps its own, which its producer's span links to, and each handling is a child of its event's creation context, which it links to: so a chain of events across agents is one trace, from the request that started it, which branches where an event goes to several agents; a schedule's occurrences start their own. Journal writes are Orleans' spans, not the handling's children, since the inbox commits turns in batches after their handlers return: `oagents.journal.write` waits on Orleans.Durable (an upstream question). The runtime's own stream agents have none. GenAI spans `invoke_agent {agent}`, `invoke_workflow {workflow}`, `plan`, `chat {model}`, `execute_tool {tool}`; A2A (`{a2a.method.name}`) and MCP (`{mcp.method.name} {target}`, context via `_meta`) spans; Orleans ActivitySources (`Microsoft.Orleans.Application`, `.Runtime`, `.Lifecycle`, `.Storage`, `.DurableJobs`) with `AddActivityPropagation()`, which Aspire's Orleans integration turns on, and whose background calls, such as the routing tables' long polls, make traces of their own (P1-11). Trace context travels in the CloudEvents `traceparent` extension through outbox/inbox; pub/sub fan-out uses span links; durable replays don't re-emit spans. `gen_ai.conversation.id` = session key.
- **Metrics:** GenAI (`gen_ai.invoke_agent.duration`, `gen_ai.invoke_agent.inference_calls`, `gen_ai.invoke_agent.tool_calls`, `gen_ai.client.inference.usage.*` token counters); Oagents, on the `Oagents.Runtime` meter, labeled by agent type and event type, since Orleans' metrics see one grain type for every declarative agent (from P1-06: `oagents.events.handled` by outcome and dead-letter reason, `oagents.handler.duration`, `oagents.events.age`, `oagents.client.backpressure_retries`, `oagents.dead_letters.operations`, and for ordered topics the gauges `oagents.ordered.held` and `oagents.ordered.gap_age` and the counter `oagents.ordered.gaps` by outcome; from P1-07, `oagents.ephemeral.published` and `oagents.ephemeral.dropped` by stage and reason; from P1-08, `oagents.requests.answered` by request type and outcome, `oagents.request.duration`, `oagents.request.wait`, an alarm as it nears the requests' deadline, and `oagents.requests.overdue`, the handlers that run on after their requests gave up on them; from P1-09, `oagents.schedule.occurrences` by outcome, triggered or discarded; from P1-11, `oagents.events.published` by operation, each event once however many agents get it; later activations, active turns, tool calls, pending approvals, workflow runs by status, **cost by agent/tenant/model**, budget exhaustion); Orleans (`Microsoft.Orleans` meter: inbox/outbox depth, request latency histogram, activations by `grain_type`); journal write latency/size (Orleans' `orleans-journaling-*`). Low-cardinality labels only. In Prometheus, through its OTLP receiver, `oagents.events.handled` is `oagents_events_handled_total`, labeled `oagents_agent_type`, which a test checks in CI (P1-11).
- **Logs:** structured `ILogger` → OTLP → Loki, correlated by trace id; replay-safe logging. A handling's span is current in its handler, so its logs, the runtime's too, carry its trace (P1-11).
- **Pipeline:** OTel SDK → OTel Collector (k8s attributes, tail sampling, redaction) → Prometheus/Tempo/Loki → Grafana. Spike S4 ran the metrics leg with no scrape targets: silos push OTLP to the Collector, which forwards it to Prometheus's OTLP receiver, and resource attributes such as the pod name become labels.
- **Shipped assets:** Grafana dashboards (Overview, Agents, LLM usage & cost, Tools & MCP, Workflows & HITL, Messaging & backpressure, Orleans cluster, Journal storage) and `PrometheusRule` alerts (dead letters, stalled runs, approval SLA breaches, budget exhaustion spikes, error rates, journal write failures).
- **Content:** prompt/completion capture off by default, opt-in per agent with redaction. The access-controlled journal — not telemetry — is the system of record for content.
- **DevUI:** per-agent/session event timeline from journals, durable execution trees, approve/deny, dead-letter redrive, "what-if" replay against a new definition version.

---

## 11. Security and governance — minimum bar for v1

1. Authenticated identity on every entry point and every agent-to-tool call; tenant isolation enforced in routing and storage.
2. Authorization policies for invoke/publish/subscribe/tool use; RBAC for definitions.
3. Tool approval policies with durable approvals, timeouts and escalation; journaled decisions.
4. Egress allowlists for HTTP/MCP/A2A; discovery vs invocation consent for MCP tools.
5. Budgets (tokens, cost, turns, time) at agent, session and tenant level.
6. Prompt-injection hygiene (untrusted-content marking; no privileged tool calls from untrusted content without approval); content-safety middleware hook.
7. PII protection in journals (crypto-shredding, field encryption) and redacted telemetry.
8. Definition admission pipeline (§7.2); no code loading from definitions; sandboxed code execution.
9. Supply chain: signed images, SBOMs, pinned dependencies.

---

## 12. Testing and developer experience

- `Oagents.Testing` ([guide](testing.md)): a test cluster on Orleans' in-process one, whose silos share an in-memory journal store that records every write (P1-12):
  - the events that the agents' inboxes accept, which a test waits for, and the entries of each agent's journal, with the state that each changes;
  - faults: deliveries withheld, journal writes failed, and silos killed or stopped where an agent is active;
  - durable time, which is the agents' time (Durable Jobs, durable messaging and durable tasks), on a fake clock that only the test advances, while everything else, Orleans' own work included, stays on real time, so a retry, a scheduled event or a gap timeout happens once the test reaches its time, and never before;
  - the measurements of Oagents' instruments.

  A `FakeChatClient` answers from scripts, and records the requests it gets: for tests, and for an application's deterministic mode, such as the marketing sample's. A script answers in order; a script for the requests that match a condition, such as one agent's, answers them first. A function answers from the request alone, so a request gets the same answer whichever silo, process or attempt it comes to, as a deployment's deterministic mode needs. It answers as a model does: asynchronously, each request with a copy of its answer, streaming a word at a time among its other contents, and failing a conversation that a provider would reject, with a tool call that its result doesn't follow. A `ReplayChatClient`, which replays a turn's recorded model and tool steps from its journal, comes with the turn engine that records them (P2-02).

  `EventTypeSchemas.Verify` checks event types' schemas against the revisions of them that the source tree records, both ways, and records new revisions when told to, never in CI (P1-04, [guide](event-types.md#the-compatibility-check)). A copy of a cluster's journals, saved in the source tree, recovers in a later build's cluster, as of when it was copied, so that a test checks that each release recovers the journals that earlier ones wrote, with their pending work (P1-04, [guide](testing.md#journals-to-recover)).
- **The chaos test** ([guide](chaos.md)): spike S4's disruption scenarios on the product (P1-15). On kind, sources send numbered events to ten sinks and publish them to ledgers, 165,000 deliveries a scenario, while the silos are rolled, drained, killed with SIGKILL and frozen; every sink and ledger must tally each event exactly once, and no agent may keep a dead letter. It runs each night in CI.
- **Real-model acceptance:** scripted and replayed runs assert exact outcomes and gate PRs. Real-model runs cannot, so they assert invariants, and an LLM judge built on `Microsoft.Extensions.AI.Evaluation` grades a per-scenario rubric; they run locally, on a schedule and on AKS, never as a PR gate.
- Templates (`dotnet new oagents-app`, `oagents-agent`), Aspire integration, Orleans durable-task analyzers + Oagents analyzers: names, agent classes, handlers, subscriptions and agents' state (P1-03), and later determinism. Oagents' diagnostics, from its source generator and analyzers, are documented in [`diagnostics.md`](diagnostics.md).
- Samples: the **marketing sample is the canonical end-to-end sample** (see §14.1); the other legacy samples (support-center, gh-flow) are optional later ports. Further showcases worth adding later: **entity agents at scale** (1M customer agents).

---

## 13. From today's Oagents

| Keep | Change |
|---|---|
| Agents as grains; event-driven by default; session-keyed instances | Typed CloudEvents envelope instead of `Dictionary<string,string>` |
| Choreography samples; router (Dispatcher) pattern | Subscription routing instead of "every agent gets every event" |
| | `Microsoft.Extensions.AI` instead of Semantic Kernel |
| | Journaled state + durable messaging instead of whole-state writes and fire-and-forget streams |
| | `net11.0`, Orleans 10.x; drop the Dapr variant |

A migration guide and a `LegacyEvent` payload (type + dictionary) ease porting.

---

## 14. Roadmap (indicative — the detailed plan comes after §15)

| Phase | Scope | Exit criteria |
|---|---|---|
| **0 · Decisions & spikes** | ADRs for §15; repo restructure; build infra (`net11.0`, central package management, pinned Orleans nightly feed). Spikes: **S1** durable agent turn (kill a pod mid-turn → resume without repeating model or tool calls; cancel a running turn); **S2** pub/sub over outbox/inbox vs NATS JetStream transport (throughput, latency, ordering); **S3** streaming drafts → SSE/AG-UI with resume; **S4** Orleans on kind with downward-API config + Redis/PostgreSQL membership + KEDA on inbox depth + rollout/drain settings; **S5** YAML agent → generic grain with version pinning; **S6** CEL vs Power Fx in .NET; **S7** MAF durable-extension parity: re-implement its HITL, long-running tool and reliable-streaming scenarios on the S1 prototype | Go/no-go on Orleans.Durable (D1); performance baseline; ADRs accepted |
| **1 · Core runtime** | Abstractions, agent base grain, source generator, subscription registry + routing tables, durable transport, RPC, schedules, journaled state + versioned state schemas/fixtures, interceptors, OTel baseline, testing kit v1, Aspire local dev | Marketing sample stage 1 passes the golden scenario; chaos test (pod kills) loses/duplicates no events |
| **2 · AI agents** | `ChatAgent` + turn engine, tools (functions, MCP, agent-as-tool, long-running), approvals, history/compaction/retention, context providers, structured output, budgets, streaming drafts, gateway HTTP/SSE, MAF bridge | Marketing sample stage 2 (real models, streaming, approvals); crash-resume and cancellation of turns verified; MAF durable-extension agent scenarios pass with stronger guarantees |
| **3 · Workflows & autonomy** | Durable workflow engine (code + graph), pattern library, human tasks, autonomous agent loop, schedules | Marketing sample stage 3 (campaign workflow, autonomous community manager); MAF durable-extension workflow scenarios pass |
| **4 · Declarative & dynamic** | Schemas/models for all kinds, journaled registry, versioning/rollout, validation/admission/eval gate, `DeclarativeAgent`, interpreter, CLI, Oagents MCP server, MAF YAML import | Marketing sample stage 4: fully declarative, and a coding agent extends it at runtime |
| **5 · Kubernetes platform** *(starts alongside Phase 1)* | Helm, operator + CRDs + webhooks, KEDA, NetworkPolicies, workload identity + agent tokens, agentgateway integration, agent-sandbox integration, dashboards + alerts, upgrade/drain runbooks, chaos tests | Marketing sample runs on kind with one command and deploys to AKS with `azd up`, with autoscaling, policies and dashboards |
| **6 · Interop & multi-language** | A2A 1.0 server/client (signed agent cards from definitions), OpenAI Responses + AG-UI endpoints, agents exposed via MCP, kagent interop, worker protocol v1 (A2A-first) + Python worker prototype, AsyncAPI export | An external A2A agent (e.g., from kagent) and a Python worker take part in the marketing campaign |

**Phase 0 is complete.** The [Phase 0 review](04-phase-0-review.md) decided go on D1, and the [performance baseline](performance-baseline.md) is the reference that later phases measure against.

Docs, samples, performance and chaos testing, and security reviews are part of every phase.

### 14.1 The canonical sample: marketing, end to end

The legacy marketing sample (Writer, Auditor, GraphicDesigner and CommunityManager collaborating on a campaign behind a live UI) is the single end-to-end sample used to build and test vNext. Its golden scenario — brief → draft → audit and revision → image → social post, each step visible in the UI — is the acceptance test of every phase, and runs in CI in a deterministic mode (scripted, later replayed, model responses; no model keys needed).

| Stage | Phase | The sample gains |
|---|---|---|
| 0 | P0 | Golden scenario, typed event catalog, deterministic test mode, end-to-end harness |
| 1 | P1 | Code-defined agents on the core runtime: typed events, subscriptions, durable delivery, journaled state; Aspire locally |
| 2 | P2 | Real models, image generation tool, streaming to the UI, approval before publishing, budgets and costs |
| 3 | P3 | Campaign as a durable workflow; autonomous community manager with scheduled follow-ups |
| 4 | P4 | Fully declarative; a coding agent adds an agent at runtime |
| 5 | P5 | **One command on kind; `azd up` to AKS** — dashboards, autoscaling, policies, workload identity |
| 6 | P6 | AG-UI front end; an external A2A agent and a Python agent join the campaign |

**End goal:** when the backlog is complete, the marketing sample runs locally on kind and deploys to AKS.

---

## 15. Decisions to make together

Each decision is recorded as an ADR in [`adr/`](adr/README.md), numbered after its ID (ADR-0001 records D1). Decided items are **Accepted**, and the recommended defaults are **Proposed**.

**Decision log (2026-12-02; D1's go/no-go on 2026-12-03):**

| ID | Decided |
|---|---|
| **[D1](adr/0001-durable-first.md)** | ✅ **Durable-first** — `net11.0` + `Microsoft.Orleans.Durable` behind a thin Oagents seam; **go** after the [Phase 0 review](04-phase-0-review.md) of spikes S1–S7, which also records when to reopen it and what the stable-first fallback (D1-b) would take |
| **[D3](adr/0003-mei-core-and-maf-bridge.md)** | ✅ **Core on `Microsoft.Extensions.AI`** + bidirectional MAF bridge |
| **[D6](adr/0006-expression-language.md)** | ✅ **CEL for every expression**, evaluated by Celly behind an Oagents interface; MAF's Power Fx is translated on import; spike S6 ([findings](../../spikes/S6-Expressions/FINDINGS.md)) |
| **[D12](adr/0012-cel-policies.md)** | ✅ **Built-in CEL policies at runtime**, on the engine of D6; Kyverno or OPA optional at admission; spike S6 confirmed the .NET engine |
| **[D7](adr/0007-definition-registry-and-crds.md)** | ✅ **In-cluster registry is runtime truth**; CRDs as the Kubernetes authoring surface; policy-gated API for dev and coding agents |
| **[D16](adr/0016-package-naming.md)** | ✅ **`Oagents.*`** package naming |
| **[D14](adr/0014-explicit-turn-engine.md)** | ✅ **Explicit turn engine** on `Microsoft.Extensions.AI` types, each model and tool call a recorded step; confirmed by spike S1 ([findings](../../spikes/S1-DurableTurn/FINDINGS.md)) |
| **[D20](adr/0020-event-type-names.md)** | ✅ **Event type names: reverse-DNS prefix + major version** — `com.contoso.marketing.article.drafted.v1`; Oagents' own events `io.oagents.*` (settled in the review of [#120](https://github.com/microsoft/project-oagents/pull/120)) |
| **[D4](adr/0004-per-topic-transports.md)** | ✅ **Per-topic transports, `durable` default**, with contained handler failures, backpressure as an alarm and payload-once fan-out; `stream` on Oagents' own NATS JetStream integration rather than the alpha provider (P1-07); the journal tap on a stream of its own, with every event that agents' turns commit, in JSON (P1-07); `ephemeral` on core NATS, released once the publisher's turn commits and journaled by no one but an accepting subscriber (P1-07); spike S2 ([findings](../../spikes/S2-Messaging/FINDINGS.md)) |
| **[D15](adr/0015-topic-ordering.md)** | ✅ **Unordered default, `ordered: true` opt-in** (sequence numbers + journaled reorder buffer + gap timeout); confirmed by spike S2 ([findings](../../spikes/S2-Messaging/FINDINGS.md)) |
| **[D5](adr/0005-json-schema-first.md)** | ✅ **JSON Schema-first payloads**: each event type's schema generated from its JSON contract, and its id in every event's `dataschema`; confirmed by the schema compatibility suite (P1-04, [guide](event-types.md)) |
| Others | No objections raised; the recommendations below stand as proposed defaults (Proposed ADRs) until revisited |

| ID | Decision | Options | Recommendation |
|---|---|---|---|
| **[D1](adr/0001-durable-first.md)** | Durable substrate and target framework | (a) **Durable-first:** `net11.0` + `Microsoft.Orleans.Durable` (alpha, nightly feed until published) behind a thin seam · (b) **Stable-first:** `net10.0` LTS + stable Orleans 10.4 (`IPersistentState`/`JournaledGrain`, streams) + our own inbox/outbox and workflow engine (or Temporal), migrate later · (c) **Hybrid:** core multi-targets `net10.0;net11.0` on stable primitives; durable features in a `net11.0`-only package | **(a)**, gated by the Phase-0 go/no-go. It is the only option where "durable by default" is cheap and the API is shaped once — and Oagents can be Orleans.Durable's flagship design partner. (b) is the safer bet the landscape research leaned towards, but means building and later discarding a parallel durability stack; (c) doubles transports/state implementations and weakens durable-by-default |
| **[D2](adr/0002-release-alignment.md)** | Release alignment | (a) Oagents previews on `net11.0` in lockstep with Orleans.Durable previews; 1.0 GA on .NET 12 LTS (Nov 2027) once Orleans.Durable is stable · (b) GA on `net11.0` (STS, supported to 2028-11) | **(a)** |
| **[D3](adr/0003-mei-core-and-maf-bridge.md)** | Relationship with MAF | (a) M.E.AI-only core + bidirectional MAF bridge · (b) build agents on MAF `AIAgent`/`ChatClientAgent` | **(a)** |
| **[D4](adr/0004-per-topic-transports.md)** | Default event transport | durable outbox/inbox · Orleans persistent streams · per-topic choice | **Per topic, `durable` default**; NATS JetStream as the external `stream` backbone on Kubernetes (Event Hubs on Azure) |
| **[D5](adr/0005-json-schema-first.md)** | Payload schema language | JSON Schema-first (+ optional protobuf) · protobuf-first (AutoGen style) | **JSON Schema-first** (what LLMs, MCP, A2A and OpenAPI speak) |
| **[D6](adr/0006-expression-language.md)** | Expression language | CEL · Power Fx (MAF compatible) · JSONata/JMESPath | **CEL** (Kubernetes-aligned, portable across languages), on Celly; confirmed by spike S6 |
| **[D7](adr/0007-definition-registry-and-crds.md)** | Definition source of truth | CRDs (GitOps) · registry API · both | **Registry is runtime truth; CRDs as the K8s authoring surface; policy-gated API** for dev and coding agents |
| **[D8](adr/0008-dotnet-operator.md)** | Operator language | .NET (KubeOps) · Go (kubebuilder) | **.NET** for a single stack; revisit if limiting |
| **[D9](adr/0009-clean-break.md)** | Compatibility with current Oagents | clean break · compat shims | **Clean break** + migration guide |
| **[D10](adr/0010-drop-dapr-variant.md)** | Dapr variant | keep · drop | **Drop** |
| **[D11](adr/0011-journal-storage.md)** | Journal storage for on-prem K8s | Redis · S3-compatible · contribute a PostgreSQL provider | **S3-compatible + Redis now; contribute PostgreSQL** |
| **[D12](adr/0012-cel-policies.md)** | Policy engine | built-in CEL `AgentPolicy` · external OPA/Cedar | **Built-in CEL at runtime**; Kyverno/OPA optional for admission |
| **[D13](adr/0013-v1-pattern-scope.md)** | v1 pattern scope | everything · focused subset | **Sequential, Concurrent, Router, Handoff, Group chat, Reviewer, Planner/Magentic** |
| **[D14](adr/0014-explicit-turn-engine.md)** | Turn engine | explicit Oagents loop · M.E.AI `FunctionInvokingChatClient` | **Explicit loop** (per-step journaling, approvals, budgets) using M.E.AI types |
| **[D15](adr/0015-topic-ordering.md)** | Topic ordering | unordered default + opt-in ordered · always ordered | **Unordered default, `ordered: true` opt-in** |
| **[D16](adr/0016-package-naming.md)** | Naming and packaging | `Oagents.*` · `Microsoft.Oagents.*` · new name | **`Oagents.*`** |
| **[D17](adr/0017-agent-identity.md)** | Agent identity | (a) runtime-minted short-lived signed tokens with agent + on-behalf-of user claims; SPIFFE/`podCertificate` for pod mTLS · (b) a SPIFFE identity per agent type (SPIRE registrations) · (c) pod identity only | **(a)** — a pod hosts many agents; track the IETF/WIMSE agent-identity drafts |
| **[D18](adr/0018-ecosystem-integration.md)** | Ecosystem stance (kagent, Agent Substrate, agentgateway, agent-sandbox) | integrate · build equivalents | **Integrate:** agentgateway for LLM/MCP/A2A policy, agent-sandbox/Substrate for code execution, A2A interop with kagent (evaluate a kagent Harness). Build only the durable runtime + operator |
| **[D19](adr/0019-maf-workflow-compatibility.md)** | MAF workflow compatibility | (a) none · (b) import MAF YAML only · (c) also execute MAF `Workflow` graphs durably on Orleans (an `IWorkflowExecutionEnvironment` on Durable Tasks — what the durable extension does on Durable Task) | **(b) in Phase 4; evaluate (c) in Phase 6** — keep the workflow engine's model compatible with typed executor graphs |
| **[D20](adr/0020-event-type-names.md)** | Event type names | (a) short: `claims.submitted.v1` · (b) reverse-DNS: `com.contoso.claims.submitted.v1` · (c) unversioned type, version only in `dataschema` | **(b)** — CloudEvents says `type` SHOULD carry a reverse-DNS prefix; names stay unique when events cross organizations (A2A, journal tap, other languages); journals store type names, so the convention is fixed before anything is journaled |

---

## 16. Risks and mitigations

| Risk | Mitigation |
|---|---|
| Orleans.Durable is alpha, `net11.0`-only, not yet on NuGet (consolidated 2026-11-21; Durable Tasks landed 2026-11-20); APIs and formats may change | A narrow surface of Orleans.Durable in application code; a pinned nightly, upgraded deliberately; go after the [Phase 0 review](04-phase-0-review.md), with its conditions and its triggers to reopen D1; upstream issues filed (P0-10); the fallback (D1-b) documented in the review |
| Durable messaging gives no ordering guarantee | Order-tolerant handlers by default; opt-in ordered topics (sequence numbers + journaled reorder buffer + gap timeout), validated in S2 |
| A handler exception in Orleans durable messaging dead-letters every message due with it; backpressure collapses throughput (spike S2) | The dispatcher contains handler failures (delayed self-sent retries, then a dead letter for that message alone); backpressure as an alarm and a KEDA signal; upstream issues filed (P0-10) |
| The Orleans NATS JetStream provider is alpha: silent loss of rejected publishes, stalls, slow crash recovery, no dead letters, no replay (spike S2) | `durable` default; `stream` on Oagents' own JetStream integration over NATS.Net (P1-07), which acknowledges an event once a dispatcher's inbox has it, retries refusals from the publisher's outbox, and quarantines what the cluster can't take; the journal tap on a NATS.Net stream of its own |
| Streaming through drafts: a reader can miss a draft's last fragments, and an Orleans client learns that a silo died only after the response timeout (spike S3) | The committed message is authoritative, and clients replace fragments with it; reads carry keep-alives, and the gateway reads again after a silence limit; upstream issues filed (P0-10) |
| A node that stops answering is declared dead only after a minute by default, and stalls senders' outboxes meanwhile, even for receivers on healthy silos (spike S4) | Tighter failure detection, chosen under load on AKS (12 s measured on kind); alerts on outbox depth and delivery age; upstream issues filed (P0-10) |
| Scaling on backlog adds silos that don't help, because activations stay on their silos and agents drain at their own pace (spike S4) | Scale on saturation signals; inbox depth and age as alerts; measure rebalancing on AKS (P5-03) |
| Journal durability and capacity are the store's: Redis with AOF every second can lose the last second of writes if Redis crashes, and it holds every journal in memory (spike S4) | Managed or replicated Redis with persistence, a lower compaction threshold and `maxmemory` with `noeviction`; Blob/S3 journals for large deployments (ADR-0011) |
| Journal growth (large LLM outputs, long conversations, and an inbox record per message received, kept for 7 to 14 days by default: spike S4) | Snapshots, trimming with summaries, claim-check offload, archival tiering, retention policies; a deduplication window sized to the outbox retry timeout |
| LLM non-determinism vs replay | Record every model/tool step; never re-call on replay; `GetVersion` for code changes; analyzers |
| A signal stays open after its deadline: while a task runs on, such as an escalating approval, a late answer is accepted and never read. A signal recorded before the deadline can also lose the race to it (spike S7) | The approval and human-task API closes requests at their deadline and rejects answers to closed ones; a request closes in a step that honours a decision the API took; escalations wait for a new occurrence; upstream issues filed (P0-10) |
| Hot agents/partitions (popular singletons) | Sharded keys, stateless workers for reads, rate limits, placement |
| Security of runtime-generated agents | Admission pipeline, no code loading, approvals, sandboxed execution, per-agent identity; definitions refuse YAML that can expand or name types to build (spike S5); expressions are bounded by a cost estimate at registration, and by an iteration budget and a deadline at evaluation, and deep nesting is rejected rather than overflowing a stack (spike S6) |
| The .NET CEL engine is young: Celly is five months old and has one maintainer, and spike S6 found four issues in it | An Oagents interface over it; a pinned version; cel-spec's conformance suite and S6's corpus in CI, which it passes in Oagents' environment (P1-10); corrections in that environment for two of the issues, and upstream fixes (P0-10); a fork if needed; Cel.NET, which passes the corpus, as a fallback (ADR-0006) |
| YAML means different things to YAML 1.1 and 1.2 parsers, so a definition can change meaning across languages (spike S5) | YAML 1.2 core schema, stated in the format's specification; canonical JSON as the exchange format; schema errors that suggest quoting |
| Orleans' JSON journal escapes every non-ASCII character, so conversations in other languages take up to three times their size in the journal (spike S5) | Upstream issue filed (P0-10); budget journal size for it meanwhile |
| Scope creep / overlap with MAF | Focus on the runtime; reuse M.E.AI; bridge MAF instead of re-implementing it |
| Ecosystem overlap (kagent/Agent Substrate, Dapr Agents, MAF durable extension) | Differentiate on durable, event-sourced, stateful execution; integrate via A2A/MCP and Kubernetes components |
| Fast-moving standards: OTel GenAI conventions in Development, A2A .NET SDK prerelease, MCP stateless spec | Pin versions; isolate protocol adapters in separate packages; conformance tests |
| Service mesh interference with Orleans' long-lived TCP | Orleans TLS for silo-to-silo; exclude Orleans ports from mesh interception unless validated |
| Operational complexity on Kubernetes | Operator + Helm defaults following Orleans rollout guidance, runbooks, dashboards/alerts shipped, chaos tests in CI |

---

## 17. Next steps

1. Phase 0 is complete: the [Phase 0 review](04-phase-0-review.md) decided go on D1. Phase 1 (the core runtime) starts, with Phase 5 (Kubernetes) alongside, and the marketing sample's stage 1 (PM-02) as its acceptance test.
2. Remaining decisions default to the recommendations in §15 unless you revisit them; each Proposed ADR names the item that confirms it.
3. The backlog lives in [`03-implementation-plan.md`](03-implementation-plan.md), the decisions are recorded as ADRs in [`adr/`](adr/README.md), and the [performance baseline](performance-baseline.md) is the reference that later phases measure against.
4. Keep marking up anything you disagree with: this plan stays a draft for iteration.
