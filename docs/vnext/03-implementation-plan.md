# Oagents vNext — Implementation Plan & Backlog

> **Status:** Draft v0.37 · **Date:** 2026-12-08 · v0.2 makes the marketing sample the canonical end-to-end sample (epic PM); v0.3 adds decision D20 (event type names) and the sample's escalation variant and real-model rubric; v0.4 folds in spike S1 (P0-10, P1-04, P2-03); v0.5 folds in spike S2 (P0-06, P0-10, P1-06, P1-07); v0.6 folds in spike S3 (P0-06, P0-10, P2-10, P2-11, P6-02); v0.7 folds in spike S4 (P0-10, P1-06, P1-15, P2-11, P5-01, P5-03, P5-04, P5-08, P5-09, PM-06); v0.8 folds in spike S5 (P0-10, P1-01, P1-02, P4-01, P4-02, P4-03, P4-04, P4-06, P4-07, P4-08, P5-08, PM-05); v0.9 folds in spike S6 (P0-10, P1-10, P3-02, P4-01, P4-03, P4-05, P4-07, P4-08, PM-04, PM-05); v0.10 folds in spike S7 (P0-10, P2-03, P2-06, P2-07, P2-10, P2-14, P3-01, P3-05, P3-09), and backlog items are issues from the start; v0.11 records the Phase 0 review (P0-10): the epic's exit criteria follow the ADR process, P1-02 keeps application code's Orleans.Durable surface narrow, PX-03 starts from the performance baseline, and the conventions add Orleans upgrades and the baseline; v0.12 records what P1-02 built and what it leaves to P1-03, P1-05, P1-06, P1-08 and P1-12; v0.13 records P1-05's routing: tables that every silo and client follows by long poll, and tenant-scoped keys (P1-03, P1-10); v0.14 splits P1-06 in two parts and records the first: handler failures contained in place or by a restart, retry policies, dead letters and redrive, metrics and the transport's defaults (P1-03, P1-06, P1-11); v0.15 records the second: events journaled once for all their receivers, identities checked where events are staged, and ordered topics (P1-06, P1-11); v0.16 splits P1-03 in two parts and records the first: event types and subscriptions declared with attributes, which a source generator registers for each assembly, and every process adds for the agents it finds; JSON Schemas move to the event-type registry (P1-03, P1-04); v0.17 records the second part of P1-03: analyzers for names, agent classes, handlers, subscriptions and agents' state; v0.18 splits P1-12 in two parts and records the first: the test cluster, its recorders, faults and fake time; the replay chat client moves to the turn engine, whose journaled steps it replays (P1-12, P2-02); v0.19 splits P1-07 in two parts and records the first: stream topics on Oagents' own NATS JetStream integration, published straight from clients and through agents' outboxes, dispatched once to each subscriber, ingress from producers outside the cluster, and a quarantine (P1-07); v0.20 splits P1-07's second part in two, and records the journal tap: every event that an agent's turn commits, through its outbox, in structured JSON; the `ephemeral` transport moves to a third part, which chooses its transport, since broadcast channels don't reach clients (P1-07); v0.21 records the third part: ephemeral topics on core NATS, which agents publish once their turns' journal writes are durable, without journaling them, and clients publish and watch, best effort (P1-07); v0.22 records P1-13: the Aspire hosting integration, on Aspire 17, and a starter app that PX-04 makes the template (P1-13, PX-04); v0.23 splits P1-08 in two parts and records the first: asks, which agents answer from their state between their events' turns, read-only and at most once, with deadlines and cancellation, and request types that the source generator registers; durable child calls wait for P2-03, and PM-02's harness asks the campaign board (P1-08, PM-02); v0.24 splits PM-02 in two parts and records the first: the marketing agents on the core runtime, a deterministic model that answers them from the scenario files, and the in-process target, whose end-to-end tests check that a silo's crash loses and duplicates no event (PM-02); v0.25 splits PM-02's second part in two, and records it: the sample's silo, API and Aspire AppHost, and the `Aspire` target, which CI runs; the UI moves to a third part (PM-02); v0.26 records the third part: the campaign board publishes its view on an ephemeral topic, in the session of the campaign's request, which the API's SignalR hub relays to the legacy front end, and the AppHost runs the front end (PM-02); v0.27 splits P1-04 in two parts and records the first: the event-type registry, whose schemas come from payloads' JSON contracts and whose content-named ids events carry as their `dataschema`; the schema compatibility suite, which checks each schema both ways against every revision that the source tree records, and which the marketing sample runs in CI; and journals that name no CLR type. Versioned types with upcasters, state migrations, the journal's compatibility fixtures, request types' response schemas and schema generator versions move to the second part (P1-04); v0.28 splits P1-04's second part in two, and records it: upcasters, which an event type's next version declares (`IUpcastFrom`), the source generator registers with the earlier versions' event types, and the runtime applies where it dispatches; request types' response schemas, which the compatibility suite checks too; and schema generator versions. State migrations and the journal's compatibility fixtures move to a third part (P1-04); v0.29 splits P1-04's third part in two, and records it: the journal's compatibility fixtures, journals with work pending in every piece of state that Oagents journals, in both of Orleans' journal formats, snapshotted or not, which each build recovers: its own, those that earlier builds recorded, recorded anew when the shape of what a build writes changes, and a later release's; versioned schemas of what Oagents journals, and state migrations, move to a fourth part (P1-04); v0.30 splits P1-04's fourth part in two, and records it: state versions, which agent classes migrate their state to as agents activate, from an earlier version's state that they keep under its old name, and which an earlier release doesn't run; versioned schemas of agents' state, Oagents' and applications', move to a fifth part, and placement and bulk migration for rollouts to P5-09 (P1-04, P5-09); v0.31 records P1-04's fifth part: the JSON Schemas of agents' state, which the source generator records from agent classes, by constant names, a silo's `IAgentStates` generates from its journal's contracts, and `AgentStateSchemas` checks against their recorded revisions; Oagents records its own components' state, and the marketing sample its agents' (P1-04); v0.32 splits P1-09 in two parts and records the first: schedules that agents set and cancel in their handlers, one-shot and cron, in time zones and across daylight saving time, journaled with the agent's state and chained by one wake-up per agent, whose occurrences agents handle as events, and which they can cancel until they handle them; schedules that agent classes declare move to a second part (P1-09); v0.33 records the second part: schedules that agent classes declare with `[Schedule]`, which the source generator registers, and every agent of the class keeps from its first activation, as the release that it runs declares them, and analyzers for declarations that the generator or the runtime would refuse (P1-09); v0.34 splits P1-10 in two, and records its first part: the expression engine, `Oagents.Expressions`, CEL on Celly behind `IExpressionEvaluator`, with variables typed by their JSON Schemas, Kubernetes' list functions, an iteration budget and a deadline on every evaluation, and cel-spec's conformance suite and spike S6's corpus in CI; the interceptors and `AgentPolicy` move to a second part (P1-10); v0.35 records the second part: interceptors that let what agents and clients publish, send and ask, and what agents receive, through, change it, drop it or deny it, and `AgentPolicy` rules in CEL on those operations and on subscriptions, which fail closed and bind only what they read, with tenant isolation among them, and their cost benchmarked (P1-08, P1-10); v0.36 records P1-11: Oagents' spans, whose trace context travels in events' `traceparent`, so a chain of events across agents is one trace, `oagents.events.published`, Orleans' meters and sources, metrics read back from Prometheus in CI, the journal writes' spans left to Orleans.Durable, and the semantic conventions pinned (P1-11); v0.37 records P1-15: the chaos test, spike S4's disruption scenarios on the product, in which each of 165,000 deliveries between agents takes effect exactly once while kind's silos are rolled, drained, killed and frozen, nightly in CI (P1-15, P5-09)
> **Inputs:** [`02-design-plan.md`](02-design-plan.md) (design, decisions D1–D20), [`01-analysis.md`](01-analysis.md)
> This file is the source of truth for the backlog in the GitHub project [Oagents vNext](https://github.com/orgs/microsoft/projects/2585). Each `## EPIC` and each `###` entry is an issue on the project, kept outside this repository, whose title starts with its stable key (e.g. `P1-06 · …`); "Depends on" refers to those keys.

## Conventions

- **Branching:** all vNext work merges into the `vNext` integration branch (cut from `main` at `f877baa`); every PR targets `vNext`, not `main`.
- **Canonical sample:** the marketing sample is the single end-to-end sample used to build and test vNext (epic PM). Every phase's exit criteria include the sample's next stage; the end goal is the sample running locally on kind with one command and deploying to AKS.
- **Project fields:** every item has **Phase** (`P0`–`P6`, `PX`), **Kind** (`Epic`, `Task`, `Spike`, `ADR`) and **Area** (its primary area); group the board by Phase for a milestone-style view. Canonical-sample items carry the phase they are delivered in (`Phase:` line).
- **Issues:** each item's issue carries the labels on its `Labels:` line plus `vnext` and its phase label (`phase-0` … `phase-6`, `cross-cutting`; epics also `epic`) and the matching milestone (`vNext P0 — Decisions & spikes`, …), and is a sub-issue of its epic.
- **Area labels:** `area:runtime`, `area:ai`, `area:workflows`, `area:declarative`, `area:k8s`, `area:observability`, `area:interop`, `area:security`, `area:devex`, `area:docs`; plus `spike` and `adr` where relevant.
- **Design references** (`Design: §4.3`) point to sections of `02-design-plan.md`.
- **Decision records:** architecture decisions are ADRs in [`adr/`](adr/README.md), numbered after their decision IDs (ADR-0020 records D20); cite them as ADR-NNNN.
- **Orleans upgrades:** the pinned nightly build is upgraded deliberately, in a pull request of its own that runs the whole solution, the spikes included, and the kind workflow ([Phase 0 review](04-phase-0-review.md#3-conditions-of-the-go)); its journal fixtures check that the new build recovers the old one's journals, and it records the new build's if their shape changed ([journals](journals.md#upgrading-orleans)).
- **Performance:** an item that productizes a path the [performance baseline](performance-baseline.md) measured runs the same scenario on the product and compares.
- **Definition of done** for every task: code + tests (unit and, where relevant, integration on the in-process test cluster), OTel instrumentation for new runtime paths, docs/samples updated, no new analyzer warnings, and the canonical sample's current stage still green.
- **Sequencing:** Phase 0 gates everything (D1 go/no-go). Phase 5 (Kubernetes) starts alongside Phase 1 so every feature is exercised on a real cluster in CI.

<!-- BACKLOG:START -->

## EPIC PM · Canonical sample — Marketing, end to end
Labels: cross-cutting
Phase: PX

The legacy marketing sample — Writer, Auditor, GraphicDesigner and CommunityManager collaborating on a campaign behind a live UI — is the single end-to-end sample used to build and test Oagents vNext. It grows with every phase (each stage below is part of that phase's exit criteria), and its golden scenario runs in CI in a deterministic mode (scripted or replayed model responses, no model keys needed).

**End goal:** when the backlog is complete, the marketing sample runs locally on kind with one command and deploys to AKS with `azd up`.

**Exit criteria**
- [ ] Golden scenario green in CI on kind (deterministic mode)
- [ ] One-command local install on kind
- [ ] `azd up` deploys the sample to AKS, where the golden scenario passes with a real model

### PM-01 · Canonical marketing scenario and end-to-end acceptance harness
Phase: P0
Labels: area:devex
Depends on: P0-01
Design: §12, §14

Pin down what "the marketing sample works" means before building it.

**Scope**
- `samples/marketing/SCENARIO.md`: the golden journey (brief → Writer drafts → Auditor reviews → Writer revises, bounded rounds → GraphicDesigner image → CommunityManager social post → UI shows each step) and the additions per stage (approval before publishing, campaign workflow, scheduled follow-ups, runtime-added agent, external agents).
- Typed v1 event catalog replacing the legacy `EventTypes` enum and dictionary payloads; each agent's responsibilities and subscriptions.
- Deterministic test mode: scripted model responses (later replayed from journals) and a placeholder image, so CI needs no model keys.
- `samples/marketing/tests` end-to-end harness with pluggable targets: in-process cluster, Aspire, kind, AKS.

**Acceptance criteria**
- [ ] Scenario and event catalog reviewed
- [ ] Harness runs in CI (scenario steps skipped until PM-02 lands)
- [ ] Stage table maps PM-02 … PM-08 to the phase exits

### PM-02 · Stage 1: marketing sample on the core runtime
Phase: P1
Labels: area:devex, area:runtime
Depends on: PM-01, P1-06, P1-08, P1-12, P1-13
Design: §4, §12

The legacy choreography on vNext: typed events, subscriptions, durable delivery and journaled state. It ships in three parts: the first, the agents, run in-process by the acceptance tests; the second, the hosts, the API and Aspire; the third, the UI.

**Scope**
- Agents (part 1): Writer, Auditor, GraphicDesigner and CommunityManager as code-defined agents keyed by campaign, and the campaign board, which folds the campaign's events into its view and answers `GetCampaign`, an ask (P1-08), with it. Topic subscriptions replace "every agent gets every event" and the `NOTFORME` prompt trick. Agents ask an `IChatClient` first, then change their journaled state and publish, and change nothing for an event that they handled already: a revision is audited once, the image and the post are made once, and only the audit of the writer's latest revision counts. The board fails the agents' events that arrive before the user's request, which comes another way, and the runtime retries them. The contracts register their event types with `[EventType]`, in a public JSON context that every process uses.
- Scripted model responses (part 1; no AI layer yet): `ScriptedModel`, a `FakeChatClient` (P1-12) that answers each agent from the scenario files' scripts, by its instructions and by the brief or the revision that the request is about, the same on every silo and at every attempt; a request that no scenario answers fails permanently.
- The `InProcess` target (part 1): two silos in the test's process, whose model takes half a second to answer, so the durability variant kills the writer's silo while it revises. It records the events that the agents accept, so each end-to-end test checks that each event reached each of its consumers once.
- Hosts and Aspire (part 2): a silo that hosts the agents with the deterministic mode's model, which takes a second to answer, as a model does (`Marketing:ModelLatency`); the API, an Orleans client, with `POST /api/campaigns` and `GET /api/campaigns/{campaignId}`, which asks the campaign's board; and an AppHost on `Oagents.Aspire.Hosting`, with Redis for the membership and the journals, two silos and the API. The `Aspire` target goes through the API, and stops one of the two silos for the durability variant; the API's own test checks its `400` and `404`. CI runs the end-to-end and API tests on Aspire too.
- The UI (part 3): the legacy Next.js front end, kept working with as few changes as it needs, which the AppHost runs (`Aspire.Hosting.JavaScript`). The campaign board is the UI bridge, as SCENARIO.md's cast has it: each time its view changes, it publishes the view, `CampaignViewUpdated`, on an ephemeral topic, on NATS, with the session of the request that started the campaign, which every event of the campaign carries. The API's SignalR hub keeps the legacy protocol: a page joins its session, and each message it sends is a new campaign's brief, published in the page's session; a relay watches the updates, and sends a session's pages the messages for what each view shows that the last didn't, so a lost update shows with the next. The front end's test goes through the hub on Aspire, and CI builds the front end.

**Acceptance criteria**
- [ ] Golden scenario and its escalation variant pass in-process (part 1) and on Aspire (part 2), in CI
- [ ] Killing the silo mid-scenario loses and duplicates nothing (part 1)
- [ ] The legacy front end shows a campaign's steps as they happen (part 3)
- [ ] The front end's hub shows a page each step of each scenario's campaign, on Aspire in CI (part 3)

### PM-03 · Stage 2: real AI agents, streaming and approvals
Phase: P2
Labels: area:devex, area:ai
Depends on: PM-02, P2-03, P2-07, P2-08, P2-09, P2-10, P2-11
Design: §5, §12

The agents think for real, stream to the UI and ask before publishing.

**Scope**
- Writer, Auditor and CommunityManager become `ChatAgent`s (Azure OpenAI, OpenAI or Ollama via `ModelProvider`); GraphicDesigner calls an image-generation tool.
- Brand guidelines through a context provider (replacing the legacy Semantic Kernel memory).
- Article drafts stream to the UI through the gateway (SSE) instead of SignalR; the social post needs human approval before it is published.
- Escalated campaigns (revision limit reached) go to a person, who finalizes the last revision anyway or cancels the campaign.
- Token and cost budgets per campaign, shown on the UI's costs page; replay fixtures recorded from journals for CI.
- Real-model runs are graded against the scenario's rubric by an LLM judge built on `Microsoft.Extensions.AI.Evaluation`.

**Acceptance criteria**
- [ ] Golden scenario passes with a real model locally (invariants and rubric) and with replay fixtures in CI
- [ ] A crash mid-turn resumes without repeating model or tool calls
- [ ] The approval and escalation round-trips work from the UI

### PM-04 · Stage 3: campaign workflow and autonomous community manager
Phase: P3
Labels: area:devex, area:workflows
Depends on: PM-03, P3-01, P3-04, P3-05, P3-06
Design: §6, §12

From choreography to a durable campaign, plus an agent that acts on its own.

**Scope**
- A campaign is a durable workflow: brief → Writer ↔ Auditor reviewer loop (max rounds) → GraphicDesigner and CommunityManager in parallel → human approval → publish.
- CommunityManager becomes an autonomous agent per brand: it schedules follow-up posts with durable timers and reacts to simulated engagement events within its budget.
- The campaign's conditions are CEL (ADR-0006): spike S6's `campaign.revise`, `campaign.escalate`, `review.*` and `approval.*` cases (`spikes/S6-Expressions/Corpus/cases.yaml`), with their examples as tests.

**Acceptance criteria**
- [ ] A campaign survives restarts mid-run and waits for approval (accelerated time in tests)
- [ ] Follow-up posts fire on schedule and stop when the budget is exhausted

### PM-05 · Stage 4: declarative sample, extended at runtime by a coding agent
Phase: P4
Labels: area:devex, area:declarative
Depends on: PM-04, P4-04, P4-05, P4-07
Design: §7, §12

The same sample as versioned data, grown without a redeploy.

**Scope**
- Agents, event types, model providers and the campaign workflow defined as YAML resources.
- A coding agent uses the Oagents MCP server to add a new agent (e.g., a Translator for localized posts) and wire it into the campaign without redeploying; versioned rollout and rollback.
- Spike S5's translator (`spikes/S5-Declarative/examples`) is that agent's first definition: versions 1 and 2, pinned sessions, rollback and canary already run in its tests.
- The YAML's conditions, approval rules and mappings are CEL, typed by the event types' schemas; spike S6 measured that coding agents write them reliably (`spikes/S6-Expressions/FINDINGS.md`).

**Acceptance criteria**
- [ ] The YAML variant passes the golden scenario
- [ ] The runtime-added agent joins new campaigns while running ones stay pinned to their version

### PM-06 · Stage 5a: marketing sample on kind with one command
Phase: P5
Labels: area:k8s, area:devex, area:observability
Depends on: PM-05, P5-01, P5-02, P5-03, P5-08
Design: §9, §10, §12

The full platform and the sample on a local Kubernetes cluster.

**Scope**
- One command (`samples/marketing/deploy/kind/up.sh`) creates a kind cluster, installs dependencies with Helm (NATS JetStream, membership store, journal storage, KEDA, OTel Collector, Prometheus/Tempo/Loki/Grafana), builds and loads images, installs the Oagents chart and operator, applies the sample's resources and exposes the UI; a matching teardown script.
- Grafana dashboards show the sample; a load generator triggers KEDA scale-out.
- The golden scenario runs in CI on kind (deterministic mode).
- Starts from spike S4's kind configuration, scripts and CI workflow (`spikes/S4-Kubernetes`).

**Acceptance criteria**
- [ ] `up.sh` on a clean machine yields a working UI
- [ ] Golden scenario green in CI on kind; a pod kill during a campaign loses nothing
- [ ] Dashboards and scaling are visible during the load test

### PM-07 · Stage 5b: marketing sample deployable to AKS
Phase: P5
Labels: area:k8s, area:security
Depends on: PM-06, P5-04, P5-05, P5-06
Design: §9

The same sample in Azure with production-grade identity and networking.

**Scope**
- `azd up` template: Bicep for AKS (workload identity, KEDA add-on), ACR, Azure OpenAI (keyless via workload identity), Blob journal storage, a membership store (Azure Managed Redis or PostgreSQL), Key Vault, and managed Prometheus/Grafana or the in-cluster stack; Helm deployment of the platform and the sample.
- Egress to Azure OpenAI through agentgateway; network policies as on kind.

**Acceptance criteria**
- [ ] `azd up` from an empty subscription yields a working sample; `azd down` cleans up
- [ ] Golden scenario passes on AKS with a real model

### PM-08 · Stage 6: interop — AG-UI front end, A2A and Python agents
Phase: P6
Labels: area:devex, area:interop
Depends on: PM-06, P6-01, P6-02, P6-04, P6-06
Design: §8, §12

The sample opens up to other UIs, agents and languages.

**Scope**
- The front end moves to AG-UI 1.0 (interrupts for approvals).
- An external A2A agent (e.g., a legal reviewer hosted in kagent) joins the audit step; a Python worker agent (e.g., engagement sentiment) takes part; publishing goes through an MCP tool (a mock social network).

**Acceptance criteria**
- [ ] Golden scenario passes on kind with the external and Python agents

## EPIC P0 · Phase 0 — Decisions & spikes
Labels: phase-0

Validate the durable-first foundation (D1: `net11.0` + `Microsoft.Orleans.Durable`) and settle the remaining open decisions before building.

**Exit criteria**
- [ ] Go/no-go on Orleans.Durable recorded (fallback D1-b documented)
- [ ] Performance baseline published
- [ ] Every decision D1–D20 recorded as an ADR: Accepted where Phase 0 confirmed it, otherwise Proposed with the item that confirms it (the ADR process in `docs/vnext/adr/README.md`)
- [ ] Canonical marketing scenario and acceptance harness agreed (PM-01)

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
- Accepted ADRs for D1 (durable-first), D3 (M.E.AI core + MAF bridge), D7 (registry + CRDs), D16 (`Oagents.*`), D20 (event type names).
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
- Re-run spike S2's durable fan-out rows on a real journal store, for the baseline.
- Kill a pod mid-reply (spike S3): measure how long the gateway takes to read the conversation again (its silence limit, or membership for a co-hosted gateway), and check that SSE keep-alives outlast the ingress's idle timeout.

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
- Go/no-go on D1 (fallback D1-b documented); publish the performance baseline, starting from the measurements of spikes S2, S3, S4 (S2's rows on Redis on kind), S5 and S6; update the design plan; file upstream issues/feedback on `dotnet/orleans`, starting with the two drafted by spike S1 (`spikes/S1-DurableTurn/UPSTREAM.md`), the seven drafted by spike S2 (`spikes/S2-Messaging/UPSTREAM.md`), the three drafted by spike S3 (`spikes/S3-Streaming/UPSTREAM.md`), the four drafted by spike S4 (`spikes/S4-Kubernetes/UPSTREAM.md`) and the two drafted by spike S5 (`spikes/S5-Declarative/UPSTREAM.md`); and on the expression engines and MAF, the twelve drafted by spike S6 for Celly, Power Fx, Agent Framework and Cel.NET (`spikes/S6-Expressions/UPSTREAM.md`); and the five drafted by spike S7, three for `dotnet/orleans` and two for the samples of MAF's Durable Task extension (`spikes/S7-MafParity/UPSTREAM.md`).
- Two drafts report what open issues already do: S2's issue 4 (dotnet/orleans#11572) and S5's issue 1 (dotnet/orleans#11499), so they become comments with the spikes' data. ADR-0011's request for a PostgreSQL journal provider is filed with them. The Phase 0 review (`docs/vnext/04-phase-0-review.md`) records the decision and tracks every issue.

**Acceptance criteria**
- [ ] Decision recorded
- [ ] Baseline numbers published
- [ ] Upstream issues filed for gaps found

## EPIC P1 · Phase 1 — Core runtime
Labels: phase-1

Event-driven, durable agent runtime on Orleans with no LLM dependency: identity, envelope, routing, journaled state, effectively-once messaging, schedules, telemetry and a test kit.

**Exit criteria**
- [ ] Marketing sample stage 1 (PM-02) passes the golden scenario on the core runtime
- [ ] Chaos test (silo kills under load) loses and duplicates no events

### P1-01 · Oagents.Abstractions: identity, topics and the event envelope
Labels: area:runtime
Depends on: P0-01
Design: §4.1, §4.2

The Orleans-free contracts every other package builds on.

**Scope**
- `AgentId(type, key)` with validation and grain-id mapping rules; `TopicId(type, source)`.
- Agent types are DNS subdomains of at most 63 characters, so they can name Kubernetes resources and fit label values; declarative agents map to one grain type keyed `{type}/{key}`. Spike S5's `AgentKey` and its tests are the starting point.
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
- Turn semantics: an agent handles one event at a time. Requests, and their opt-in interleaving for read-only queries, come with direct calls (P1-08).
- Handler commit rule: async work first, then stage state + outgoing events → one journal write.
- Payload types register with their event type names, and type subscriptions are declared in code (`OagentsOptions.AddEventType`, `Subscribe`), until the source generator (P1-03) emits them and the subscription registry (P1-05) adds the other kinds. `IAgentClient` publishes and sends from outside the agents, straight into their inboxes.
- `IAgentIdResolver` for code-defined vs declarative grain types; a type name is one or the other, never both.
- The JSON journal's configuration registers metadata for the state manager's own journaled types (`string`, `uint`, `DateTime`): without Durable Jobs, no grain activates otherwise (spike S5, upstream issue 1).
- Budget journal size for non-ASCII text, which Orleans' JSON journal escapes whatever its encoder: up to three times its UTF-8 size (spike S5, upstream issue 2).
- Name the Orleans.Durable types that application code may use: durable state collections, and in code-first workflows `DurableTask<T>`, `DurableSignal<T>` and their combinators. A test over Oagents' public API keeps others out, so that an upstream change, or the D1-b fallback, stays inside Oagents (the Phase 0 review, `docs/vnext/04-phase-0-review.md`, §3).

**Acceptance criteria**
- [ ] Integration tests on the test cluster
- [ ] Inbox completion, state and outbox commit atomically (verified in the journal)
- [ ] Oagents' public API exposes no Orleans.Durable type but those named

### P1-03 · Source generator for handlers, subscriptions and event types
Labels: area:runtime, area:devex
Depends on: P1-01
Design: §4.4

No reflection on the hot path; AOT/trim friendly. It ships in two parts: the first generates the registrations, and reports what it can't register; the second adds the analyzers.

**Scope**
- Incremental generator (part 1), in the runtime's package: the event-type and subscription registrations that P1-02 takes from code, from `[EventType]` and `[Subscribe]`, in a class that `[assembly: OagentsRegistrations]` names. It registers the payload types with `[EventType]` that an assembly declares, and those its agents handle from other assemblies, each with the JSON context of its own assembly that lists it, so that every process reads and writes its events alike; and its agents' `[Subscribe]`s, as `OagentsOptions.Subscribe` does, so every process routes with them (P1-05). Silos and clients add the registrations of every assembly whose agents Orleans finds, after the configuration in code, whose contracts come first, and refuse an assembly of agents that the generator didn't build; `OagentsOptions.AddAssembly` adds another's. It reports what it can't register (OAG0001–OAG0007, `docs/vnext/diagnostics.md`). P1-02 already dispatches without reflection, by type checks on registered payload types; generated dispatch tables only if a benchmark asks for them. JSON Schemas come from the JSON contracts that the registrations carry, at run time, so they move to the event-type registry (P1-04).
- Analyzers (part 2), in the same package, which report where code writes it what the runtime would refuse, or not see (OAG0008–OAG0016, `docs/vnext/diagnostics.md`): event type names (D20), prefixes and agent types that break their conventions, in Oagents' attributes and as constant arguments of its APIs, which name their parameters `eventType`, `prefix` and `agentType`, other than predicates, which return a bool for any string; event types defined with a name that doesn't end in a past-tense verb, by a heuristic that only informs; concrete agent classes without `[Agent]`, and `[Agent]` on a class that can't be an agent; methods that look like handlers, `HandleAsync(T, EventContext)`, but implement no `IHandle<T>`; an agent class's subscriptions to events that none of its handlers handles, when every payload it handles names its event type and is sealed, since a handler of a payload takes those that derive from it; and agents that take durable state from their services, such as a keyed `IDurableDictionary`, rather than from `AgentState`: P1-06's containment sees only `AgentState`'s changes, so a change to the other commits even when its handler then throws. The names' patterns are shared with the runtime's checks, in one file that both compile.

**Acceptance criteria**
- [ ] Generated registrations used by the runtime; snapshot tests for generator output
- [ ] Diagnostics for invalid handlers

### P1-04 · Event-type registry and versioned schemas with compatibility fixtures
Labels: area:runtime
Depends on: P1-03
Design: §4.2, §4.5

Contracts that survive evolution and other languages. It ships in five parts: the first, the registry, its schemas and their ids, the schema compatibility suite, and journals that name no CLR type; the second, versioned types with upcasters, request types' response schemas, and schema generator versions; the third, the journal's compatibility fixtures; the fourth, state versions and migrations; the fifth, versioned schemas of agents' state.

**Scope**
- Registry (part 1): event type → schema id → CLR type. `IEventTypes`, in every silo's and client's services, and `OagentsOptions.BuildEventTypes` for tools and tests, which a host's conflicts stop alike: each event type's name, payload type, JSON contract and JSON Schema, the schema's id, and whether it's a request type. Schemas come from each event type's JSON contract, which the generated registrations carry (P1-03), through `JsonSchemaExporter`: a schema must follow the contract's naming policy, number handling, nullability and converters, which only the contract knows. Oagents adds what the exporter leaves out of what the contract writes: that an object holds properties it doesn't declare (a dictionary of any values, a `JsonObject`, extension data), that a property left out when it's null or its default isn't required, and each number type's range. Each is a JSON Schema 2020-12 document with its id as its `$id` and the event type as its `title`; a contract that no schema describes, such as one that preserves references, is refused where the registry is built, with the configuration's other checks. Documented in `docs/vnext/event-types.md`. Event types defined by a JSON Schema alone, for declarative agents, come with P4-01.
- Schema ids (part 1): `urn:oagents:schema:` and the first 16 hexadecimal digits of the SHA-256 of the schema document's RFC 8785 form without its `$id` (spike S5's canonicalizer, with RFC 8785's test vectors), so every process, and a tool in any language, computes the same id for the same schema. Every event that the runtime creates from a payload carries it as its `dataschema`: 53 bytes more in protobuf, 72 in the JSON journal, 7.5 % of an event with 256 bytes of text and a trace, a correlation and a cause.
- Event type names follow D20 (reverse-DNS prefix, dot-separated name, major version); the registry rejects other names, as `OagentsOptions` does since P1-02.
- Schema compatibility suite (part 1): `EventTypeSchemas.Verify`, in `Oagents.Testing`, checks each event type's schema against the revisions that a directory of the source tree records, `{directory}/{type}/{digest}.json`, so a reader finds every event's schema by its `type` and `dataschema`. The schema must be compatible both ways with every revision recorded, not only the latest: this revision's readers read each one's events, and each one's readers this revision's events, as a rollout and the events that wait in inboxes, streams and dead letters need. The check reads the exporter's vocabulary, the bounds of lengths, sizes and ranges, and local references, and counts any other keyword that differs as breaking; a number that a contract reads from strings may be written as one, as `WriteAsString` does. What schemas can't show, it can't see: a renamed optional property, a dictionary's key type, a `[Flags]` enum's values, a number's precision. A breaking change is the next major version (ADR-0020), never recorded; a compatible one is a new revision, recorded with `OAGENTS_RECORD_SCHEMAS=1`, never in CI; a recorded revision must match its digest, so it can't be edited unseen; a recorded event type that isn't registered is reported; and a revision whose events can't remain anywhere can be deleted. The marketing sample records its schemas in `samples/marketing/schemas`, which CI checks; PX-04's template can do the same.
- Versioned types (`.v1`, `.v2`) and upcasters (part 2): an agent that handles a type's next version takes the old one's events through an upcaster, those that wait in inboxes, streams and dead letters included. The next version's payload declares it, `IUpcastFrom<TPrevious, TSelf>` in `Oagents.Abstractions`, a static pure function; the source generator registers it in the assemblies of the agents that handle that version, down the chain to the first version, with each earlier version's event type and its contract from its own assembly (OAG0021, OAG0022), and the analyzer counts a subscription to an earlier version as handled (OAG0015); `OagentsOptions.AddUpcaster` registers one in code. Versions make a chain: an event type upcasts to one other at most, chains end, and request types aren't upcast, which the runtime checks where it builds the registry. The dispatcher hands an event to its own version's handler, or else upcasts it to the first version up the chain that the agent handles, whose retry policy it follows, before an envelope handler; the envelope stays as it was published; an upcaster that throws dead-letters the event at once, as unreadable; and `oagents.events.upcast` counts the events handled as a later version, which tells when an earlier version's events are gone. Subscriptions don't follow upcasters, so an agent that subscribes to one version gets no fact twice from producers that publish both. Documented in `docs/vnext/event-types.md`.
- Request types' response schemas (part 2): `EventTypeInfo.Response` has a request type's response type, contract, schema and schema id; the schema's title is the request type and `response`, and a reference type's root takes null, which a handler can answer. The compatibility suite records and checks them both ways in each request type's `response` folder, and reports recorded responses of a type that isn't a request type any more. The marketing sample records its ask's.
- Schema generator versions (part 2): each recorded revision follows the rules of the generator version that wrote it: the first's carry no mark, and a later one's carry `x-oagents-generator`, which their ids digest. A release that changes what the generator writes takes the next version and keeps writing the earlier versions' documents, so the check compares each revision with its own version's, and what the later generator adds doesn't count as a change of the payloads; a revision of a later generator than the test kit's fails the check, and blocks recording.
- The journal's compatibility fixtures (part 3, adopted from MAF's durable extension's versioned state fixtures): journals that each release must recover, with the work they left pending, in every piece of state that Oagents journals, in Orleans' inboxes, outboxes and Durable Jobs shards, and in events' envelopes. A small application, the warehouse, leaves work pending in each, and stops as a deployment stops it; a new cluster recovers a copy of its journals, with its clock where the stopped one's left off, finishes the work, and checks it. The scenario runs in both of Orleans' journal formats, with a snapshot after every append or not, which make the fixtures: this build's own (current), those that earlier builds recorded in the source tree (old), recorded anew whenever the shape of what a build writes changes, which a test detects, with `OAGENTS_RECORD_JOURNALS=1`, never in CI, and those that a later release would write (future): an unknown piece of state, which recovery keeps through snapshots for the journal's retirement grace period, unknown properties, and events with an unknown attribute and protobuf field, which they keep as sent; snapshotted journals are the pruned ones. `Oagents.Testing` copies a test cluster's journals (`JournalSet`), saves and loads them, and recovers them in another cluster (`RecoverJournals`), so an application can check its own releases the same way. Documented in `docs/vnext/journals.md`. Orleans upgrades run the recordings, and record the new build's journals if their shape changed.
- State versions and migrations (part 4): a piece of state whose type changes incompatibly takes a new name, since state names are stable, and the agent class the next state version (`Agent.StateVersion`), whose `MigrateState` moves the old name's state, which the class keeps with its old type, to the new one. The runtime journals each agent's version (`oagents.state.version`), and, as the agent activates, after it recovers its journal and before durable messaging starts or anything else runs, migrates from the recovered version, 0 for a new agent or one that no version wrote; the migration commits with the agent's next journal write, with the version, and one that throws fails the activation and leaves the journal as it was. An agent whose journal holds a higher version than its class doesn't activate, so that no release changes the state of a later version than its own: during a rollout, its events wait for a silo of the later release, and after a rollback across a migration, until it runs again; so the release before a migration must run on this version of Oagents. `oagents.state.migrated` and `oagents.state.refused` count both; OAG0023 reports a migration of a class that keeps version 0, which never runs. The warehouse's orders migrate to a new shape at version 1, so the fixtures recover the recordings made before it through the migration. Documented in `docs/vnext/journals.md`.
- Versioned state schemas (part 5): a JSON Schema for every piece of state that agents journal, Oagents' components and applications', from the JSON contracts that the JSON journal writes it with, recorded and checked both ways against its earlier revisions, as event types' schemas are: a change that fails the check needs a migration (part 4), and a piece of state's kind never changes. The source generator records the state that each agent class declares with `AgentState`, in its own members and its base classes' in its assembly, by constant names, with the types it holds (`OagentsOptions.AddState`), and OAG0024 reports a declaration that it can't record; a silo warns, once, of state that an agent declares and the registrations don't have. A silo's `IAgentStates` generates the schemas from its journal's contracts when they're first read, and `OagentsOptions.BuildAgentStates` without a host; a schema describes the state as a JSON document holds it, a value, an array of a collection's items, or of a dictionary's entries. `AgentStateSchemas.Verify`, in `Oagents.Testing`, checks them against `{directory}/{agent type}/{state}/{digest}.json`, recorded with `OAGENTS_RECORD_SCHEMAS=1`, and reports recorded state that no agent class declares any more. Oagents records its own components' state, every agent's and the subscription registry's, and the warehouse's, in `tests/Oagents.Runtime.Tests/Journals/Schemas`; the marketing sample records its agents' in `samples/marketing/state-schemas`, which CI checks. Documented in `docs/vnext/journals.md`. The envelope is CloudEvents', whose formats CloudEvents specifies: the fixtures cover its compatibility.
- Every journaled type carries an Orleans `[Alias]`, and a test asserts that journals hold no CLR type names (part 1): every type and interface that Orleans writes for Oagents has an alias, `IAgentGrain` too now, and every grain class names its grain type; a test checks both, and another that journals in the JSON and binary formats, after a run through every state that the runtime journals, name no type that Orleans serializes for Oagents or an application. Errors that a journal keeps as text, such as an outbox's last delivery error, can name anything, and recovery reads no type by them. Durable entry points live on Oagents-owned runtime interfaces (spike S1), which P2-03 adds.

**Acceptance criteria**
- [ ] Schema compatibility suite runs in CI and flags breaking changes
- [ ] Every build recovers the journals that earlier builds recorded, with their pending work, in CI
- [ ] An agent's state migrates to its class's version as it activates, and a release doesn't run an agent whose state a later release wrote
- [ ] The schemas of agents' state, Oagents' and the marketing sample's, are checked against their recorded revisions in CI, and the source generator records the state that agent classes declare

### P1-05 · Subscription registry and per-silo routing tables
Labels: area:runtime
Depends on: P1-02
Design: §4.3

Topic routing without a hot spot.

**Scope**
- Journaled `SubscriptionRegistry` grain; type, prefix and fixed subscriptions; dynamic subscribe/unsubscribe API (`ISubscriptions`). Subscriptions declared in code stay in each process's configuration.
- Versioned immutable routing tables in every silo and client, of the subscriptions declared in code and the registry's; each process follows the registry with a long poll, which the registry answers when it changes, or after two seconds, so that the polls hold the registry's deactivation no longer when it moves. Broadcast channels deliver to grains, not to every silo, nor to clients.
- Tenant isolation in routing: an event of a tenant routed by its subject reaches the agent keyed `{tenant}/{subject}`, each part escaping `/` and `%`; a subscription can be scoped to a tenant; a fixed subscription's agent receives one tenant's events, or only those without one. Subscriptions keyed by subject don't match an event without one, so publishing never fails for a subscription added at run time.

**Acceptance criteria**
- [ ] Publish-time routing makes no registry call
- [ ] Propagation latency measured; add/remove under load tested

### P1-06 · Durable transport: publish and commands over inbox/outbox
Labels: area:runtime
Depends on: P1-05, P0-04
Design: §4.3

The default, effectively-once transport. It ships in two parts: the first contains handler failures and handles dead letters; the second checks identities where events are staged, fans large payloads out once, and adds ordered topics.

**Scope**
- Publish → resolve subscribers → stage outbox messages (delivery ID = event ID + subscriber); inbox dedup; dead letters (API + metrics) with redrive; `DeliverAt` scheduled delivery. P1-02 does the first steps for type subscriptions declared in code: one message per subscriber, whose id digests the event's source and id and the subscriber, deduplicated by the inbox, with `DeliverAt` honoured; P1-05 routes through its tables. Part 1 adds `IDeadLetters`, which lists, redrives and discards the events an agent couldn't handle and those it couldn't deliver, and counts them in its metrics.
- Handler-failure containment (ADR-0004, spike S2), which replaces P1-02's default (an exception fails the activation, which discards the turn, and the inbox delivers the event again). Part 1: when a handler that throws changed no state (`AgentState`'s values and collections count each change, even one that throws partway; values are watched through `AgentState.WatchAsync`, and a value the journal can't write throws where it's set, before it changes anything), the dispatcher completes the delivery and sends the agent a delayed copy with an attempt header in the same journal write, then dead-letters the message alone after the last attempt; per-handler retry policy (`RetryPolicy`, per agent type or handler: attempts, and a backoff of at least 1 s that doubles, with up to a quarter more at random); permanent failures (`PermanentFailureException`) dead-lettered at once. A handler that changed state before it threw, and a turn whose commit fails, restart the agent, which alone discards the change, and the dispatcher contains the failure when the inbox runs the delivery again, without handling the event again: it keeps the failure, found by the delivery's send, until that containment commits, which another such failure in the same batch can postpone. Calls fail while the agent restarts, so the client retries a delivery a few times with the same message. Part 2: an event that reuses the identity of a different one the agent sent another agent before, which isn't delivered yet, is refused where the handler stages it, which can catch the refusal: every such event goes through the runtime's outbox message source, whose retirement callbacks tell when each delivery goes, and a handler that lets the refusal escape dead-letters its event at once. An event the agent sends itself is still checked as the turn commits, by its own inbox.
- Backpressure as an alarm (part 1): inboxes hold 10,000 events, for bursts; `oagents.client.backpressure_retries` counts the client's backpressure retries (Orleans counts the outboxes'), and `oagents.events.age` how long events waited, for alerts with Orleans' inbox depth. Spike S4 found inbox depth a poor scaling signal (P5-03).
- A deliberate deduplication window (part 1). The inbox keeps a record of every message it processed for one to two `DeduplicationWindow`s, and every snapshot rewrites them all, so a busy agent's state grows with its traffic (spike S4): 121 bytes each. Oagents sets the window an hour above `OutboxRetryTimeout`, which it must exceed: 7 hours rather than 7 days, so an agent that handles 10 events a second keeps 30–61 MB of records rather than 0.7–1.5 GB.
- Payload-once fan-out through an outbox message source (part 2, with the identity checks, which need the same source): each event is journaled once for all its receivers, with a reference of about half a kilobyte for each, most of it Orleans' outbox entry and its retirement. With ten receivers, the publisher journals 5.7 KB per event for 256 bytes of data and 10.7 KB for 4 KB, where a copy for each would cost about 10 and 60 KB; in all, 15.7 KB per event for 256 bytes, as S2 measured (16 KB).
- Opt-in ordered topics per ADR-0015 (part 2): `OagentsOptions.AddOrderedTopic`; sequence numbers per sender and receiver in headers; a journaled reorder buffer, which an inbox sink fills, releasing each held event through the inbox, so containment applies to it; a gap timeout (`OrderingPolicy.GapTimeout`, 5 minutes by default) that records the missing numbers as a `Missing` dead letter, and dead-letters a late arrival; a bound on held events (`MaxHeldEvents`, 1,000 by default), beyond which the sink turns early events away for their senders to retry; and the metrics `oagents.ordered.held`, `oagents.ordered.gap_age` and `oagents.ordered.gaps`.

**Acceptance criteria**
- [ ] Effectively-once handling verified under crashes
- [ ] A handler that throws on one event dead-letters only that event, and the agent keeps processing the others
- [ ] Dead-letter redrive works; ordered-topic tests pass, including a gap that times out

### P1-07 · Stream and ephemeral transports (NATS JetStream, core NATS)
Labels: area:runtime, area:interop
Depends on: P1-06
Design: §4.3, §4.5

External and high-volume topics, plus the journal tap. It ships in three parts: the first, the stream transport on NATS JetStream; the second, the journal tap; the third, the `ephemeral` transport.

**Scope**
- `stream` transport (part 1), on an Oagents-owned JetStream integration over NATS.Net, `Oagents.Streams.Nats`, since spike S2 found the alpha Orleans NATS provider unfit for events that must not be lost (`spikes/S2-Messaging/UPSTREAM.md`, issues 3–7). Stream topics (`OagentsOptions.AddStreamTopic`, never also ordered) on one stream per cluster with Limits retention, a subject per event type, and events in CloudEvents' protobuf format whose identity is their `Nats-Msg-Id`. A client's publish returns once the stream has the event, and fails if the stream refuses it; an agent's publish commits with its turn, and its outbox hands the event to a stream publisher grain, which answers once the stream has it, so a refusal is retried, then dead-lettered as undelivered. Every silo pulls from one durable consumer, with a configurable AckWait, and acknowledges an event once one of the runtime's dispatcher agents has it in its inbox, which is the consumer's dedup window: the dispatcher then sends it to each subscriber through its outbox, so each subscriber gets it once, and the slowest subscriber holds nothing up, as acknowledging after each subscriber's journal write would. A full inbox turns the event back with a delay. Ingress for external CloudEvents in structured JSON or protobuf; what the cluster can't take goes to a quarantine stream, with its reason, or is terminated when even a bare copy is refused, and the stream goes on: an event comes again only while it can still be dispatched. Silos and clients create the streams and the consumer when they're missing, and never change ones that exist, so NACK can own them. Documented in `docs/vnext/streams.md`. Event Hubs and binary-mode CloudEvents come later.
- Outbox-driven journal tap publishing CloudEvents through NATS.Net to a JetStream stream of its own (Limits retention, replayable by other languages) (part 2). `AddNatsJournalTap` in every silo: each turn hands every event that it commits, published on any topic or sent, the agent itself included, to one of 32 tap publisher grains through its outbox, in the turn's journal write, so a failed turn taps nothing; not the copies that a stream's dispatcher sends, nor clients' events, which no journal commits (durable ingress would add them). Structured JSON on a subject per type, falling back to the committed protobuf, then to the event without its data, so that every committed event can be tapped; at least once, unordered, catching up on outages of up to the outbox's 6 hours, then dead-lettered for redrive. Documented in `docs/vnext/streams.md`.
- `ephemeral` transport (part 3), on core NATS subjects, `oagents.{cluster}.ephemeral.{type}`, rather than a path within Orleans: P1-05 found that broadcast channels deliver to grains, one activation per channel, and not to clients, and core NATS reaches clients and other languages, and does the fan-out. `OagentsOptions.AddEphemeralTopic` (never also ordered or a stream topic) and `AddNatsEphemeralTopics` in silos and clients. An agent's event of an ephemeral topic is written where it's staged and isn't journaled: a state of the agent's journal that journals nothing holds it until the write that commits the turn, and releases it once the write is durable (`IStateMachine.OnWriteCompleted`), so a turn that fails publishes nothing; the silo's publisher sends the events in order from a bounded queue, and drops what doesn't fit, so NATS never holds a turn up. Clients publish and watch (`IAgentClient.WatchAsync`, by type or prefix, from when NATS has the subscription). The silos share the subjects in a queue group, joined once their routing tables have the registry's subscriptions, and make one attempt to deliver each event to each subscriber's inbox; only declared ephemeral topics' events are taken. Structured JSON, or protobuf when JSON can't carry the event; `oagents.ephemeral.published` and `oagents.ephemeral.dropped` by stage and reason. Documented in `docs/vnext/streams.md`. An in-memory transport for tests and an Orleans-only one come later.

**Acceptance criteria**
- [ ] External producer → agent via NATS works end to end
- [ ] A publish the broker rejects fails a client's publish, and an agent's outbox retries it until the broker takes it, or dead-letters it; a silo crash loses no event and redeliveries are deduplicated
- [ ] Journal tap exports committed events without dual writes, and a non-.NET reader can replay them
- [ ] Transport configurable per topic

### P1-08 · Direct calls and durable child calls between agents
Labels: area:runtime
Depends on: P1-02, P2-03
Design: §4.6

Request/response between agents. It ships in two parts: the first, asks, plain calls that agents answer from their state; the second, durable child calls inside durable tasks, which wait for the turn engine (P2-03) whose durable steps record them.

**Scope**
- Asks (part 1): `IHandleRequest<TRequest, TResponse>` answers a request type, a payload type registered with an event type name, for asks only, with one response type and its JSON contract (`OagentsOptions.AddRequestType`, or the source generator from agents' request handlers, with the response's contract from its own assembly or the request's, and OAG0017–OAG0020). Agents ask from their event handlers and request handlers (`EventContext.AskAsync`, `AgentRequestContext.AskAsync`), caused by what they handle; clients with `IAgentClient.AskAsync`. A grain extension that every agent installs carries a request as an event in its envelope, rather than `IAgentGrain`, and interleaves, so a waiting request holds up none of the agent's other calls. Requests wait for the agent's turn behind a gate that the inbox's turns take too, since Orleans' inbox runs handlers outside its request scheduling (P1-02), unless the agent type interleaves their type (`[Interleave]`, `OagentsOptions.InterleaveRequests`); at most 1,000 wait, and 100 interleaved run. A request's deadline is its asker's cancellation, which Orleans carries to the agent, the silo stopping, or nine tenths of Orleans' response timeout; a handler that ignores it keeps the agent's turn until it returns, and restarts the agent if it doesn't return within another deadline. Request handlers only read: changing tracked state or staging events throws. A failed turn fences the agent's requests until the inbox restarts it. Errors are `AgentRequestException`s (no handler, unreadable, failed, unavailable); publishing or sending a request type throws. Metrics `oagents.requests.answered`, `oagents.request.duration`, `oagents.request.wait` and `oagents.requests.overdue`. `RequestContext` becomes `AgentRequestContext`, since Orleans' implicit usings bring `Orleans.Runtime.RequestContext` into every agents project. Policies authorize asks, and interceptors see them (P1-10); callers' identity comes with P2-11.
- Durable child calls inside durable tasks (part 2): recorded, retried across crashes, results delivered through the outbox, with P2-03.

**Acceptance criteria**
- [ ] Tests for timeouts and cancellation propagation (part 1)
- [ ] A crash during a durable call loses and repeats nothing (part 2)

### P1-09 · Schedules, timers and durable wake-ups
Labels: area:runtime
Depends on: P1-06
Design: §4.7

Time-based behavior for autonomous agents. It ships in two parts: the first, schedules that agents set and cancel in their handlers; the second, schedules that agent classes declare.

**Scope**
- One-shot events: `ctx.Schedule(event, at)` via `DeliverAt`, since P1-06.
- Schedules (part 1, [guide](schedules.md)): `AgentContext.Schedules`, named, set and cancelled in handlers, with their turns:
  - one-shot, for deadlines, reminders and follow-ups; and cron, with five fields or six, or a macro, in IANA time zones, where daylight saving time skips and repeats local times as Vixie cron does (Cronos), with `H` for values of each agent's and schedule's own;
  - each occurrence is an `io.oagents.schedule.triggered.v1` event (`ScheduleTriggered`: the name, the occurrence and the one before it) that the agent handles as any other, caused by the event that set the schedule, with its correlation, tenant, session and actor; the source generator registers it with the runtime's contract (`OagentsEventsJsonContext`);
  - a cancelled or replaced schedule's occurrences are discarded, even one that triggered already, and a retry, but for an operator's redrive; a cron schedule set again with its expression and time zone goes on as it was; a one-shot schedule is done in its occurrence's turn, or with its dead letter;
  - journaled in `oagents.schedules` and `oagents.schedules.wake-ups`, and chained by one wake-up per agent, a message to self that Durable Jobs wakes the agent for: an agent's schedules take one place in its inbox, and one that's put off needs no message of its own; at most 100 trigger in a journal write; occurrences that came due while the agent couldn't run trigger once it can, a cron schedule's once, for the latest; a wake-up that the inbox dead-letters, after six hours of interrupted attempts, is sent again as the agent activates;
  - the metric `oagents.schedule.occurrences` and logs 1010 to 1013; the journal tap gets the occurrences; the warehouse's clock leaves schedules pending in the recorded journals; time in tests is the test cluster's fake clock.
- Declared schedules (part 2, [guide](schedules.md#declaring-schedules)): `[Schedule(name, cron, TimeZone = …)]` on agent classes, which the source generator registers (`OagentsOptions.AddSchedule` in code):
  - every agent of the class keeps them from its first activation: as it activates, once its inbox's dead letters are dealt with, its schedules follow what the release declares, written at once if that changes them; declared as the agent has them, they go on; new or with another expression or time zone, they start afresh; no longer declared, they're removed, which `oagents.schedules` marks them for (`Declared`, which an earlier release ignores, and drops as it rewrites them: a schedule without a cause, which only a class declares, counts as marked); a handler's schedule of the name is the class's from then on;
  - handlers read them (`AgentSchedule.Declared`), but setting or cancelling them throws; their occurrences have no cause, correlation, tenant, session or actor;
  - the runtime checks names and expressions as it starts, for every agent, whatever `H` stands for, and declares a name declared again alike once; silos check the time zones as they start; an agent whose class doesn't handle `ScheduleTriggered` doesn't activate;
  - OAG0025 and OAG0026 from the generator, and OAG0027–OAG0029 from the analyzers, which check the names and expressions that `AgentSchedules.Set` and `AddSchedule` take too; logs 1014 to 1016; the warehouse's clock declares a census, which a new recording keeps;
  - `spec.schedule`, for declarative agents, follows with P4.
- Deadlines inside durable code are `DurableTask.DelayUntil` and `Race`, with the turn engine (P2-03).

**Acceptance criteria**
- [ ] Schedules survive silo restarts
- [ ] Cron correctness tests including time zones and DST
- [ ] A cancelled schedule's occurrences aren't handled, even one that triggered already (part 1)
- [ ] The schedules that an agent class declares run for every agent of the class (part 2)

### P1-10 · Interceptors and policy hooks
Labels: area:runtime, area:security
Depends on: P1-06, P1-04
Design: §4.8, §7.1

Cross-cutting policy on every message. It ships in two parts: the first, the expression engine that policies are written for; the second, the interceptors and the policies.

**Scope**
- Inbound/outbound interceptors and policies (part 2, [guide](policies.md)), in the runtime's messaging pipeline rather than grain call filters: where agents stage events, where clients send them, and where agents' inboxes hand events and requests to handlers. They authorize publish, send, ask, receive and subscribe, redact, rate-limit, drop and enrich; actor and tenant context propagate with events' causes (P1-02), which rules read. Routing keeps a tenant's events within the tenant (P1-05); a policy does the same for direct sends, asks and what agents receive:
  - `IAgentInterceptor`, services in each process, silos and clients alike, resolved as the first operation needs them: `Outgoing` sees what an agent or a client publishes, sends or asks, with its sender, receiver and the event that the sender handles; `Incoming` sees what an agent receives, events and requests, before its handler, at each attempt. Each decides at once: `Proceed`, `Replace` (keeping the event's id, source and type, which identify it), `Drop`, or `Deny`; a dropped ask or request is denied. Interceptors run before the policies on what goes out, so that the policies judge what's sent, and after them on what comes in. One that throws on what an agent receives fails the attempt, which is retried, so a rate limit throws rather than denies.
  - `AgentPolicy`, added with `OagentsOptions.AddPolicy`: a name, the `AgentOperations` that it applies to, a CEL rule, and optionally a match, event types (names and prefixes) and a message. Every policy that applies to an operation must allow it, and one that can't be evaluated on what it reads denies it. The variables, with JSON Schemas: `operation`, `event` (CloudEvents attributes and extensions), `data` (typed by the event type's schema where it's registered), `sender`, `receiver` and `cause`, and `subscription`, each an empty object where it doesn't apply. A rule that reads `data` compiles for each registered event type in its scope as the process starts, which fails otherwise. A check binds what its rules read, once for all of them: the variables, attributes and data properties that they select, which the expression engine reports (`CompiledExpression.SelectedFields`).
  - Denials: `OperationDeniedException`, with `DeniedBy`, where an operation goes out, which dead-letters a handler's event at once if it escapes, as `AgentRequestException` with the new `AgentRequestFailure.Denied` does; an event received is dead-lettered with reason `denied`, and one dropped is done without its handler; a request received fails with `Denied`; and a subscription made at run time through `ISubscriptions` isn't made. What an agent sends itself, which its envelope marks, its schedules' occurrences, and the runtime's stream agents aren't checked.
  - `AgentPolicy.TenantIsolation`, opt-in: an agent that handles a tenant's event publishes, sends and asks only that tenant's, and an agent whose key names a tenant (`{tenant}/{subject}`) receives only that tenant's events and requests.
  - Metric `oagents.interceptions`, by operation, decision and what decided; `oagents.events.handled`'s outcome `dropped` and dead-letter reason `denied`, and `oagents.requests.answered`'s outcome `denied`; logs 1017–1022.
  - Benchmarks (`PolicyBenchmarks`, measuring with `OAGENTS_BENCH=1`): a check costs 1.4 to 9 µs with 1 to 10 policies, binding included, and tenant isolation runs 0.8 to 1.1 million checks a second on 10 cores; in memory, policies and an interceptor in the client and the silo cost up to 19 % of a client's deliveries a second, about as much as runs vary ([baseline](performance-baseline.md#7-policies-and-interceptors-p1-10)).
- The expression engine (part 1, [guide](expressions.md)), which policies need first (ADR-0006): `Oagents.Expressions`' `IExpressionEvaluator`, which compiles, binds and evaluates CEL on Celly, from spike S6's `CellyEngine`:
  - variables typed by their JSON Schemas, such as the event-type registry's (P1-04): an object is a struct type named by its path, whose fields the checker knows, a `$ref` has its target's type, and a schema that takes null, or has no one type, is `dyn`; a number that may be written as a string, and an enum of strings, are typed as System.Text.Json writes them; a value with a part that doesn't match its schema, or that a .NET handler would read otherwise (a property twice, or in another case, or an enum's name in another case), is an error, which says where the part is, for every expression that reads it, and a property that's null where its schema doesn't take null counts as absent;
  - comparisons across int, uint and double, equality included;
  - the strings, math, optionals, bindings and two-variable comprehension libraries, plus Kubernetes' list functions (`isSorted`, `sum`, `min`, `max`, `indexOf`, `lastIndexOf`), whose `sum()` of an empty list is the zero of the type that the checker gave it; and `math.greatest()` and `math.least()` of a list variable, as cel-go has them, which Celly's macros fail (S6's Celly 1);
  - an iteration budget and a deadline on every evaluation of an expression with a comprehension, 100,000 iterations and a second by default: the evaluator checks the deadline as the expression reads its variables, since Celly's cancellation doesn't stop an evaluation (S6's Celly 2);
  - results that fail closed: an error, or a value that isn't true, doesn't pass a rule; and values as JSON.
- Pin Celly; run cel-spec's conformance suite and S6's corpus in CI; keep Cel.NET passing the corpus as the fallback (part 1). The suite, vendored at the commit that the pinned Celly reports conforming to, runs in the evaluator's environment with its protobuf types: all 2,328 tests of the files for what the environment has pass, and those of the encoders, network, protos and `cel.block` libraries are skipped. The corpus passes on the evaluator, and S6's tests keep running it on Cel.NET.

**Acceptance criteria**
- [ ] Deny-by-policy tests (part 2)
- [ ] Overhead benchmarked (part 2)
- [ ] The expression engine passes cel-spec's conformance suite and spike S6's corpus (part 1)

### P1-11 · Telemetry baseline (OpenTelemetry)
Labels: area:observability
Depends on: P1-06
Design: §10

Observable by default from the first release ([guide](observability.md)).

**Scope**
- ActivitySources and spans `oagents.publish`, `oagents.handle`, `oagents.journal.write`; `traceparent` through outbox/inbox; span links for fan-out. Built on the `Oagents.Runtime` activity source, which `OagentsTelemetry.ActivitySourceName` names, with no dependency on OpenTelemetry's SDK, and the messaging conventions' attributes (semantic conventions v1.45.0):
  - Spans `oagents.publish` and `oagents.send {event type}` where an agent's handler stages an event (`create`) or a client delivers one (`send`); `oagents.ask {request type}` (client); `oagents.handle {agent type} {event type}`, one for each attempt, from its interceptors to its turn's commit; and `oagents.answer {agent type} {request type}` (server). They carry the agent, the target, the event, its tenant and correlation, the attempt and the outcome, and errors with their exceptions: a handling that's retried, dead-lettered or restarted, an answer that failed, was unavailable or had no handler, and an operation that threw.
  - The trace context travels in each event's `traceparent` and `tracestate`, through outboxes, inboxes, streams and ephemeral topics. An event created from a payload carries its producer's span, or else the current one, or else its cause's; one passed in its envelope is never changed, and its producer's span links to its context. Each handling and answer is a child of its event's creation context, and links to it, as the messaging conventions allow: so a chain of events across agents is one trace, which branches where an event goes to several agents, and each attempt is a span with the same parent. A schedule's occurrences start traces of their own; the runtime's own stream agents have no spans.
  - `oagents.journal.write` is Orleans.Durable's: its `journal append` spans aren't the handling's children, since the inbox commits turns in batches after their handlers return, so they and the `orleans-journaling-*` metrics stand for it, and a question goes upstream, which P0-10 files.
- Meters for events, handlers, activations, dead letters and inbox depth; Orleans meters/ActivitySources + `AddActivityPropagation()`; pinned GenAI semconv version. P1-06 starts the `Oagents.Runtime` meter, labeled by agent type and event type: events handled by outcome and dead-letter reason, handler duration, event age, client backpressure retries, and dead-letter redrives and discards; and for ordered topics, held events, gap age, and gaps by outcome. P1-11 adds `oagents.events.published`, by operation, each event once however many agents get it; activations and inbox depth are Orleans', by `grain_type`; Orleans' activity propagation is on where Aspire's Orleans integration turns it on, with its background calls' traces; and the AI layer's GenAI conventions are pinned at `semantic-conventions-genai` v0.1.0 (P2). The samples' service defaults add Oagents' source.
- Verified: `TelemetryTests`, and a test of interceptors' drops and denials, check the spans in process: a chain across three agents, fan-out, retries, restarts and dead letters, asks and answers, events in their envelopes, and the cause's context without telemetry; `PrometheusTests` push a silo's metrics with OTLP to Prometheus, which CI runs, and read them back by their Prometheus names and labels; the marketing sample's campaign is one trace of 36 spans across its five agents in the Aspire dashboard; and recording every span costs 6–13 % of a client's deliveries a second in memory (`TelemetryBenchmarks`, [baseline](performance-baseline.md#8-telemetry-p1-11)).

**Acceptance criteria**
- [ ] An end-to-end trace across three agents is visible in the Aspire dashboard / Tempo
- [ ] Metrics scrape correctly in Prometheus

### P1-12 · Oagents.Testing v1
Labels: area:devex
Depends on: P1-02
Design: §12

Deterministic tests for every later phase. It ships in two parts: the first, the test cluster; the second, the fake chat client.

**Scope**
- Test cluster (part 1), from P1-02's: `OagentsTestCluster` on Orleans' in-process test cluster, whose silos share an in-memory journal store that records every write; the events that the agents' inboxes accept, which tests wait for, and journal assertions; faults: deliveries withheld, journal writes failed, silos killed or stopped where an agent is active; a fake `TimeProvider` for durable time, which is the agents' time (Durable Jobs, durable messaging and durable tasks), with everything else, Orleans' own work included, on real time; the measurements of Oagents' instruments. Documented in `docs/vnext/testing.md`; Oagents' runtime tests run on it.
- Chat clients (part 2): a fake `IChatClient` with scripted responses, which records the requests it gets, for the marketing sample's deterministic mode (PM-02) and the AI layer's tests. The replay chat client moves to P2-02: it replays a turn's recorded model and tool steps from its journal, so it comes with the turn engine that records them.

**Acceptance criteria**
- [ ] Used by all runtime tests and documented

### P1-13 · Aspire integration for local development
Labels: area:devex
Depends on: P1-07
Design: §9.5

One command to run a local cluster.

**Scope**
- `Oagents.Aspire.Hosting` AppHost extensions on `Aspire.Hosting.Orleans`, on Aspire 17: `AddOagents` adds a cluster with a membership store (`WithClustering`), a journal store (`WithJournals`, whose provider Orleans 10 configures from `Orleans:Journaling`) and NATS (`WithNats`). Silos reference the cluster, and clients, the gateway among them, `cluster.AsClient()`: silos get Orleans' settings and endpoints, the journals' provider, and the stores' and NATS' connection strings; clients get the membership and NATS; both take the cluster's name as theirs, which the runtime now reads from `Oagents:ClusterName` unless code sets it; and both start once their stores are ready. The Aspire dashboard has every service's telemetry. Documented in `docs/vnext/aspire.md`.
- A starter app, `samples/starter`, which PX-04 makes the `dotnet new` template: an AppHost with Redis, NATS, two silos and an API; a greeter agent whose journaled count survives either silo's stop; and service defaults that export Orleans' and Oagents' instruments. Its test starts the AppHost, in CI.
- NATS' URL can carry credentials, as Aspire's connection strings do: `Oagents.Streams.Nats`' messages give it without them.

**Acceptance criteria**
- [ ] Running the AppHost starts a working local cluster

### P1-15 · Chaos test: no lost or duplicated events under silo kills
Labels: area:runtime, area:k8s
Depends on: P1-06, P0-06
Design: §14

Continuous proof of the durability guarantee ([guide](chaos.md)).

**Scope**
- Automated load test that kills silos while agents exchange events; verifies per-agent effectively-once effects and zero loss. Spike S4's scenarios are the starting point: rolling update, scale-in, a process killed with SIGKILL, and a frozen node checked again after it thaws, with tallies that prove exactly-once (count and sequence sum per sender and receiver).
- Built in `tests/Oagents.Chaos`: a silo for Kubernetes, configured from the downward API, with membership, journals and Durable Jobs in Redis, and spike S4's kind cluster, rollout settings and network policies. Three agent types: sources, which number events in batches, sending each event to the ten sinks of their run and publishing it on their topic, the subject that is their key, for the ledger that subscribes; and sinks and ledgers, which tally each source's events in their state: count, sum and sum of squares of the numbers, so an event missing or applied twice shows. The silos place agents at random, so a disruption takes about a third of a run's agents; the default placement activates an agent beside its caller, as spike S4 found.
- The scenarios drive the agents through the silos' API, with `IAgentClient`, as an application would. The driver numbers its requests to each source, and each is an event whose id is its number, so the driver repeats one that failed and the source's inbox accepts it once; it never repeats one that an inbox has, and sources tally the requests they handle as sinks tally events, so a request handled twice, or lost, fails the run, though a later request would number its events. Each scenario runs 165,000 deliveries, and checks that every tally is exact, that no agent keeps a dead letter, and that nothing is ever applied twice, while it waits; tests check those checks without a cluster.
- Six scenarios: nothing disrupted, a rolling update, a scale-in from five silos to two, a silo killed with SIGKILL, and a frozen node, with Orleans' failure detection and tuned, read again after the thaw. `vnext-chaos.yml` runs them on kind: each night, called from the default branch's `vnext-chaos-nightly.yml`, since GitHub schedules only the default branch's workflows; on pull requests that change them; and on demand.
- Verified: every scenario applied every event exactly once, with every request handled once and no dead letters, in two full runs on a laptop, in earlier ones, and in CI on its pull request ([results](chaos.md#results), [baseline](performance-baseline.md#9-disruptions-on-the-product-p1-15)). A scale-in once left deliveries up to 30 s late, which P5-09 traces with the frozen node's 30 s tail.

**Acceptance criteria**
- [ ] Runs nightly in CI on kind with zero loss or duplication

## EPIC P2 · Phase 2 — AI agents
Labels: phase-2

`ChatAgent` on `Microsoft.Extensions.AI` with durable, cancellable, streaming turns, tools, MCP, approvals, memory and budgets — plus the MAF bridge.

**Exit criteria**
- [ ] Marketing sample stage 2 (PM-03): real AI agents, streaming and approvals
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
- `ReplayChatClient` in `Oagents.Testing` (from P1-12): replays a turn's recorded model and tool steps from its journal.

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
- Every tool call carries an idempotency key derived from its step (`{agent grain}/{step task ID}/{run incarnation}`), and model responses are journaled in Oagents-owned, aliased records (spike S1).
- A turn's cancellation reaches the turns it waits for on other grains, and so does a workflow's; a cancelled turn records its end in a shielded step (spike S7).
- Turn rules (spike S7): a turn records its user message first; a turn that ends gives each unanswered tool call a result; a parked turn lets other turns of its session run, and each model call sees the ended turns, whole, then its own. Decide here whether to keep that or serialize turns per session. Keep the agent's grain non-reentrant: a model step then excludes other turns' model steps, so a session streams one reply at a time, which the resume token relies on.

**Acceptance criteria**
- [ ] Killing a silo mid-turn repeats no model or tool calls
- [ ] Cancelling a turn terminates it cleanly
- [ ] A turn after a cancelled or failed one, and a turn while another is parked, send the model a valid conversation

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
- Durable tools (spike S7): a tool kind whose calls are part of the turn's durable execution. What a call starts, signals and waits for is recorded, so a replay repeats none of it; what it starts is named after the model's call; it reads changing state and sends signals in recorded steps, because code between durable operations runs again on replay (Orleans' analyzers flag reads outside them). A signal goes through a call that returns the target's answer: a durable execution's own send to another grain can't see a rejection. MCP Tasks and `Orleans.Durable.Http` tools are durable tools, and so is a tool that starts or answers a workflow.
- Tools that observe a durable task call an ordinary grain method: durable code, a step included, can't poll a task.

**Acceptance criteria**
- [ ] A tool that completes hours later resumes the turn, including across silo restarts
- [ ] A crash inside a durable tool starts nothing twice, and a crash after its send, once the target has moved on, sends to what the first run read
- [ ] Cancelling a parked turn ends only its wait; detached work carries on

### P2-07 · Tool approvals (human-in-the-loop)
Labels: area:ai, area:security
Depends on: P2-03
Design: §5.1 (Approvals), §11

**Scope**
- Policy `always | never | when(expr)`; `io.oagents.approval.requested.v1` event; `DurableSignal<ApprovalDecision>` wait with timeout and escalation; approver identity journaled; approve/deny API.
- Each request waits for its own occurrence of the signal (`For(requestId)`), raced against a durable deadline. The signal stays open after the deadline while the task runs on, so the API closes a request at its deadline and rejects decisions for closed requests; an escalation waits for a new occurrence; duplicates and conflicts are reported. A decision recorded before the deadline can still lose the race, because a signal's wait is recorded only when the execution resumes, so when the deadline wins, the request closes in a step that honours a decision the API took (spike S7).

**Acceptance criteria**
- [ ] Approval waits survive restarts; timeout escalates; decisions are auditable
- [ ] A repeated or conflicting decision answers no other request, and a late one is rejected
- [ ] A decision the API accepted before the deadline is honoured, even when the deadline wins the race
- [ ] A deadline fires after its silo crashed, with nobody calling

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
- Token, cost, turn and wall-clock budgets at agent, session and tenant level; `io.oagents.budget.exhausted.v1` events; cost metrics by agent/tenant/model.

**Acceptance criteria**
- [ ] Budget overrun stops the turn and emits the event
- [ ] Cost metrics visible in Prometheus

### P2-10 · Streaming drafts to clients
Labels: area:ai, area:interop
Depends on: P2-02, P0-05
Design: §5.1 (Streaming)

Productize spike S3.

**Scope**
- Tokens written as drafts on the conversation log by the turn's model step, which commits the reply as one entry with its recorded result. Fragments are provisional and the committed message is authoritative: closing a draft discards the items its readers haven't read (spike S3, upstream issue 1).
- Resumable read API consumed by the gateway: the `epoch:sequence[:draftId:position]` resume token; keep-alives on idle reads; a resilient reader that reads again when a read fails, ends unsealed or stays silent, and leaves dead reads to finish in the background (an Orleans enumeration whose silo died hangs until the response timeout; upstream issue 2).
- Idempotent submission: the user message's ID is the turn's ID, and the log, not the task ID, guards against a second turn (Durable Tasks forgets a result after `ResultRetentionPeriod`).
- Abandoned drafts reported with their reason and message: model failure, cancellation, lost activation.
- One reply streams per session at a time: the agent's grain isn't reentrant, so the token's single draft position suffices while turns overlap (spike S7).
- Metrics: fragments streamed vs delivered with the commit, re-reads by reason, time to detect a dead read. The keep-alive interval and the silence limit are settings.

**Acceptance criteria**
- [ ] Reconnecting clients resume without loss or duplication
- [ ] A silo crash mid-reply stays inside the client's stream: the loss is reported and the replacement streams, within the silence limit
- [ ] A turn's journal writes don't grow with its number of fragments

### P2-11 · Gateway v1: HTTP/SSE API with authentication
Labels: area:interop, area:security
Depends on: P2-10, P2-07
Design: §3, §9.3

**Scope**
- ASP.NET Core gateway: send / publish / ask endpoints, SSE streams, approvals API; OIDC/JWT authentication; Orleans client or co-hosted mode.
- SSE keep-alives to clients as comment lines, so proxies and ingresses keep idle streams open; ASP.NET Core's SSE formatter writes no comments (spike S3).
- Dead silos: in co-hosted mode, membership also breaks a dead silo's reads; in client mode only the silence limit does (spike S3).
- Spike S4 verified both on kind:
  - A conversation's silo killed mid-reply: the client, connected to another pod, received the replacement 6.5 s later on the same connection.
  - Through a proxy that closes responses idle for 10 s, comment keep-alives every 4 s held a stream open; without them it was cut at 10 s.
- Draining silos fail in-flight calls with `SiloUnavailableException`. The gateway retries idempotent calls, or answers 503 with `Retry-After`; a client needs timeouts too, because Kubernetes routes to a frozen node's pods until the node is marked NotReady, 41–46 s in spike S4.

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

### P2-14 · Acceptance tests: MAF durable-extension agent scenarios
Labels: area:ai
Depends on: P2-06, P2-07, P2-10, P0-09
Design: §5.2

**Scope**
- Single agent, chaining, concurrency, conditionals, HITL, long-running tools, reliable streaming, custom history, history retention — each with crash and cancellation variants.
- Spike S7 reproduced the HITL, long-running tool and reliable streaming scenarios on its prototype, and its gap list (`spikes/S7-MafParity/FINDINGS.md`) becomes tests here, on the productized engine.

**Acceptance criteria**
- [ ] All scenarios green in CI
- [ ] Spike S7's gap list passes:
  - a crash after a tool call, before the model's answer, repeats neither the model call nor the tool;
  - a crash inside a durable tool starts nothing twice, and a crash after its send sends to what the first run read;
  - a long-running tool parks its turn across a crash, the agent answers other messages meanwhile, and cancelling the parked turn ends only its wait, leaving the session's next turn working;
  - a repeated or conflicting approval answers no other request, a late one is rejected, one the API accepted before the deadline stands even when the deadline wins the race, and a deadline fires after a crash with nobody calling;
  - a crash mid-stream reports the lost draft and streams the replacement, cancellation reports its reason, a late reader gets the committed reply, and a session streams one reply at a time

## EPIC P3 · Phase 3 — Workflows & autonomy
Labels: phase-3

Durable workflows (code and graph), the orchestration pattern library, human tasks and the autonomous agent loop.

**Exit criteria**
- [ ] Marketing sample stage 3 (PM-04): campaign workflow and autonomous community manager
- [ ] MAF durable-extension workflow scenarios pass

### P3-01 · Durable workflow engine (code-first)
Labels: area:workflows
Depends on: P2-03
Design: §6.2

**Scope**
- `Workflow<TIn,TOut>` on durable tasks; run grains keyed by run id; `Agent<T>(…).AskAsync`; combinators; `GetVersion`; outputs and progress via the run's durable log; `invoke_workflow` spans.
- A run's status comes from an ordinary grain method, which reads the task through `IDurableTaskManager` with a zero poll timeout: durable code can't poll a task, and a poll of a pending task waits up to 5 s by default. Cancelling a run reaches the agent turns it waits for (spike S7).

**Acceptance criteria**
- [ ] Fan-out/fan-in, timers and crash-resume tests pass
- [ ] Runs pinned to their code version

### P3-02 · Graph workflow model and interpreter core
Labels: area:workflows, area:declarative
Depends on: P3-01, P0-08, P1-10
Design: §6.2, §7.1

**Scope**
- Node types: `agent`, `tool`, `when`/`switch`, `parallel` (join all/any/quorum), bounded `foreach`/`loop`, `human`, `wait`, `emit`, `set`, `subworkflow`, `end`; executed as a durable task.
- Expressions are CEL (ADR-0006): conditions are booleans, and mappings are expressions. `now` is a variable that the run records, so a replayed condition gives the same answer.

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
- Durable human-task records (assignees, deadline, payload schema, UI hints); API and `io.oagents.human-task.created.v1` events; escalation; notifications via tools.
- Each task waits for its own occurrence of a signal, so a response can't answer another task. The API closes a task at its deadline and rejects late responses, because the signal stays open while the workflow runs on; when the deadline wins, the task closes in a step that honours a response the API took, because a response recorded before the deadline can lose the race; repeated and conflicting responses are reported (spike S7).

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

### P3-09 · Acceptance tests: MAF durable-extension workflow scenarios
Labels: area:workflows
Depends on: P3-02
Design: §5.2

**Scope**
- Sequential, concurrent, conditional edges, events, shared state, sub-workflows, HITL and switch routing — with crash variants.

**Acceptance criteria**
- [ ] All scenarios green in CI
- [ ] Spike S7's HITL gap list passes on the workflow engine: a repeated response answers no other round, a response the API took before the deadline stands, a review deadline fires after a crash with nobody calling, cancelling a run stops the agent turn it waits for, and progress is read from journaled events

## EPIC P4 · Phase 4 — Declarative & dynamic agents
Labels: phase-4

Agents and workflows as versioned data: schemas, registry, admission, rollout, the generic declarative agent, the interpreter, and tooling for coding agents.

**Exit criteria**
- [ ] Marketing sample stage 4 (PM-05): fully declarative and extended at runtime by a coding agent

### P4-01 · Resource models and JSON Schemas for all kinds
Labels: area:declarative
Depends on: P1-04
Design: §7.1

**Scope**
- `Agent`, `Workflow`, `EventType`, `ModelProvider`, `ToolServer`, `AgentPolicy`, `Topic` under `oagents.io/v1alpha1`; C# models; generated and published JSON Schemas; examples.
- Spike S5's format is the starting point (`spikes/S5-Declarative/Definitions`):
  - schemas generated by `JsonSchemaExporter` from the C# models, with a transform for descriptions, patterns, ranges and constants, and a test that keeps the published files current;
  - `metadata` limited to what Kubernetes' `ObjectMeta` lets a resource set, with versions in the `app.kubernetes.io/version` label;
  - YAML read by the 1.2 core schema, refusing anchors, aliases, merge keys, non-core tags, duplicate keys and multiple documents, with bounded size and depth;
  - errors with line, column, property and fix;
  - digests: SHA-256 of the RFC 8785 form.
- Decide how `metadata.namespace` maps onto agent types and tenants, and model tools as a choice of exactly one of `function`, `mcp` and `agent`.
- Give schemas' lists and texts `maxItems` and `maxLength`, or let a payload limit stand in for them, so that expressions' cost estimates are bounded (spike S6), as Kubernetes asks of CRDs with CEL rules.
- Consider [CEL Policy](https://github.com/cel-expr/cel-policy)'s YAML format, with variables and first-match outcomes, for `AgentPolicy` (ADR-0012).

**Acceptance criteria**
- [ ] Schemas published and validated against examples in CI

### P4-02 · Definition registry: immutable versions, rollout and rollback
Labels: area:declarative
Depends on: P4-01, P0-07
Design: §7.2

**Scope**
- Journaled `DefinitionRegistry`; content hash + semver; rollout strategies (new instances only, canary by key hash, all + migration); pinning; rollback.
- Start from spike S5's registry (`spikes/S5-Declarative/Registry`): one grain per definition, an append-only list of revisions, registration that adds no revision for content already held, a version label that names one content, rollback by repointing, canaries by a hash of the session key. New sessions read it directly; it needs no cache (about 200,000 lookups/s in S5).
- Decide how pins apply to long-lived entity agents, and how "all + migration" finds the sessions to migrate: the registry can't enumerate grains.
- Record each version's origin (API or custom resource), and keep every version for rollbacks.

**Acceptance criteria**
- [ ] Canary rollout and rollback tested; running sessions keep their version

### P4-03 · Validation and admission pipeline
Labels: area:declarative, area:security
Depends on: P4-02
Design: §7.2, §11

**Scope**
- Schema validation → semantic validation (references resolve, expressions compile, loops bounded) → policy admission (`AgentPolicy`) → optional evaluation gate (shadow/replay) → optional human approval.
- Start from spike S5's `DefinitionValidator`, which runs the first two steps for agents in about 0.2 ms and suggests fixes for typos. Add: rejecting type names that code-defined agents use, and checking that the silos provide every tool and model a rollout needs, since silos with different catalogs run side by side during a rolling update.
- Expressions (spike S6, ADR-0006):
  - Compile them against their variables' schemas, and reject an estimated cost above a budget. Derive the sizes of bound and iteration variables from the AST until Celly does (`spikes/S6-Expressions/UPSTREAM.md`).
  - Add the fix to the messages for the mistakes S6 found: `100.0` for an integer literal in double arithmetic, `==` for `=`, `&&`, `||` and `!` for words, and the CEL equivalents of Power Fx functions.

**Acceptance criteria**
- [ ] Invalid or non-compliant definitions are rejected with actionable errors

### P4-04 · DeclarativeAgent generic grain
Labels: area:declarative, area:ai
Depends on: P4-02, P2-02
Design: §7.2

**Scope**
- One grain type hosts any declarative agent; loads its pinned version on activation; builds the `ChatAgent` pipeline (model, tools, history, budgets, subscriptions).
- Start from spike S5's `DeclarativeAgentGrain`: the first committed turn pins a copy of the version in the same journal write, so a session never asks the registry again; the pipeline is built once per version on each silo. Journal the pinned definition as a JSON object rather than a string.
- Subscriptions route by agent type, but a session follows its pinned version: it must ignore events that only a later version subscribes to.

**Acceptance criteria**
- [ ] A YAML-defined agent behaves like its code-defined equivalent in tests

### P4-05 · Declarative workflow interpreter
Labels: area:declarative, area:workflows
Depends on: P4-02, P3-02
Design: §7.1, §7.2

**Scope**
- YAML `Workflow` → graph model → durable execution; triggers from topics; run keys from event subjects.
- Its `when` conditions and `${…}` mappings are CEL (ADR-0006); spike S6's corpus has the claims example's condition and the marketing campaign's.

**Acceptance criteria**
- [ ] The claims-processing example from the design plan runs end to end

### P4-06 · oagents CLI
Labels: area:devex, area:declarative
Depends on: P4-03
Design: §7.3

**Scope**
- `validate`, `diff`, `register`, `rollout`, `replay`, `eval` against a cluster or offline.
- Offline `validate` and `diff` use the same validator and RFC 8785 digests as the registry (spike S5), so their answers match the cluster's.

**Acceptance criteria**
- [ ] Usable in CI pipelines; documented

### P4-07 · Oagents MCP server for coding agents
Labels: area:declarative, area:interop, area:security
Depends on: P4-03
Design: §7.3

**Scope**
- MCP tools: list/describe agents and event types, validate, register, run test events, get run trace, rollout — authorized and approval-gated.
- `validate_definition` returns the validator's errors as they are: each names a line, a column, a property and a fix (spike S5).
- Instructions/skill bundle so coding agents author definitions correctly. State the CEL environment (variables, types, libraries) as spike S6's prompts do, and build on [cel-expr's CEL skills](https://github.com/cel-expr/skills); `validate_definition` returns the validator's fixes for expressions too.

**Acceptance criteria**
- [ ] A coding agent registers a valid agent through the MCP server; privileged actions require approval

### P4-08 · MAF declarative YAML import/export
Labels: area:declarative, area:interop
Depends on: P4-04
Design: §7.3, §15 (D19)

**Scope**
- Import/export MAF `kind: Prompt` agents; mapped subset of MAF workflow actions; documented unsupported fields.
- MAF's Python package reads YAML 1.1 (`yaml.safe_load`), where unquoted `no`, `yes` and `on` are booleans; Oagents reads YAML 1.2 (spike S5). Convert with that in mind, and quote ambiguous scalars on export.
- Translate MAF's Power Fx to CEL on import (ADR-0006), starting from spike S6's `PowerFxToCel` (`spikes/S6-Expressions/Maf`), which translates 137 of the 138 expressions in MAF's samples and tests:
  - Reject what can't be translated, with the construct named.
  - Report the notes: case, blanks, `upperAscii()`, `First` of an empty table.
  - Map MAF's message functions to Oagents functions, and accept MAF Python's `Concat` of text.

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

## EPIC P5 · Phase 5 — Kubernetes platform
Labels: phase-5

Kubernetes-native operation: Helm, operator and CRDs, KEDA autoscaling, network security, identity, gateway and sandbox integration, and the observability stack. Starts alongside Phase 1.

**Exit criteria**
- [ ] Marketing sample runs on kind (PM-06) and deploys to AKS (PM-07) with autoscaling, policies and dashboards

### P5-01 · Container images and Helm chart
Labels: area:k8s
Depends on: P0-06
Design: §9.1

**Scope**
- Images for silos and gateway; chart with silo pools, downward-API configuration, rollout settings, PDBs, probes; values for membership, journal storage and streams.
- Starts from spike S4's manifests (`spikes/S4-Kubernetes/deploy`):
  - images built with `dotnet publish -t:PublishContainer`, non-root, read-only root filesystem;
  - no service-account token;
  - readiness while the silo is active and not stopping, liveness on the process;
  - `preStop` sleep, a 150 s grace period over a 120 s shutdown timeout, and a memory limit but no CPU limit.
- Values for failure detection (`ProbeTimeout`, `MaxProbeTimeout`), whose defaults P5-09 chooses.
- Values for the journal compaction threshold and, for Redis, `maxmemory` with `noeviction`. Redis holds every journal in memory, and with the provider's default threshold (128 MB per journal) spike S4's Redis was OOM-killed in a loop.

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
- `ScaledObject`s per pool on saturation signals (CPU, memory or activations per silo, turns in flight against their limit, model-call queue wait) and broker lag; conservative scale-in policy (one pod a minute, as spike S4 ran it).
- Inbox depth and age as alerts, not as the main trigger: in spike S4 the silos KEDA added on inbox depth took none of the backlog, because activations stay on their silos and each agent drains at its own pace.
- Measure on AKS, with CPU-bound and IO-bound agents, whether the activation rebalancer, or a placement other than the local-preferring default, lets added silos take load. In spike S4 the default placement put a fan-out's 20 subscribers on one silo.
- Queries over OTLP-pushed gauges use `last_over_time` over three export intervals, so a dead pod's last value doesn't count.

**Acceptance criteria**
- [ ] Load test shows scale-out and safe scale-in without message loss
- [ ] Added silos take part of the load in the scaling test

### P5-04 · Network security: NetworkPolicies, Orleans TLS, mesh guidance
Labels: area:k8s, area:security
Depends on: P5-01
Design: §9.3

**Scope**
- Default-deny NetworkPolicies (silo ports restricted to silo pods, egress via gateway); Orleans TLS between silos; documented mesh port exclusions.

- Spike S4's policies (silo and gateway ports, and Redis, from silos only) and its probe test are the starting point; kind's CNI enforces them.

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
- Collector configuration (k8s attributes, tail sampling, redaction); Prometheus, Tempo and Loki wiring. Metrics go to Prometheus's OTLP receiver, as spike S4 ran them, with the pod and namespace promoted to labels; Grafana dashboards (overview, agents, LLM usage & cost, tools & MCP, workflows & HITL, messaging & backpressure, Orleans, journal); `PrometheusRule` alerts.
- Agent dashboards and alerts by agent type and definition revision, so a rollout can be watched. Orleans labels its metrics by grain type, which is the same for every declarative agent (spike S5).

**Acceptance criteria**
- [ ] Dashboards and alerts shipped in the chart and populated in a demo cluster

### P5-09 · Upgrade and drain runbooks, chaos tests in CI
Labels: area:k8s
Depends on: P5-01, P1-15
Design: §9.1, §16

**Scope**
- Runbooks for rolling upgrades, blue/green (distinct `ClusterId`), scale-in and storage failover; chaos scenarios in CI on kind.
- State migrations in a rollout (P1-04): placement that keeps the agents that a new release migrated on its silos, rather than failing their activations on the old release's until they land on a new one; and a way to migrate every agent of a type, through the journal store's catalog, before a release that stops declaring an old state.
- The chaos test (P1-15) and its kind workflow are the starting point: spike S4's scenarios on the product, including a node that freezes and thaws; add a pod killed mid-reply, and run them against the chart.
- Choose the failure-detection defaults under load on AKS. Orleans' defaults declare a frozen node dead after about a minute; `ProbeTimeout` 2 s with `MaxProbeTimeout` 4 s took 12 s on kind. Watch for false positives under load. Add a runbook for nodes that stop answering.
- First trace the tail that spike S4 left open: with detection at 12 s, some deliveries from publishers on healthy silos still took about 30 s, the default of both Orleans' response timeout and Durable Tasks' `RunnableExecutionWakeupDelay`. The chaos test sees it too, and once saw it in a scale-in, whose slowest delivery took 29.9 s and whose drain 35.7 s, where its other scale-ins took at most 4.1 s and 7–11 s on a laptop, and 16.3 s in CI ([results](chaos.md#results)).

**Acceptance criteria**
- [ ] Rolling upgrade under load passes in CI with no loss

## EPIC P6 · Phase 6 — Interop & multi-language
Labels: phase-6

Open the runtime to other agents, UIs and languages: A2A, OpenAI Responses, AG-UI, MCP exposure, kagent, the worker protocol and a Python prototype.

**Exit criteria**
- [ ] An external A2A agent (e.g., from kagent) and a Python worker take part in the marketing campaign (PM-08)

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
- AG-UI over HTTP + SSE has no resumption (spike S3). A run attaches to its turn (the user message's ID is the turn's ID) and restates the conversation with `MESSAGES_SNAPSHOT`. Drafts stream as text-message triads, and the tail a reader missed is sent with the commit. An abandoned draft becomes `TEXT_MESSAGE_END`, a snapshot without it, and `CUSTOM io.oagents.draft.abandoned`. Bound the restating snapshot: skip it when the input matches the log, or window it.
- Every AG-UI event validated against the published schema in CI (spike S3's test); tool-call, reasoning and interrupt events added.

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
- Start from the Phase 0 baseline (`docs/vnext/performance-baseline.md`): its scenarios become benchmarks on the product, and the measurements it lists as missing are added.

**Acceptance criteria**
- [ ] Benchmarks run in CI with published baselines
- [ ] Every scenario of the Phase 0 baseline runs on the product

### PX-04 · Templates: dotnet new oagents-app / oagents-agent
Labels: area:devex
Depends on: P1-13
Design: §12

**Scope**
- Project and item templates including Aspire AppHost, a sample agent, tests and deployment manifests, from P1-13's starter app (`samples/starter`).

**Acceptance criteria**
- [ ] `dotnet new oagents-app` runs locally out of the box

### PX-05 · Port the support-center and gh-flow samples (optional)
Labels: area:devex
Depends on: PM-04
Design: §12

Optional, after the canonical sample reaches stage 3: the other legacy samples showcase additional patterns.

**Scope**
- Support center: router (the legacy Dispatcher), specialist agents with handoff, approvals for sensitive actions.
- gh-flow: product manager, dev lead, developer and reviewer agents with GitHub tools via MCP.

**Acceptance criteria**
- [ ] Each runs locally via Aspire with its own README

<!-- BACKLOG:END -->
