# Spike S2: topic fan-out over durable messaging vs NATS JetStream

- **Item:** P0-04 (#127). **Informs:** [ADR-0004](../../docs/vnext/adr/0004-per-topic-transports.md) (per-topic transports, D4) and [ADR-0015](../../docs/vnext/adr/0015-topic-ordering.md) (topic ordering, D15); P1-06 and P1-07.
- **Built on:** Orleans `10.0.0-nightly.20261130.2`; `Microsoft.Orleans.Durable` and `Microsoft.Orleans.Streaming.NATS` `…alpha.1` (dotnet/orleans `8ff8c03`); NATS 2.11 with JetStream, in Docker.
- **Verdict:**
  - **Durable messaging works as the default transport.** On a three-silo cluster it applied every event exactly once for every subscriber. After a silo crash it recovered in under 2 s without help, and it needs no broker.
  - **Two of its behaviors shape the Oagents runtime.**
    - A handler exception that escapes takes every message due with it to the dead letters. Oagents' dispatcher has to contain handler failures; the spike validates how.
    - Backpressure works as an alarm, not as flow control: under overload, throughput collapses.
  - **The Orleans NATS JetStream provider (alpha) isn't ready for events that must not be lost.**
    - A publish that JetStream rejects is silently lost.
    - Default settings stall throughput to about 10 events/s per partition.
    - Recovery from a crash waits for JetStream's AckWait.
    - A failing handler blocks its subscription, and then the event is dropped.
    - Its WorkQueue stream can't be replayed, and no other consumer can read it.
  - **Seven upstream issues** are [drafted](UPSTREAM.md).

## What was built

| File | Contents |
|---|---|
| [`Durable/`](Durable/) | A publisher that fans each event out through its outbox, one message per subscriber, in one journal write. A subscriber that applies events from its inbox, with the applied set journaled with the inbox's completion. Its handler can reject an event, throw, or contain the failure: it completes the delivery and sends itself a delayed copy. A journaled [`ReorderBuffer`](Durable/ReorderBuffer.cs) implements ordered topics |
| [`Streams/`](Streams/) | A publisher and a subscriber on the NATS stream provider, with explicit subscriptions. The subscriber can deduplicate by journaling the IDs of applied events |
| [`Hosting/`](Hosting/) | [`MessagingCluster`](Hosting/MessagingCluster.cs) runs three silos that share one journal store and one grain store, as they would share durable storage. It optionally adds latency to journal writes (to model a remote store) and the NATS provider. It also observes Orleans messaging events and can inject delivery faults |
| [`Measurement/`](Measurement/) | The topic harness and the report: throughput, latency percentiles, ordering, redeliveries, journal writes and backpressure |
| [`Tests/`](Tests/) | Behavior tests for both transports and ordered topics, which run in CI (stream tests need NATS), and the opt-in benchmark matrix |

## Results

| Acceptance criterion | Result | Evidence |
|---|---|---|
| Benchmark report with numbers, and the harness, checked in | ✅ | The measurements below; `Tests/Benchmarks.cs` reproduces them |
| Recommendation for D4 and D15 recorded | ✅ | The recommendations below. ADR-0004 is Accepted, with the amendments this spike found; ADR-0015 is Accepted |

## Measurements

A topic fan-out: publishers publish concurrently, every subscriber receives every event, and payloads are 256 bytes.
- **Latency** runs from publishing an event to a subscriber applying it.
- **Throughput** counts deliveries from the first publish to the last application.
- **Out of order** counts the deliveries whose sequence number, for that publisher and subscriber, is below one already seen.
- **Journal columns** count every write in the cluster (publishers, subscribers and Durable Jobs) per published event.

The journal store is in memory unless noted. NATS is a single server in Docker on the same machine: macOS, Apple Silicon, 10 cores, .NET 11. The 5 ms journal-write model measures 5.5 ms.

**Durable messaging** (3 publishers):

| Scenario | Deliveries | Deliveries/s | p50 ms | p95 ms | p99 ms | max ms | Arrived out of order | Applied out of order | Journal appends/event | Journal KB/event | Backpressure retries |
|---|--:|--:|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| Burst, 1 subscriber | 3,000 | 2,797 | 41 | 1,038 | 1,043 | 1,043 | 96.4 % | 96.4 % | 1.39 | 1.64 | 163 |
| Burst, 10 subscribers | 30,000 | 48,044 | 310 | 406 | 418 | 426 | 81.1 % | 81.1 % | 12.68 | 16.15 | 0 |
| Burst, 10 subscribers, 5 ms journal writes | 30,000 | 2,410 | 33 | 45 | 53 | 66 | 3.6 % | 3.6 % | 8.50 | 15.99 | 0 |
| Burst, 10 subscribers, ordered | 30,000 | 22,263 | 633 | 847 | 859 | 869 | 79.8 % | 0.0 % | 13.19 | 20.32 | 0 |
| 100 events/s per publisher, 10 subscribers | 9,000 | 2,545 | 0.7 | 5.0 | 9.9 | 62 | 0.2 % | 0.2 % | 26.73 | 16.17 | 0 |
| Overload: 5 ms handler, `MaxCapacity` 5,000 | 600 | 171 | 1,732 | 3,317 | 3,457 | 3,490 | 86.0 % | 86.0 % | 1.34 | 1.64 | 0 |
| Overload: 5 ms handler, `MaxCapacity` 100 | 600 | 19 | 4,544 | 32,063 | 32,202 | 32,239 | 87.2 % | 87.2 % | 2.13 | 2.24 | 1,420 |

**NATS JetStream stream provider** (3 publishers; no redeliveries in any row):

| Scenario | Deliveries | Deliveries/s | p50 ms | p95 ms | p99 ms | max ms | Out of order | Journal appends/event | Journal KB/event |
|---|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| Burst, 1 subscriber | 900 | 11 | 30,398 | 70,779 | 70,783 | 80,876 | 0 % | 0 | 0 |
| Burst, 10 subscribers | 9,000 | 111 | 40,474 | 80,881 | 80,889 | 80,891 | 0 % | 0 | 0 |
| Burst, 10 subscribers, `BatchSize` 1,000 | 9,000 | 42,331 | 88 | 109 | 112 | 114 | 0 % | 0 | 0 |
| Burst, 10 subscribers, `BatchSize` 1,000, journaled deduplication | 9,000 | 25,250 | 124 | 187 | 195 | 198 | 0 % | 9.90 | 0.40 |
| 100 events/s per publisher, 10 subscribers | 9,000 | 2,004 | 59 | 104 | 114 | 124 | 0 % | 0 | 0 |
| 100 events/s per publisher, 10 subscribers, `BatchSize` 1,000, 10 ms polling | 9,000 | 1,992 | 5.6 | 23 | 32 | 42 | 0 % | 0 | 0 |

**Noisy neighbour:** the latency of a fast subscriber of one topic while the subscriber of another topic takes 20 ms per event. On streams both topics share one queue (one partition, a 256-message cache, `BatchSize` 1,000).

| Transport | Fast subscriber's neighbour | Deliveries/s | p50 ms | p99 ms |
|---|---|--:|--:|--:|
| Durable | Equally fast | 10,529 | 0.6 | 1.9 |
| Durable | Slow | 6,531 | 5.5 | 9.1 |
| Stream | Equally fast | 1,999 | 53 | 102 |
| Stream | Slow | 75 | 774 | 3,583 |

**From the behavior tests:**

| Scenario | Durable messaging | NATS stream provider |
|---|---|---|
| Kill a silo mid-delivery (3 publishers, 6 subscribers, 300 events) | In five runs, every delivery arrived 1.6–1.8 s after the kill. No grain call helped, including when publishers died with deliveries pending. 15–61 handler runs repeated, and no effect applied twice | In four runs, no event was lost; delivery resumed 50.4–50.5 s after the kill. Every event delivered before it (456–468) reached its subscriber again, and the journaled deduplication absorbed them |
| A handler fails on one event of ten | `Fail` dead-letters only that event, at once. An exception that escapes dead-letters all ten after `InboxRetryTimeout`, in every run: seven never ran, the poison ran 6 times over 7 activations, and a grain call that arrives meanwhile can fail with its exception. Contained, the event ran 3 times and was dead-lettered alone after 1.3 s, with one activation | The subscription retried it until `MaxEventDeliveryTime` (2 s here, one minute by default), holding back the next event 2.4–4.5 s, then dropped it with no record |
| A publish that the broker rejects | Not applicable: publishing is a journal write | `OnNextAsync` succeeded and the event was lost |
| One delivery in seven fails once | Retries arrive about 1 s late: 64–83 % applied out of order, p99 about 1 s. Ordered topic: no event out of order, but p50 about 1 s too, because each retry holds back the rest of its pair | — |

## How the transports behave

| | Durable messaging | NATS stream provider |
|---|---|---|
| **Delivery** | At least once, deduplicated by message ID, so effects that commit with the inbox's completion apply exactly once | At least once. A subscriber deduplicates itself, at one journal write per event |
| **Publishing** | Atomic with the publisher's state, in one journal write | Not atomic with state, and a rejected publish is reported as success ([issue 3](UPSTREAM.md#3-nats-streams-a-publish-that-jetstream-rejects-completes-successfully-and-the-event-is-lost)) |
| **Order** | Unspecified. Up to 32 deliveries per sender are in flight at once and any retry reorders: 80–96 % of burst deliveries arrived out of order | Publish order, per publisher and topic, until a crash redelivers |
| **Crash recovery** | Under 2 s, by itself: senders retry, and the Durable Jobs journaled in the shared store reactivate the dead silo's grains on the surviving silos | 30 s AckWait plus rebalancing ([issue 5](UPSTREAM.md#5-nats-streams-recovery-from-a-silo-crash-waits-for-jetstreams-ackwait-and-every-delivered-event-is-redelivered)) |
| **Handler failure** | `Fail` dead-letters one message. An exception fails the activation and every message due with it ([issue 1](UPSTREAM.md#1-durable-messaging-a-handler-exception-dead-letters-every-message-that-was-due-with-it)) | Blocks the subscription for up to a minute, then drops the event ([issue 6](UPSTREAM.md#6-nats-streams-a-failing-handler-blocks-its-subscription-then-the-event-is-dropped-without-a-dead-letter)) |
| **Backpressure** | Per inbox (`MaxCapacity`, 1,000 by default). Senders retry with exponential backoff, never sooner than about 1 s, so throughput collapses under overload ([issue 2](UPSTREAM.md#2-durable-messaging-retries-cant-be-faster-than-about-a-second-and-backpressure-retries-ignore-the-receivers-capacity)) | The broker holds the backlog. Per queue, a slow subscriber stalls every stream in its queue once the cache fills (the noisy-neighbour row) |
| **Isolation** | A slow subscriber delays only its own messages | A slow subscriber delays its queue's other topics 35× at p99 |
| **Dead letters** | Inbox and outbox dead letters with reason and attempts, through `IMessagingDiagnostics` | None |
| **Replay and other readers** | None: an inbox is consumed. The journal is the record | None: WorkQueue retention, not rewindable, and JetStream rejects other consumers ([issue 7](UPSTREAM.md#7-nats-streams-workqueue-retention-allows-no-replay-and-no-other-consumers)) |
| **Journal cost** | Grows with fan-out: each subscriber's copy is journaled in the publisher's outbox and in its inbox. About 1.6 KB per event with one subscriber and 16 KB with ten; 13 appends per event under load, 27 at low load | None, or about one write per delivery when the subscriber deduplicates (0.4 KB per event at ten subscribers) |
| **Throughput, this machine** | 48,000 deliveries/s in memory; with 5 ms journal writes, bounded by a publisher writing each event (2,400/s) | 42,000 deliveries/s with `BatchSize` 1,000; about 10 events/s per partition by default ([issue 4](UPSTREAM.md#4-nats-streams-throughput-stalls-at-one-batch-per-10-s-once-a-batch-is-unacknowledged)) |
| **Latency at moderate load** | p50 0.7 ms, p99 9.9 ms in memory | p50 59 ms, p99 114 ms with the default 100 ms polling; 5.6 and 32 ms with 10 ms polling |
| **To operate** | Journal storage and Durable Jobs, which agents need anyway | A NATS cluster |

## Problems found, and how they're handled

| # | Problem | Handling | Status |
|---|---|---|---|
| 1 | An exception that escapes an inbox handler fails the activation on every attempt, and all messages due with it share its retries and its dead-lettering. Grain calls fail with its exception meanwhile | The Oagents dispatcher contains failures. The handler commit rule means nothing is staged when fallible work fails. So the dispatcher completes the delivery and, in the same journal write, sends the agent a copy with `DeliverAt` and an attempt header; after N attempts it calls `Fail`. `AContainedHandlerFailureRetriesAndDeadLettersOnlyItsEvent` proves it | **Mitigated in the prototype;** P1-06 productizes it. Upstream issue 1 asks for per-message isolation and an attempt count |
| 2 | Retries wait at least ~1 s, and backpressure retries back off blindly, so overload collapses throughput (19 instead of 171 deliveries/s) | Retries are for faults, not for flow control. Size `MaxCapacity` for bursts: one hot subscriber already backpressured at the default 1,000 (the 1-subscriber burst row). Alert on backpressure retries, and let KEDA scale on inbox depth before inboxes fill | **Design:** P1-06 and P1-13. Upstream issue 2 |
| 3 | Fan-out journals each payload twice per subscriber | Large fan-outs (many subscribers or large payloads) publish the payload once through an `IOutboxMessageSource`, or use a `stream` topic | **To measure in P1-06** |
| 4 | NATS: a rejected publish is silently lost | Blocks the `stream` transport for events that must not be lost | **Upstream issue 3**; gates P1-07 |
| 5 | NATS: throughput stalls at 10 events/s per partition | `BatchSize` 1,000 (above the cache's bucket size) removes the stall | **Worked around;** upstream issue 4 |
| 6 | NATS: crash recovery waits for AckWait and redelivers everything since the last acknowledgement | Stream subscribers must deduplicate (the consumer deduplication window of design plan §4.3) | **Design;** upstream issue 5 |
| 7 | NATS: a failing handler blocks its subscription, then the event is dropped without a record | A stream subscriber catches its own failures and records them as dead letters | **Design;** upstream issue 6 |
| 8 | NATS: WorkQueue retention, so no replay and no other consumers | The journal tap and cross-language egress don't use the Orleans provider. The outbox feeds a JetStream stream of their own, with Limits retention, through NATS.Net | **Design:** P1-07 and design plan §4.5. Upstream issue 7 |

## Recommendations

**[ADR-0004](../../docs/vnext/adr/0004-per-topic-transports.md): Accepted, with amendments.**

- **`durable` stays the default** for agent-to-agent events and commands. It delivers effectively once, publishes atomically with state, recovers from a crash in seconds, and needs no broker. P1-06 builds it with:
  - **Handler-failure containment:** retry with backoff through a self-sent copy, then dead-letter.
  - **Dead letters:** an API, metrics and redrive.
  - **Backpressure as an alarm:** metrics, alerts, KEDA on inbox depth, and generous capacity.
  - **Payload-once publishing** for large fan-outs.
- **`stream` keeps NATS JetStream as the Kubernetes backbone, but not through today's Orleans provider as is.** P1-07 ships the `stream` transport either on an upstream provider with issues 3–7 fixed (at least 3 and 4), or on an Oagents-owned JetStream integration over NATS.Net. That integration would use Limits or Interest retention, acknowledge after the subscriber's journal write, configure AckWait, and route failures to dead letters. Until one of those exists, `stream` is experimental and opt-in.
- **The journal tap and cross-language egress publish to a JetStream stream of their own** (Limits retention), driven by the outbox, so other languages and analytics can replay it.
- **`ephemeral`** is unchanged and wasn't measured here.

**[ADR-0015](../../docs/vnext/adr/0015-topic-ordering.md): Accepted.**

- **Unordered by default.** Durable fan-out delivered 80–96 % of burst deliveries out of order, and 64–83 % under faults, so handlers must tolerate reordering. The marketing sample's campaign view already does.
- **Ordered topics work** with sequence numbers per publisher and subscriber and a journaled reorder buffer: no event applied out of order under faults. They cost:
  - half the burst throughput (22,000 instead of 48,000 deliveries/s) and a quarter more journal bytes;
  - a stall of about 1 s for the pair on every retry.

  P1-06 adds a gap timeout that dead-letters the missing sequence number and moves on, a bound on held messages, and metrics for held messages and gap age. It also considers an inbox sink, which would journal a held message once.

**Other items:**

- **P0-06** (Kubernetes): measure the durable rows on a real journal store, and drive KEDA from `orleans-messaging-inbox-depth`.
- **P0-10:** file the seven upstream issues, and take these rows as the first in-memory baseline.

**Limits of this spike:**

- One machine runs an in-process cluster, with an in-memory journal or a latency model of a remote one, and a single NATS server.
- A crash is an in-process silo kill.
- The contained-retry prototype relies on the handler commit rule: nothing is staged when fallible work fails.
- `ephemeral` topics and Event Hubs weren't measured.

## Running it

```bash
docker run -d -p 4222:4222 nats:2.11-alpine -js    # the stream tests skip without NATS, or fail if OAGENTS_NATS_URL names it (CI does)
dotnet test --project spikes/S2-Messaging --output Detailed
OAGENTS_S2_BENCH=1 OAGENTS_S2_BENCH_OUT=results.md dotnet test --project spikes/S2-Messaging --filter-class Spikes.Messaging.Tests.Benchmarks
```
