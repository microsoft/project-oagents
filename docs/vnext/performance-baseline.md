# Oagents vNext — Performance baseline

> **Status:** Phase 0 baseline · **Date:** 2026-12-03 · Item P0-10 · The measurements of spikes S1–S6, collected as the reference for later phases; PX-03 turns them into benchmarks that run in CI and publishes a baseline per release · 2026-12-08: P1-10 measures its policies and interceptors on the product, against S6's evaluations (§7); P1-11 measures what its spans cost a delivery (§8); P1-15 runs S4's disruptions on the product (§9)
> **Companions:** [Phase 0 review](04-phase-0-review.md) · [policies and interceptors](policies.md) · [the chaos test](chaos.md)

## How to read it

- **Where it ran.** One laptop: macOS on Apple Silicon, 10 cores, .NET 11. Spikes S1, S2, S3 and S5 ran two or three silos in one process, sharing an in-memory journal store, which S2 and S3 could slow down to model a remote one. Spike S4 ran three silo nodes on kind, on Docker Desktop, with membership, journals and Durable Jobs in Redis 8. Spike S6 measured the expression engines on their own.
- **What carries over.** Latencies and throughputs are this machine's. Counts and ratios carry over: journal writes and bytes per operation, what drafts cost against journaling each fragment, overhead against a direct path, and recovery times that timeouts and probes set. AKS numbers come with P5-09 and PM-07.
- **Versions.** Orleans `10.0.0-nightly.20261130.2` and `Microsoft.Orleans.Durable` `…alpha.1` (dotnet/orleans `8ff8c03`); Celly 1.2.1 and Power Fx 1.8.1.
- **The tables are the spikes' own,** copied from their findings, which describe each setup in full and keep the rows not repeated here.
- **How it's used.** An item that productizes a measured path, such as the durable transport (P1-06), durable turns (P2-03), streaming (P2-10), the registry (P4-02) or the policy hooks (P1-10), measures the same scenario on the product and compares it with these rows. PX-03 turns those measurements into the suite that CI runs.

## Headline numbers

| Area | Measure | Baseline | Source |
|---|---|---|---|
| Durable turns | Runtime overhead per recorded step, in-memory journal | 0.15–0.17 ms | [S1](../../spikes/S1-DurableTurn/FINDINGS.md#measurements) |
| Durable turns | Journal per step | 1.09 appends; about 1.3 KB for a short tool result | [S1](../../spikes/S1-DurableTurn/FINDINGS.md#measurements) |
| Messaging, 100 events/s per publisher, 10 subscribers | Latency, p50 / p99 | 0.7 / 9.9 ms in memory; 1.5 / 3.0 ms on Redis | [S2](../../spikes/S2-Messaging/FINDINGS.md#measurements), [S4](../../spikes/S4-Kubernetes/FINDINGS.md#benchmarks-on-redis) |
| Messaging, a burst to 10 subscribers on three silos | Deliveries/s | 48,044 in memory; 27,212 on Redis | [S2](../../spikes/S2-Messaging/FINDINGS.md#measurements), [S4](../../spikes/S4-Kubernetes/FINDINGS.md#benchmarks-on-redis) |
| Messaging, 10 subscribers | Journal per event published | 15.7–16.2 KB in 8.5–26.7 appends | [S2](../../spikes/S2-Messaging/FINDINGS.md#measurements), [S4](../../spikes/S4-Kubernetes/FINDINGS.md#benchmarks-on-redis) |
| Messaging, ordered topic, a burst to 10 subscribers | Deliveries/s | 22,263, none applied out of order | [S2](../../spikes/S2-Messaging/FINDINGS.md#measurements) |
| Messaging, a silo killed mid-delivery | Every delivery arrived | 1.6–1.8 s after the kill, with no help | [S2](../../spikes/S2-Messaging/FINDINGS.md#measurements) |
| Streaming, 100 streams of a paced reply | Latency, p50 / p99, native SSE against the model streamed directly | 2.0 / 15.0 ms against 0.9 / 8.4 ms | [S3](../../spikes/S3-Streaming/FINDINGS.md#measurements) |
| Streaming | Journal per turn | 3 writes and 4.7 KB for 200 fragments; 201 writes if each fragment is journaled | [S3](../../spikes/S3-Streaming/FINDINGS.md#measurements) |
| Streaming on kind, the conversation's silo killed | The replacement reply's first fragment, on the same connection | 6.5–7.3 s | [S4](../../spikes/S4-Kubernetes/FINDINGS.md#streaming) |
| Kubernetes | Rolling update of three silos: duration; slowest delivery | 18.2–18.8 s; 0.4–0.9 s | [S4](../../spikes/S4-Kubernetes/FINDINGS.md#disruptions) |
| Kubernetes | Scale-in from five silos to two: duration; slowest delivery | 10.7–12.7 s; 1.3–3.2 s | [S4](../../spikes/S4-Kubernetes/FINDINGS.md#disruptions) |
| Kubernetes | Silo process killed: declared dead; slowest delivery | 1.1–1.4 s; 1.9–2.2 s | [S4](../../spikes/S4-Kubernetes/FINDINGS.md#disruptions) |
| Kubernetes | Node frozen: declared dead; slowest delivery | 64.7–64.8 s and 66.6–66.7 s by default; 12.1–12.4 s and 30.3–30.7 s tuned | [S4](../../spikes/S4-Kubernetes/FINDINGS.md#disruptions) |
| Kubernetes | KEDA scale-out under a burst | from 2 to 6 silos, ready 41 s into it | [S4](../../spikes/S4-Kubernetes/FINDINGS.md#autoscaling) |
| Declarative agents | Validate a definition | 212–213 µs | [S5](../../spikes/S5-Declarative/FINDINGS.md#measurements) |
| Declarative agents | Register new content, p50 | 0.26–0.29 ms | [S5](../../spikes/S5-Declarative/FINDINGS.md#measurements) |
| Declarative agents | A session's turn, p50: the first (look up and pin the version); later ones; after a reactivation | 3.00–3.27 ms; 0.22 ms; 2.21–2.28 ms | [S5](../../spikes/S5-Declarative/FINDINGS.md#measurements) |
| Declarative agents | Registry lookups | 187,347–290,198/s | [S5](../../spikes/S5-Declarative/FINDINGS.md#measurements) |
| Expressions | Celly: compile, the corpus's mean; evaluate | 21.9–23.1 µs; 167–1,571 ns | [S6](../../spikes/S6-Expressions/FINDINGS.md#measurements) |
| Expressions | Celly: `policy.invoke` on 10 threads | 6.5–6.7 million evaluations/s | [S6](../../spikes/S6-Expressions/FINDINGS.md#measurements) |
| Policies | A check of an agent's send, binding included: tenant isolation; a rule on data; each further rule | 2.5–2.8 µs; 1.4–1.6 µs; about 0.5 µs | [P1-10](#7-policies-and-interceptors-p1-10) |
| Policies | Tenant isolation on 10 threads | 0.80–1.09 million checks/s | [P1-10](#7-policies-and-interceptors-p1-10) |
| Telemetry | A client's deliveries to 20 agents in memory, every span recorded, against none | 6–13 % fewer a second | [P1-11](#8-telemetry-p1-11) |
| Chaos | Deliveries between agents applied exactly once under a rolling update, a scale-in, a killed silo and a frozen node, on kind | 165,000 of 165,000 in every scenario and run | [P1-15](#9-disruptions-on-the-product-p1-15) |

## 1. Durable turns (spike S1)

A turn of 20 tool calls and 2 model calls, several runs, with an in-memory journal store:

| Metric | Value |
|---|---|
| Runtime overhead per recorded step, in-memory journal storage | 0.15–0.17 ms |
| Journal appends per step | 1.09 |
| Journal bytes per step | about 1.3 KB for short tool results; model steps grow with the response, and base64 adds a third |

With real storage, each step adds one storage write to the turn's latency, which is small next to a model call.

## 2. Messaging between agents (spikes S2 and S4)

A topic fan-out: three publishers publish concurrently, every subscriber receives every event, and payloads are 256 bytes. Latency runs from publishing an event to a subscriber applying it, and journal columns count every write in the cluster per event published.

### Durable messaging, in memory (S2)

| Scenario | Deliveries | Deliveries/s | p50 ms | p95 ms | p99 ms | max ms | Arrived out of order | Applied out of order | Journal appends/event | Journal KB/event | Backpressure retries |
|---|--:|--:|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| Burst, 1 subscriber | 3,000 | 2,797 | 41 | 1,038 | 1,043 | 1,043 | 96.4 % | 96.4 % | 1.39 | 1.64 | 163 |
| Burst, 10 subscribers | 30,000 | 48,044 | 310 | 406 | 418 | 426 | 81.1 % | 81.1 % | 12.68 | 16.15 | 0 |
| Burst, 10 subscribers, 5 ms journal writes | 30,000 | 2,410 | 33 | 45 | 53 | 66 | 3.6 % | 3.6 % | 8.50 | 15.99 | 0 |
| Burst, 10 subscribers, ordered | 30,000 | 22,263 | 633 | 847 | 859 | 869 | 79.8 % | 0.0 % | 13.19 | 20.32 | 0 |
| 100 events/s per publisher, 10 subscribers | 9,000 | 2,545 | 0.7 | 5.0 | 9.9 | 62 | 0.2 % | 0.2 % | 26.73 | 16.17 | 0 |
| Overload: 5 ms handler, `MaxCapacity` 5,000 | 600 | 171 | 1,732 | 3,317 | 3,457 | 3,490 | 86.0 % | 86.0 % | 1.34 | 1.64 | 0 |
| Overload: 5 ms handler, `MaxCapacity` 100 | 600 | 19 | 4,544 | 32,063 | 32,202 | 32,239 | 87.2 % | 87.2 % | 2.13 | 2.24 | 1,420 |

- The single-subscriber burst was backpressured at the inbox's default `MaxCapacity` of 1,000; S4's silos set it to 5,000.
- Under overload, backpressure retries collapse throughput: the two overload rows. Oagents treats backpressure as an alarm (P1-06).
- A silo killed mid-delivery: in five runs, every delivery arrived 1.6–1.8 s after the kill, and no effect applied twice.

### Durable messaging, on Redis on kind (S4)

Three silos with journals in Redis, against S2's in-memory journals; snapshots aren't counted.

| Scenario | Deliveries | Deliveries/s | p50 / p95 / p99 / max ms | Appends/event | KB/event | Spike S2, in memory |
|---|--:|--:|---|--:|--:|---|
| 100 events/s per publisher, 10 subscribers | 9,000 | 2,551 | 1.5 / 2.5 / 3.0 / 12.1 | 17.51 | 15.81 | 2,545/s; 0.7 / 5.0 / 9.9 / 62 ms; 26.73 appends, 16.17 KB |
| Burst, 1 subscriber | 3,000 | 3,491 | 2.1 / 3.9 / 7.0 / 12.7 | 2.54 | 1.59 | 2,797/s; 41 / 1,038 / 1,043 / 1,043 ms; 1.39 appends, 1.64 KB |
| Burst, 10 subscribers | 30,000 | 27,212 | 2.7 / 10.0 / 343.4 / 752.0 | 8.53 | 15.72 | 48,044/s; 310 / 406 / 418 / 426 ms; 12.68 appends, 16.15 KB |

### A slow neighbour (S2)

The latency of a fast subscriber while the subscriber of another topic takes 20 ms per event:

| Transport | Fast subscriber's neighbour | Deliveries/s | p50 ms | p99 ms |
|---|---|--:|--:|--:|
| Durable | Equally fast | 10,529 | 0.6 | 1.9 |
| Durable | Slow | 6,531 | 5.5 | 9.1 |
| Stream | Equally fast | 1,999 | 53 | 102 |
| Stream | Slow | 75 | 774 | 3,583 |

### The NATS JetStream stream provider, for reference (S2)

The `stream` transport is experimental until the provider's defects are fixed or Oagents owns the integration (P1-07), which compares with these rows:

| Scenario | Deliveries | Deliveries/s | p50 ms | p95 ms | p99 ms | max ms | Out of order | Journal appends/event | Journal KB/event |
|---|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| Burst, 1 subscriber | 900 | 11 | 30,398 | 70,779 | 70,783 | 80,876 | 0 % | 0 | 0 |
| Burst, 10 subscribers | 9,000 | 111 | 40,474 | 80,881 | 80,889 | 80,891 | 0 % | 0 | 0 |
| Burst, 10 subscribers, `BatchSize` 1,000 | 9,000 | 42,331 | 88 | 109 | 112 | 114 | 0 % | 0 | 0 |
| Burst, 10 subscribers, `BatchSize` 1,000, journaled deduplication | 9,000 | 25,250 | 124 | 187 | 195 | 198 | 0 % | 9.90 | 0.40 |
| 100 events/s per publisher, 10 subscribers | 9,000 | 2,004 | 59 | 104 | 114 | 124 | 0 % | 0 | 0 |
| 100 events/s per publisher, 10 subscribers, `BatchSize` 1,000, 10 ms polling | 9,000 | 1,992 | 5.6 | 23 | 32 | 42 | 0 % | 0 | 0 |

## 3. Streaming replies (spike S3)

Latency runs from the model producing a fragment to the client receiving it, on every conversation's second turn. *Streamed* is the share of fragments that arrived on their own; the rest arrived inside the committed message.

**A paced reply:** 200 fragments, one every 20 ms:

| Route | Streams | Streamed | p50 ms | p95 ms | p99 ms | max ms | Journal appends/turn | Journal KB/turn |
|---|--:|--:|--:|--:|--:|--:|--:|--:|
| Direct (no grain) | 1 | 100 % | 0.7 | 1.2 | 1.7 | 1.9 | — | — |
| Direct (no grain) | 10 | 100 % | 1.3 | 2.2 | 3.0 | 13.8 | — | — |
| Direct (no grain) | 100 | 100 % | 0.9 | 5.3 | 8.4 | 14.0 | — | — |
| Native SSE | 1 | 99.5 % | 1.1 | 2.2 | 11.3 | 14.1 | 3 | 4.7 |
| Native SSE | 10 | 99.5 % | 1.4 | 3.6 | 7.0 | 21.6 | 3 | 4.7 |
| Native SSE | 100 | 99.5 % | 2.0 | 12.2 | 15.0 | 20.3 | 3 | 4.7 |
| AG-UI | 1 | 100 % | 0.9 | 1.6 | 2.7 | 5.7 | 3 | 4.7 |
| AG-UI | 10 | 100 % | 1.4 | 3.3 | 5.3 | 10.4 | 3 | 4.7 |
| AG-UI | 100 | 100 % | 1.7 | 11.6 | 16.2 | 18.9 | 3 | 4.7 |

**An unpaced reply:** 2,000 fragments, as fast as the model writes them, on one stream:

| Route | Streamed | p50 ms | max ms | Journal appends/turn | Journal KB/turn |
|---|--:|--:|--:|--:|--:|
| Direct (no grain) | 100 % | 0.1 | 7.1 | — | — |
| Native SSE | 32.6 % | 5.2 | 5.5 | 3 | 14.5 |
| AG-UI | 20.1 % | 2.5 | 4.5 | 3 | 14.5 |

**Drafting against journaling each fragment:** native SSE, 10 streams, 200 fragments every 20 ms:

| Fragments | Journal write | p50 ms | p99 ms | max ms | Turn s | Journal appends/turn | Journal KB/turn |
|---|--:|--:|--:|--:|--:|--:|--:|
| Drafted | 0 ms | 1.4 | 7.0 | 21.6 | 4.33 | 3 | 4.7 |
| Drafted | 5 ms | 1.8 | 10.9 | 19.8 | 4.34 | 3 | 4.7 |
| Journaled | 0 ms | 1.9 | 10.1 | 11.0 | 4.36 | 201 | 26.7 |
| Journaled | 5 ms | 6.8 | 18.0 | 53.7 | 5.64 | 201 | 26.7 |

**On kind (S4):** a 1,500-fragment reply, read through another pod, with the conversation's silo killed after 100 fragments:

| | Run 1 | Run 2 |
|---|--:|--:|
| Membership declared the silo dead | 6.0 s | 7.1 s |
| The client learned the draft was lost (`PreviousActivation`) | 6.4 s | 7.2 s |
| The replacement reply's first fragment reached the client | 6.5 s | 7.3 s |

## 4. Kubernetes operations (spike S4)

Each disruption runs under a load of 150,000 deliveries, three publishers to ten subscribers on three silos; a delivery is late if it took more than 1 s. Each cell shows run 1, then run 2.

| Scenario | Slowest delivery | Late deliveries | Publish retries | Longest stall | What the cluster did |
|---|--:|--:|--:|--:|---|
| Rolling update | 0.9 s, 0.4 s | 0, 0 | 3, 2 | 3.3 s, 2.7 s | Replaced three silos, one at a time, in 18.2 s and 18.8 s |
| Scale-in from 5 silos to 2 | 1.3 s, 3.2 s | 375, 793 | 1, 0 | 2.6 s, 2.6 s | Drained three silos at once, in 10.7 s and 12.7 s |
| Silo process killed | 2.2 s, 1.9 s | 266, 172 | 3, 2 | 4.0 s, 3.5 s | Declared it dead after 1.4 s and 1.1 s; the restarted silo was active after 1.7 s and 1.3 s |
| Node frozen | 66.6 s, 66.7 s | 33,712, 82,086 | 3, 1 | 67.2 s, 67.2 s | Declared it dead after 64.7 s and 64.8 s; three silos active again 6.1 s after the thaw, both times |
| Node frozen, tuned failure detection | 30.3 s, 30.7 s | 9,074, 58,286 | 3, 1 | 47.0 s, 32.7 s | Declared it dead after 12.1 s and 12.4 s; three silos active again 4.8 s and 6.0 s after the thaw |

**Autoscaling:** KEDA scales the silos between 2 and 6 on the inbox backlog, at 2,000 messages per silo, through a burst to 20 subscribers whose handlers take 20 ms:

| Time | Desired silos | Ready | Inbox backlog |
|--:|--:|--:|--:|
| 0 s | 2 | 2 | 0 |
| 15 s | 4 | 2 | 21,520 |
| 20 s | 4 | 3 | 30,680 |
| 25 s | 4 | 4 | 39,797 |
| 31 s | 6 | 4 | 48,717 |
| 36 s | 6 | 5 | 57,891 |
| 41 s | 6 | 6 | 55,591 |
| 137 s | 5 | 5 | 0 |
| 199 s | 4 | 4 | 0 |
| 255 s | 3 | 3 | 0 |
| 316 s | 2 | 2 | 0 |

The added silos took none of the backlog, which drained at the subscribers' own pace: about 900 messages/s, whatever the number of silos. Pools scale on saturation instead, with inbox depth and age as alerts (P5-03).

## 5. Declarative agents (spike S5)

Two in-process silos and a scripted model that answers at once. Each cell shows run 1, then run 2.

**Validating a definition** of 584 bytes of YAML:

| Stage | Mean µs |
|---|--:|
| Read the YAML | 112.2, 112.1 |
| Evaluate the JSON Schema | 105.0, 112.9 |
| Deserialize | 10.4, 11.5 |
| Canonicalize and digest | 36.7, 40.5 |
| **All, with the reference checks** | **212.9, 212.0** |

**Registering** through the registration API, 500 one after another:

| Registration | p50 ms | p95 ms | p99 ms | max ms |
|---|--:|--:|--:|--:|
| New content | 0.26, 0.29 | 0.40, 0.44 | 2.73, 1.89 | 8.69, 5.22 |
| Content already registered | 0.26, 0.29 | 0.29, 0.33 | 0.91, 0.96 | 1.06, 1.06 |

**Sessions of one agent type:** 2,000 sessions, 64 turns in flight:

| Turn | Turns/s | p50 ms | p99 ms | Registry lookups | Journal appends per turn | Journal bytes per turn |
|---|--:|--:|--:|--:|--:|--:|
| First: activate, look up the version, pin it, run the turn | 12,040, 12,274 | 3.27, 3.00 | 16.16, 16.57 | 2,000 | 1.00 | 1,288 |
| Second, on the active session | 42,096, 42,047 | 0.22, 0.22 | 4.00, 4.94 | 0 | 1.00 | 281 |
| Third, after a deactivation: recover from the journal | 15,671, 14,888 | 2.28, 2.21 | 13.22, 16.57 | 0 | | |

**Lookups in one registry,** from 8 grains, 32 at a time:

| Lookup | Lookups/s | p50 ms | p99 ms |
|---|--:|--:|--:|
| `[ReadOnly]`: lookups interleave | 187,347–196,462 | 1.05–1.20 | 2.86–3.30 |
| Exclusive: one lookup at a time | 208,664–290,198 | 0.53–0.98 | 2.45–3.04 |

## 6. Expressions (spike S6)

One process, workstation garbage collection; a single thread's time varied up to 4 times between runs as the operating system moved it between cores, so ranges are shown. Celly is the engine Oagents uses (ADR-0006).

**Compiling,** in µs, the mean of 2,000 compilations:

| Case | Celly | Cel.NET | Cel (TELUS) | Power Fx |
|---|--:|--:|--:|--:|
| `claims.fraud-review` | 38.7, 38.5 | 1,028, 1,122 | 8.9, 8.2 | 23.6, 19.7 |
| `approval.credit-note` | 17.1, 18.1 | 958, 1,082 | 6.9, 7.6 | 8.6, 9.1 |
| `filter.rejected-audit` | 14.7, 16.1 | 977, 1,042 | 6.0, 6.5 | 8.4, 8.7 |
| `policy.invoke` | 21.6, 26.1 | 1,089, 1,090 | 14.3, 14.3 | 37.6, 36.8 |
| `approval.social-post` | 17.2, 19.8 | 1,005, 1,106 | 10.8, 11.8 | 38.1, 41.5 |
| `value.writer-input` | 23.6, 24.7 | 1,075, 1,164 | 19.0, 20.9 | 35.1, 38.8 |
| **Mean of the corpus** | **21.9, 23.1** | **1,031, 1,086** | **9.9, 10.4** | **25.8, 26.6** |

**Evaluating,** in ns, the fastest and slowest of four runs, and bytes allocated per evaluation:

| Case | Celly | Cel.NET | Cel (TELUS) | Power Fx | Bytes: Celly, Cel.NET, TELUS, Power Fx |
|---|--:|--:|--:|--:|--:|
| `claims.fraud-review` | 658–995 | 800–990 | 7,869–9,137 | 2,507–2,968 | 352, 352, 13,800, 5,936 |
| `approval.credit-note` | 246–1,063 | 366–1,156 | 5,429–6,520 | 2,562–2,838 | 360, 512, 9,416, 5,664 |
| `filter.rejected-audit` | 309–1,081 | 429–502 | 7,603–9,302 | 3,523–3,908 | 416, 488, 13,376, 8,392 |
| `policy.invoke` | 845–877 | 1,153–1,246 | 7,892–9,096 | 8,146–9,238 | 776, 1,120, 13,992, 19,728 |
| `approval.social-post` | 167–252 | 250–276 | 5,065–6,097 | 2,510–2,686 | 256, 432, 8,288, 5,688 |
| `value.writer-input` | 1,498–1,571 | 2,562–2,675 | 17,783–19,433 | 6,511–7,467 | 2,024, 3,712, 29,552, 15,608 |

**Throughput** of `policy.invoke`:

| Engine | 1 thread, evaluations/s | 10 threads, evaluations/s | Scaling |
|---|--:|--:|--:|
| Celly | 2,206,000, 2,118,000 | 6,706,000, 6,546,500 | 3.0×, 3.1× |
| Cel.NET | 1,314,000, 1,222,000 | 1,567,500, 1,428,000 | 1.2×, 1.2× |
| Cel (TELUS) | 116,500, 114,500 | 203,000, 211,000 | 1.7×, 1.8× |
| Power Fx | 109,000, 110,500 | 209,000, 237,000 | 1.9×, 2.1× |

## 7. Policies and interceptors (P1-10)

Measured on the product ([policies](policies.md)), in Release, by `PolicyBenchmarks`: one process, a check of an agent's send to an agent of its tenant, caused by an event of the tenant, with the policies that apply to the send. A check binds what its rules read, the attributes and the data's properties that they select, once for all of them, and evaluates each; so, unlike S6's rows, which evaluated values bound once, it includes the binding, which most of its time and memory goes to.

| Policies on an agent's send | ns per check | Bytes per check |
|---|--:|--:|
| None | 5–11 | 0 |
| 1 on attributes: tenant isolation | 2,481–2,819 | 5,112 |
| 10 on attributes | 7,300–8,215 | 11,656 |
| 1 on data | 1,429–1,572 | 3,048 |
| 10, 1 of them on data | 8,278–9,167 | 13,192 |
| 10 on data | 3,366–3,995 | 5,856 |

Tenant isolation on 10 threads: 804,220–1,087,941 checks/s, against Celly's 6.5–6.7 million evaluations a second of `policy.invoke` in S6. Each case's policies deny a send that breaks them, which the benchmark checks before it measures.

End to end, a client sends 10,000 events to 20 agents of a tenant, 64 at a time, in a cluster in memory, with tenant isolation and a rule on each event's data in the client and the silo, and an interceptor that lets everything through, in both: each event is checked as it's sent and as it's received. A round of each warms the process up; then three rounds of each alternate:

| Run | No policy, no interceptor: deliveries/s, median (rounds) | Policies and an interceptor: deliveries/s, median (rounds) |
|---|---|---|
| 1 | 41,730 (35,170, 49,047, 41,730) | 39,667 (31,608, 40,658, 39,667) |
| 2 | 44,260 (19,040, 45,718, 44,260) | 35,839 (24,533, 35,839, 40,632) |
| 3 | 36,935 (15,399, 36,935, 43,869) | 37,212 (19,385, 38,453, 37,212) |

So in memory, where a delivery costs least, policies cost up to 19 % of the deliveries a second, and in one run nothing, about as much as rounds vary; a journal store's latency, such as Redis's in S4, hides the checks' microseconds. The benchmark checks that the interceptor saw each event in the client and in the silo, and that the policies deny a charge too big.

## 8. Telemetry (P1-11)

Measured on the product ([observability](observability.md)), in Release, by `TelemetryBenchmarks`: a client sends 10,000 events, which it creates from payloads, to 20 stateless agents, 64 at a time, in a cluster in memory, with no listener on Oagents' activity source, with one that samples no span, as an application whose sampler drops a trace does, and with one that records every span: the client's send and the agent's handling, with their attributes, and each event's `traceparent`. A round of each warms the process up; then three rounds of each alternate:

| Run | No listener: deliveries/s, median (rounds) | A listener that samples no span | A listener that records every span |
|---|---|---|---|
| 1 | 37,298 (40,744, 37,298, 37,166) | 27,020 (26,701, 37,116, 27,020) | 32,211 (32,884, 32,211, 31,852) |
| 2 | 37,781 (25,397, 37,781, 38,507) | 36,901 (36,901, 38,343, 34,851) | 32,924 (32,924, 33,117, 31,224) |
| 3 | 29,560 (23,183, 36,792, 29,560) | 31,670 (31,670, 37,086, 28,950) | 27,701 (28,835, 27,701, 9,382) |

So in memory, where a delivery costs least, recording every span costs 6 to 13 % of the deliveries a second, and a listener that samples none nothing that rounds don't vary by; an exporter's work, which runs in the background, comes on top. The benchmark checks that the listener saw two spans for each event, and none where it samples none.

## 9. Disruptions on the product (P1-15)

Spike S4's disruptions, on the product ([chaos test](chaos.md)): three sources each number 5,000 events, 80 a second, ten in a turn, send each to ten sinks and publish it to a ledger, on three silos (five for the scale-in), with agents placed at random. A delivery is late if it took more than 1 s from its source's turn to its receiver's. Each cell shows run 1, then run 2; S4's are in §4.

| Scenario | Slowest delivery | Late deliveries | Failed calls | Longest stall | What the cluster did |
|---|--:|--:|--:|--:|---|
| Nothing disrupted | 0.5 s, 0.3 s | 0, 0 | 0, 0 | 0.5 s, 0.4 s | Numbered the events in 62.9 s and 62.8 s |
| Rolling update | 0.4 s, 0.3 s | 0, 0 | 0, 0 | 1.2 s, 1.2 s | Replaced three silos, one at a time, in 16.9 s and 16.0 s |
| Scale-in from 5 silos to 2 | 3.3 s, 3.3 s | 539, 686 | 0, 13 | 0.3 s, 3.5 s | Drained three silos at once, in 9.3 s and 10.4 s |
| Silo process killed | 1.8 s, 1.1 s | 420, 420 | 0, 0 | 3.1 s, 1.2 s | Declared it dead after 1.9 s and 1.2 s; the restarted silo was active after 1.9 s and 1.5 s |
| Node frozen | 66.8 s, 65.5 s | 63,107, 44,261 | 2, 2 | 65.9 s, 65.5 s | Declared it dead after 65.0 s and 65.5 s; three silos active again 5.0 s and 7.0 s after the thaw |
| Node frozen, tuned failure detection | 32.5 s, 3.2 s | 116, 4,227 | 1, 2 | 45.4 s, 45.4 s | Declared it dead after 13.5 s and 13.6 s; three silos active again 4.8 s and 5.8 s after the thaw |

Every delivery took effect exactly once, with no dead letters, and the rest is close to S4's: the rolling update a little faster, a killed silo and a frozen node declared dead within a second and a half of S4's times, and with tuned failure detection the same 30 s tail, in four runs of five, run 1 among them. Late deliveries vary with how many sinks a disruption takes, which placement decides. One scale-in of fifteen, in an earlier run, had a 30 s tail too, with a 35.7 s drain; the others took at most 4.1 s and drained in 7.0–10.6 s, against S4's 10.7 s and 12.7 s. P5-09 traces both tails.

## 10. Not measured yet

- **Real models and tools.** Every spike scripted its model. Model latency and tokens come with P2-01 and the marketing sample's real-model run (PM-03).
- **Turns and workflows at scale:** many turns in flight, long waits and fan-out workflows (P2-03, P3-01, PX-03).
- **Density and memory:** agents per silo, memory per agent and per conversation, and activating an agent with a large journal (PX-03).
- **Other journal stores:** Blob storage, S3 and, once it exists, PostgreSQL (ADR-0011, PM-07).
- **AKS:** real nodes and networks, managed Redis, failure detection under load, and the 30 s tail that S4 and P1-15 didn't trace (P5-09, PM-07).
- **The gateway under load,** and AG-UI with tool calls (P2-11, P6-02).
- **Other transports:** Event Hubs; and the throughput of P1-07's stream topics, journal tap and `ephemeral` topics on NATS.

## 11. Running them again

```bash
dotnet test --project spikes/S1-DurableTurn --output Detailed   # prints S1's measurement
OAGENTS_S2_BENCH=1 OAGENTS_S2_BENCH_OUT=results.md dotnet test --project spikes/S2-Messaging --filter-class Spikes.Messaging.Tests.Benchmarks   # the stream rows need NATS: docker run -d -p 4222:4222 nats:2.11-alpine -js
OAGENTS_S3_BENCH=1 OAGENTS_S3_BENCH_OUT=results.md dotnet test --project spikes/S3-Streaming --filter-class Spikes.Streaming.Tests.Benchmarks
(cd spikes/S4-Kubernetes && ./scripts/up.sh && OAGENTS_S4_KIND=1 OAGENTS_S4_BENCH=1 OAGENTS_S4_OUT=results.md dotnet test --project Tests --filter-class Spikes.Kubernetes.Tests.Benchmarks)
OAGENTS_S5_BENCH=1 OAGENTS_S5_OUT=results.md dotnet test --project spikes/S5-Declarative --filter-class Spikes.Declarative.Tests.Benchmarks
OAGENTS_S6_BENCH=1 OAGENTS_S6_OUT=results.md dotnet test --project spikes/S6-Expressions/Spikes.Expressions.csproj -c Release
OAGENTS_BENCH=1 OAGENTS_BENCH_OUT=results.md dotnet test --project tests/Oagents.Runtime.Tests -c Release --filter-class Oagents.Runtime.Tests.PolicyBenchmarks   # P1-10's policies and interceptors
OAGENTS_BENCH=1 OAGENTS_BENCH_OUT=results.md dotnet test --project tests/Oagents.Runtime.Tests -c Release --filter-class Oagents.Runtime.Tests.TelemetryBenchmarks   # P1-11's spans
tests/Oagents.Chaos/scripts/up.sh && OAGENTS_CHAOS=1 OAGENTS_CHAOS_OUT=results.md dotnet test --project tests/Oagents.Chaos/Tests   # P1-15's disruptions
```

S4's disruption scenarios run with `OAGENTS_S4_KIND=1 dotnet test --project Tests`, in about 20 minutes; each spike's findings say what else its run needs.
