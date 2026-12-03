# Oagents vNext — Phase 0 review

> **Status:** v1.0 · **Date:** 2026-12-03 · Item P0-10 · Decides the go/no-go on D1 ([ADR-0001](adr/0001-durable-first.md)), publishes the [performance baseline](performance-baseline.md), and tracks the upstream issues that the spikes found
> **Inputs:** spikes S1–S7 ([`spikes/`](../../spikes/README.md)), each with its findings; the [design plan](02-design-plan.md) and the [backlog](03-implementation-plan.md)

## 1. Decision: go

Oagents vNext stays **durable-first**: it targets `net11.0` and builds on `Microsoft.Orleans.Durable` (D1, ADR-0001).

- **The spikes answered yes to every question D1 depends on.** They ran agent turns, messaging between agents, streaming, Kubernetes operations, declarative agents and MAF's durable scenarios on `Microsoft.Orleans.Durable` `10.0.0-nightly.20261130.2.alpha.1` (dotnet/orleans `8ff8c03`), and met all their acceptance criteria (§2).
- **Nothing they found blocks it.** They found 21 problems in Orleans. Each has a workaround in Oagents or a design rule that avoids it, and none needs a fork. One feature waits on upstream: the `stream` transport stays experimental until the NATS JetStream provider's defects are fixed, or Oagents owns that integration (ADR-0004, P1-07).
- **The alternative costs more than the risk it removes.** Stable-first (D1-b) would rebuild in Oagents what the spikes just validated: journaled state with streaming drafts, transactional messaging, durable timers, and replayed executions with signals and cancellation (§5).
- **The risks are the ones ADR-0001 named, now measured.** APIs and persisted formats can change until Orleans.Durable is stable, builds depend on the nightly feed, and some defaults need care on Kubernetes. §3 lists what keeps them contained, and §4 when to reopen the decision.

## 2. What Phase 0 had to show

| D1 depends on | Spikes | Shown | Carried into the backlog |
|---|---|---|---|
| Agent turns that resume after a crash without repeating a model or tool call, and stop when cancelled | [S1](../../spikes/S1-DurableTurn/FINDINGS.md), [S7](../../spikes/S7-MafParity/FINDINGS.md) | ✅ Each model and tool call is a step, recorded once, for 0.15–0.17 ms and one journal write. A crash repeats only the step in flight, whose tool call keeps its idempotency key. Cancellation carries its reason down to turns on other grains. MAF's human-in-the-loop, long-running tool and reliable streaming scenarios run with stronger guarantees than its durable extension gives them | Idempotency keys, journaled type aliases and the turn rules (P2-03); durable tools (P2-06); approvals and human tasks that close at their deadline (P2-07, P3-05) |
| Events between agents applied exactly once, published atomically with state, without a broker | [S2](../../spikes/S2-Messaging/FINDINGS.md), [S4](../../spikes/S4-Kubernetes/FINDINGS.md) | ✅ Every event applied once for every subscriber, in memory and on Redis on kind. Delivery resumed 1.6–1.8 s after a silo crash, with no help | Contained handler failures, backpressure as an alarm, payload-once fan-out and a deliberate deduplication window (P1-06); ordered topics opt-in (ADR-0015); `stream` experimental (P1-07) |
| Replies that stream without journaling each fragment, and resume after a disconnect | [S3](../../spikes/S3-Streaming/FINDINGS.md) | ✅ Three journal writes per turn whatever its length, and about 1 ms added at p50. Native clients resume from a token, and lost drafts are reported | The committed message is authoritative; keep-alives and the resilient reader (P2-10, P2-11) |
| Silos that run on Kubernetes through rolling updates, scale-in, crashes and autoscaling | [S4](../../spikes/S4-Kubernetes/FINDINGS.md) | ✅ No delivery lost or applied twice through a rolling update, a scale-in of three silos, a SIGKILL and a frozen node, under load. A planned change cost about a second, a crash a few | Failure detection for frozen nodes and the untraced 30 s tail (P5-09); scaling on saturation, not backlog (P5-03); Redis compaction and memory (P5-01) |
| Agents registered at runtime, with sessions pinned to their version | [S5](../../spikes/S5-Declarative/FINDINGS.md) | ✅ A YAML definition registered while the silos run is validated in 0.2 ms, versioned by content and run by one generic grain. A session keeps its version through crashes, and never asks the registry again | The JSON journal's metadata and size (P1-02); the registry (P4-02) |
| Expressions that replay deterministically and can't take a silo down | [S6](../../spikes/S6-Expressions/FINDINGS.md) | ✅ CEL on Celly has no clock or randomness, an iteration budget and bounded nesting (ADR-0006) | The expression engine in the policy hooks (P1-10) |

## 3. Conditions of the go

The go holds while Oagents keeps to these:

- **A narrow surface of Orleans.Durable.** Oagents owns the entry points: the agent base and its context, routing and transports, the turn engine, workflow runs and the registry. Application code sees only the Orleans.Durable types that the programming model names: durable state collections such as `IDurableValue<T>` (design plan §4.4) and, in code-first workflows, `DurableTask<T>`, `DurableSignal<T>` and their combinators (§6.2). P1-02 lists them, and a public API check in CI keeps others out, so that an upstream change, or the fallback, stays inside Oagents.
- **Deliberate upgrades.** The nightly build stays pinned. An upgrade is a pull request of its own, which runs the whole solution, the spikes included, and the kind workflow. Journal fixtures (P1-04) catch a change of persisted format before it strands pending work.
- **Stable persisted names.** Journaled types carry aliases, third-party types are journaled inside Oagents-owned records, and durable entry points live on Oagents' runtime interfaces, because Orleans records a grain interface by its CLR name (spike S1).
- **Upstream engagement.** The issues in §7 are filed and tracked, and a fix lets Oagents drop its workaround.
- **Orleans.Durable on NuGet before Oagents' first preview,** so that users don't need the nightly feed (ADR-0002).

## 4. When to reopen D1

Reopen D1, with D1-b as the fallback, if:

- Orleans.Durable's direction or timeline changes materially: a primitive that Oagents builds on is dropped, for example, or the packages won't be published before Oagents needs its first preview.
- A defect loses or duplicates effects, and neither upstream nor Oagents can fix it. The chaos tests (P1-15, P5-09) keep looking for one.
- A change of persisted format comes without a migration path, so that pending turns, workflows or messages can't be recovered.

The fallback gets more expensive with every application built on Oagents, because applications use the Orleans.Durable types of §3. Until the first preview, it changes only Oagents and its samples.

## 5. The fallback, D1-b: stable-first

What Oagents would build or adopt on stable Orleans 10.4 (`net10.0`) for each Orleans.Durable feature it uses ([analysis §4](01-analysis.md#4-orleans-10x-and-microsoftorleansdurable--the-substrate)):

| Orleans.Durable feature | Oagents uses it for | On stable Orleans |
|---|---|---|
| Journaling: durable collections and `IDurableLog<T>` | Agent state, conversations and registries, with one journal write per handler | `JournaledGrain` with a log-consistency provider of Oagents' own over an append store, since the built-in ones keep snapshots or the whole log in one record; or `IPersistentState`, which rewrites the whole state on every write |
| Drafts of `IDurableLog<T>` | Replies that stream without journaling each fragment (S3) | A broadcast of Oagents' own per activation, with its own resume tokens |
| Durable messaging: inbox and outbox | Effectively-once events and commands, atomic with state (S2) | An outbox in the sender's state and deduplication in the receiver's, with Oagents' own delivery, retries and dead letters; or a broker stream with deduplicating subscribers, as S2 measured for NATS |
| Durable Jobs | Deadlines, wake-ups and schedules | Reminders, whose period is a minute or more by default, plus a scheduler of Oagents' own for shorter times |
| Durable Tasks | Turns, workflows, approvals and cancellation (S1, S7) | A recorded-step engine of Oagents' own: the turn engine (ADR-0014) records its steps explicitly already, but replay, child tasks, signals, durable delays and cancellation would be new. Or an external engine, such as Temporal or Durable Task Scheduler |
| `Orleans.Durable.Http` | Long-running HTTP tools | Idempotency keys and callbacks of Oagents' own |

- **The cost.** Each row is a subsystem that Orleans.Durable's maintainers build with analyzers, fixtures and tests. Oagents would own all of them, roughly the runtime's whole durability layer, and the persisted formats they write.
- **What D1-b leaves alone:** `Oagents.Abstractions`, definitions and their schemas, the expression engine, the gateway's protocols, and the Kubernetes model.

## 6. Decisions at the end of Phase 0

Phase 0 recorded every decision D1–D20 as an ADR (P0-02). Under the [ADR process](adr/README.md#status), a Proposed ADR is the recommended default that work proceeds on, and it becomes Accepted when its confirmation holds. So the epic's exit criterion is met when every decision is recorded, and those that Phase 0 could confirm are Accepted; the backlog now says so.

| ADR | Status | Phase 0 evidence | Confirmed by |
|---|---|---|---|
| [ADR-0001](adr/0001-durable-first.md) durable-first | Accepted: **go** | S1–S7 | This review |
| ADR-0003, [0004](adr/0004-per-topic-transports.md), [0006](adr/0006-expression-language.md), [0007](adr/0007-definition-registry-and-crds.md), [0012](adr/0012-cel-policies.md), [0014](adr/0014-explicit-turn-engine.md), [0015](adr/0015-topic-ordering.md), 0016, 0020 | Accepted | S1, S2, S5, S6, S7 | Their spikes and reviews |
| [ADR-0002](adr/0002-release-alignment.md) release alignment | Proposed | — | Orleans.Durable's stable release plan |
| [ADR-0005](adr/0005-json-schema-first.md) JSON Schema first | Proposed | S5 generated the definitions' schema from the C# model; S6 typed expression variables by JSON Schemas | The schema compatibility suite (P1-04) |
| [ADR-0008](adr/0008-dotnet-operator.md) .NET operator | Proposed | — | P5-02 |
| [ADR-0009](adr/0009-clean-break.md) clean break | Proposed | — | The migration guide (PX-01) |
| [ADR-0010](adr/0010-drop-dapr-variant.md) drop the Dapr variant | Proposed | — | None planned; it stays the default unless revisited |
| [ADR-0011](adr/0011-journal-storage.md) journal storage | Proposed | S4 ran the durability scenarios on Redis on kind | The kind deployment (PM-06); the PostgreSQL provider request (§7) |
| [ADR-0013](adr/0013-v1-pattern-scope.md) seven patterns | Proposed | — | P3-03, P3-04 |
| [ADR-0017](adr/0017-agent-identity.md) agent identity | Proposed | — | P5-05, PX-02 |
| [ADR-0018](adr/0018-ecosystem-integration.md) ecosystem integration | Proposed | — | P5-06, P5-07, P6-04 |
| [ADR-0019](adr/0019-maf-workflow-compatibility.md) MAF workflows | Proposed | S6 translated 137 of the 138 Power Fx expressions in MAF's samples and tests to CEL; S7 ran MAF's durable scenarios | P4-08, P6-08 |

## 7. Upstream issues

The spikes drafted 35 issues for six projects, and ADR-0011 asks for a PostgreSQL journal provider. Two drafts report what an open issue already does, so they become comments that add the spike's data. Every draft was checked again on 2026-12-03: Orleans' `main` was still at the spikes' commit `8ff8c03`, Celly 1.2.1 and Power Fx 1.8.1 were the latest releases, and no open issue in the six projects reported the others. Agent Framework's repository accepts issues only from Microsoft contributors until it is restored ([microsoft/agent-framework#10462](https://github.com/microsoft/agent-framework/issues/10462)).

<!-- upstream-table:start -->
| # | Problem | Project | Draft | Filed |
|--:|---|---|---|---|
| 1 | `DurableTaskReplayAnalyzer` throws `IndexOutOfRangeException` for a `DurableTask.Run` lambda in a loop | Orleans | [S1](../../spikes/S1-DurableTurn/UPSTREAM.md#1-durabletaskreplayanalyzer-throws-indexoutofrangeexception-for-a-durabletaskrun-lambda-in-a-loop) | To file |
| 2 | Durable task method identity names grain interfaces by CLR name, ignoring `[Alias]` | Orleans | [S1](../../spikes/S1-DurableTurn/UPSTREAM.md#2-durable-task-method-identity-names-grain-interfaces-by-clr-name-ignoring-alias) | To file |
| 3 | Durable messaging: a handler exception dead-letters every message that was due with it | Orleans | [S2](../../spikes/S2-Messaging/UPSTREAM.md#1-durable-messaging-a-handler-exception-dead-letters-every-message-that-was-due-with-it) | To file |
| 4 | Durable messaging: retries can't be faster than about a second, and backpressure retries ignore the receiver's capacity | Orleans | [S2](../../spikes/S2-Messaging/UPSTREAM.md#2-durable-messaging-retries-cant-be-faster-than-about-a-second-and-backpressure-retries-ignore-the-receivers-capacity) | To file |
| 5 | NATS streams: a publish that JetStream rejects completes successfully, and the event is lost | Orleans | [S2](../../spikes/S2-Messaging/UPSTREAM.md#3-nats-streams-a-publish-that-jetstream-rejects-completes-successfully-and-the-event-is-lost) | To file |
| 6 | NATS streams: throughput stalls at one batch per 10 s once a batch is unacknowledged | Orleans | [S2](../../spikes/S2-Messaging/UPSTREAM.md#4-nats-streams-throughput-stalls-at-one-batch-per-10-s-once-a-batch-is-unacknowledged) | Duplicate of dotnet/orleans#11572: a comment adds the spike's data |
| 7 | NATS streams: recovery from a silo crash waits for JetStream's AckWait, and every delivered event is redelivered | Orleans | [S2](../../spikes/S2-Messaging/UPSTREAM.md#5-nats-streams-recovery-from-a-silo-crash-waits-for-jetstreams-ackwait-and-every-delivered-event-is-redelivered) | To file |
| 8 | NATS streams: a failing handler blocks its subscription, then the event is dropped without a dead letter | Orleans | [S2](../../spikes/S2-Messaging/UPSTREAM.md#6-nats-streams-a-failing-handler-blocks-its-subscription-then-the-event-is-dropped-without-a-dead-letter) | To file |
| 9 | NATS streams: WorkQueue retention allows no replay and no other consumers | Orleans | [S2](../../spikes/S2-Messaging/UPSTREAM.md#7-nats-streams-workqueue-retention-allows-no-replay-and-no-other-consumers) | To file |
| 10 | Durable log drafts: closing a draft discards the items its followers haven't read | Orleans | [S3](../../spikes/S3-Streaming/UPSTREAM.md#1-durable-log-drafts-closing-a-draft-discards-the-items-its-followers-havent-read) | To file |
| 11 | `IAsyncEnumerable` grain calls: a caller learns that the enumeration's silo died only after the response timeout | Orleans | [S3](../../spikes/S3-Streaming/UPSTREAM.md#2-iasyncenumerable-grain-calls-a-caller-learns-that-the-enumerations-silo-died-only-after-the-response-timeout) | To file |
| 12 | Durable log: draft item and abandonment events carry no epoch | Orleans | [S3](../../spikes/S3-Streaming/UPSTREAM.md#3-durable-log-draft-item-and-abandonment-events-carry-no-epoch) | To file |
| 13 | Durable messaging: a receiver silo that stops answering stalls the sender's deliveries to every other receiver | Orleans | [S4](../../spikes/S4-Kubernetes/UPSTREAM.md#1-durable-messaging-a-receiver-silo-that-stops-answering-stalls-the-senders-deliveries-to-every-other-receiver) | To file |
| 14 | Membership: a silo that freezes is declared dead only after the connection-liveness window, a minute by default | Orleans | [S4](../../spikes/S4-Kubernetes/UPSTREAM.md#2-membership-a-silo-that-freezes-is-declared-dead-only-after-the-connection-liveness-window-a-minute-by-default) | To file |
| 15 | Redis journals: compaction by an absolute size grows Redis's memory with every grain, or rewrites large states often | Orleans | [S4](../../spikes/S4-Kubernetes/UPSTREAM.md#3-redis-journals-compaction-by-an-absolute-size-grows-rediss-memory-with-every-grain-or-rewrites-large-states-often) | To file |
| 16 | Durable messaging: an inbox's deduplication records make a busy receiver's state grow with its traffic | Orleans | [S4](../../spikes/S4-Kubernetes/UPSTREAM.md#4-durable-messaging-an-inboxs-deduplication-records-make-a-busy-receivers-state-grow-with-its-traffic) | To file |
| 17 | JSON journal: without Durable Jobs, no grain can activate until the app adds metadata for Orleans' own types | Orleans | [S5](../../spikes/S5-Declarative/UPSTREAM.md#1-json-journal-without-durable-jobs-no-grain-can-activate-until-the-app-adds-metadata-for-orleans-own-types) | Duplicate of dotnet/orleans#11499: a comment adds the spike's data |
| 18 | JSON journal: entries escape every non-ASCII character, whatever encoder the options set | Orleans | [S5](../../spikes/S5-Declarative/UPSTREAM.md#2-json-journal-entries-escape-every-non-ascii-character-whatever-encoder-the-options-set) | To file |
| 19 | `math.greatest()` and `math.least()` of a list that isn't a literal fail at runtime | Celly | [S6](../../spikes/S6-Expressions/UPSTREAM.md#celly-1-mathgreatest-and-mathleast-of-a-list-that-isnt-a-literal-fail-at-runtime) | To file |
| 20 | Cancellation is observed late, and doesn't stop the evaluation | Celly | [S6](../../spikes/S6-Expressions/UPSTREAM.md#celly-2-cancellation-is-observed-late-and-doesnt-stop-the-evaluation) | To file |
| 21 | The cost estimate gives `string()` of a number no size bound | Celly | [S6](../../spikes/S6-Expressions/UPSTREAM.md#celly-3-the-cost-estimate-gives-string-of-a-number-no-size-bound) | To file |
| 22 | The cost estimate asks the host for the sizes of bound and iteration variables | Celly | [S6](../../spikes/S6-Expressions/UPSTREAM.md#celly-4-the-cost-estimate-asks-the-host-for-the-sizes-of-bound-and-iteration-variables) | To file |
| 23 | A long chain of binary operators overflows the stack | Power Fx | [S6](../../spikes/S6-Expressions/UPSTREAM.md#power-fx-1-a-long-chain-of-binary-operators-overflows-the-stack) | To file |
| 24 | `Sequence()` has no bound, and ignores deadlines and budgets | Power Fx | [S6](../../spikes/S6-Expressions/UPSTREAM.md#power-fx-2-sequence-has-no-bound-and-ignores-deadlines-and-budgets) | To file |
| 25 | The governor is asked before allocating only in `Substitute` | Power Fx | [S6](../../spikes/S6-Expressions/UPSTREAM.md#power-fx-3-the-governor-is-asked-before-allocating-only-in-substitute) | To file |
| 26 | The 1.8.1 package's assemblies are stamped 1.99.0-local | Power Fx | [S6](../../spikes/S6-Expressions/UPSTREAM.md#power-fx-4-the-181-packages-assemblies-are-stamped-1990-local) | To file |
| 27 | `DeepResearch.yaml` has an expression that doesn't parse | Agent Framework | [S6](../../spikes/S6-Expressions/UPSTREAM.md#maf-1-deepresearchyaml-has-an-expression-that-doesnt-parse) | To file |
| 28 | Python samples use a `Concat` of text that Power Fx rejects | Agent Framework | [S6](../../spikes/S6-Expressions/UPSTREAM.md#maf-2-python-samples-use-a-concat-of-text-that-power-fx-rejects) | To file |
| 29 | A message shows its format string | Cel.NET | [S6](../../spikes/S6-Expressions/UPSTREAM.md#celnet-1-a-message-shows-its-format-string) | To file |
| 30 | Parse errors are also printed to the console | Cel.NET | [S6](../../spikes/S6-Expressions/UPSTREAM.md#celnet-2-parse-errors-are-also-printed-to-the-console) | To file |
| 31 | A durable task's status read waits up to 5 s by default | Orleans | [S7](../../spikes/S7-MafParity/UPSTREAM.md#1-dotnetorleans-a-durable-tasks-status-read-waits-up-to-5-s-by-default) | To file |
| 32 | A signal can't be closed at a deadline, and a durable sender can't see a rejection | Orleans | [S7](../../spikes/S7-MafParity/UPSTREAM.md#2-dotnetorleans-a-signal-cant-be-closed-at-a-deadline-and-a-durable-sender-cant-see-a-rejection) | To file |
| 33 | A signal recorded before a deadline can lose the race to it | Orleans | [S7](../../spikes/S7-MafParity/UPSTREAM.md#3-dotnetorleans-a-signal-recorded-before-a-deadline-can-lose-the-race-to-it) | To file |
| 34 | Samples 05 and 06 let a repeated response answer the next review round | MAF Durable Task extension | [S7](../../spikes/S7-MafParity/UPSTREAM.md#4-microsoftagent-framework-durable-extension-samples-05-and-06-let-a-repeated-response-answer-the-next-review-round) | To file |
| 35 | Sample 07's stream doesn't separate a run's attempts or a conversation's runs | MAF Durable Task extension | [S7](../../spikes/S7-MafParity/UPSTREAM.md#5-microsoftagent-framework-durable-extension-sample-07s-stream-doesnt-separate-a-runs-attempts-or-a-conversations-runs) | To file |
| 36 | A PostgreSQL journal storage provider (feature request) | Orleans | [ADR-0011](#appendix-a-a-postgresql-journal-provider) | To file |
<!-- upstream-table:end -->

Each issue starts with the version it was found on and ends with a link to its spike, whose tests reproduce it. A fix lets Oagents drop the workaround that the spike's findings describe.

## 8. Performance baseline

The [performance baseline](performance-baseline.md) collects the spikes' measurements, with how they were taken and how to run them again. Its headline numbers:

| Area | Measure | Baseline |
|---|---|---|
| Durable turns | Overhead per recorded step | 0.15–0.17 ms, 1.09 journal appends |
| Messaging, 10 subscribers, 100 events/s per publisher | Delivery latency, p50 / p99 | 0.7 / 9.9 ms in memory; 1.5 / 3.0 ms on Redis |
| Messaging, a burst on three silos | Deliveries/s | 48,044 in memory; 27,212 on Redis |
| Streaming | Journal writes per turn; latency added at p50 | 3, whatever the reply's length; about 1 ms |
| Kubernetes | A crashed silo process: declared dead; slowest delivery | 1.1–1.4 s; 1.9–2.2 s |
| Kubernetes | A frozen node: declared dead | 65 s by default; 12 s tuned |
| Declarative agents | A session's first turn, p50; registry lookups | 3.0–3.3 ms; 187,000–290,000/s |
| Expressions | A policy, evaluated on 10 threads | 6.5–6.7 million/s |

## Appendix A. A PostgreSQL journal provider

ADR-0011 has Oagents contribute a PostgreSQL journal provider to Orleans rather than own one. This is the request, as filed on `dotnet/orleans` with the title "Journaling: a PostgreSQL journal storage provider":

<!-- issue-body:start -->
`Microsoft.Orleans.Durable` stores journals in Azure Blob storage, Azure Table storage, S3 and Redis, and Durable Jobs keep their shards in journals too. Clustering, the grain directory, grain persistence and reminders also run on ADO.NET databases, PostgreSQL among them, but journaling doesn't.

**Why it matters.** Teams that run Orleans on Kubernetes outside Azure, or on premises, often operate PostgreSQL already, and would rather not add an object store, or a Redis that holds every journal in memory. [Oagents vNext](https://github.com/microsoft/project-oagents/tree/vNext), an agent runtime built on Orleans.Durable, targets such clusters. In its Kubernetes spike, a Redis journal store needed a low compaction threshold and a memory limit to stay up ([findings](https://github.com/microsoft/project-oagents/blob/74ee2870c8c78f5bcc545d7fc3d3cd75c1dfbcb8/spikes/S4-Kubernetes/FINDINGS.md#redis)).

**Proposal.** A provider that implements `IJournalStorageProvider`, `IJournalStorage` and `IJournalStorageCatalog` on PostgreSQL:

- A journal's segments are rows of an append-only table, keyed by journal and position. An append inserts its segment in a transaction that checks the journal's version, so that a write is whole and conditional, as `IJournalStorage` requires.
- `ReplaceAsync`, which compaction uses, replaces a journal's rows in one transaction.
- A journal's metadata is a row of its own, and the catalog is a query over journals.

**Questions:**

- Would you accept this as a contribution? Oagents would like to build it, with tests modelled on the existing providers'.
- ADO.NET with a script per database, as the other ADO.NET providers do, or PostgreSQL first, through Npgsql?
- Is there a conformance suite for journal providers that a new one should pass?
<!-- issue-body:end -->
