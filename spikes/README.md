# Spikes

The Phase 0 spikes (P0-03 … P0-09) test the riskiest assumptions before Phase 1 builds on them. Each spike has its own folder with runnable code, usually tests, and a `FINDINGS.md` that answers its question and feeds the related ADR. Spikes are in `Oagents.slnx`, so CI keeps their evidence reproducible until the productized feature replaces them; then the spike is deleted.

| Spike | Item | Question | Findings |
|---|---|---|---|
| S1 | P0-03 | Can an agent turn run as a durable task, with each model and tool call recorded once, surviving a silo crash and supporting cancellation? | [S1-DurableTurn](S1-DurableTurn/FINDINGS.md) |
| S2 | P0-04 | Which transport carries topic fan-out: the durable outbox and inbox, or NATS JetStream streams? Measured for throughput, latency, ordering, backpressure, dead letters and crash recovery on three silos | [S2-Messaging](S2-Messaging/FINDINGS.md) |
| S3 | P0-05 | Can replies stream through durable log drafts to SSE and AG-UI 1.0 clients, resuming after disconnects without loss or duplication, reporting abandoned drafts, and at what cost? | [S3-Streaming](S3-Streaming/FINDINGS.md) |
| S4 | P0-06 | Does the Kubernetes deployment model hold: silos configured from the downward API with Redis membership and journals, rolling updates and scale-in without loss, crashes and frozen nodes, KEDA autoscaling, network policies and the OTLP metrics pipeline, on kind? | [S4-Kubernetes](S4-Kubernetes/FINDINGS.md) |
| S5 | P0-07 | Can agents be defined in YAML and registered at runtime, as immutable versions run by one generic grain, with running sessions pinned to their version, new sessions on the active one, and rollback? What do validation, registration and pinning cost? | [S5-Declarative](S5-Declarative/FINDINGS.md) |
| S6 | P0-08 | Which expression language do workflow conditions, approval rules, policies, filters and mappings use: CEL or Power Fx? Compared in .NET for maturity, speed, containment of hostile expressions, error messages, portability, how reliably models write them, and MAF compatibility | [S6-Expressions](S6-Expressions/FINDINGS.md) |
| S7 | P0-09 | Do the human-in-the-loop, long-running tool and reliable streaming scenarios of MAF's Durable Task extension run on the S1 turn engine, and how do their crash and cancellation semantics differ? | [S7-MafParity](S7-MafParity/FINDINGS.md) |

The [Phase 0 review](../docs/vnext/04-phase-0-review.md) (P0-10) consolidates them: a go on D1, the [performance baseline](../docs/vnext/performance-baseline.md), and the upstream issues their `UPSTREAM.md` files drafted.
