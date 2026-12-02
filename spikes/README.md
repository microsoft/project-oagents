# Spikes

The Phase 0 spikes (P0-03 … P0-09) test the riskiest assumptions before Phase 1 builds on them. Each spike has its own folder with runnable code, usually tests, and a `FINDINGS.md` that answers its question and feeds the related ADR. Spikes are in `Oagents.slnx`, so CI keeps their evidence reproducible until the productized feature replaces them; then the spike is deleted.

| Spike | Item | Question | Findings |
|---|---|---|---|
| S1 | P0-03 | Can an agent turn run as a durable task, with each model and tool call recorded once, surviving a silo crash and supporting cancellation? | [S1-DurableTurn](S1-DurableTurn/FINDINGS.md) |
| S2 | P0-04 | Which transport carries topic fan-out: the durable outbox and inbox, or NATS JetStream streams? Measured for throughput, latency, ordering, backpressure, dead letters and crash recovery on three silos | [S2-Messaging](S2-Messaging/FINDINGS.md) |
