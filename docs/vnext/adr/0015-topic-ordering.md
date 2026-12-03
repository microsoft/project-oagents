# ADR-0015: Unordered topics by default, ordered topics opt-in

- **Status:** Accepted, confirmed by spike S2 ([findings](../../../spikes/S2-Messaging/FINDINGS.md)), implemented by P1-06
- **Date:** 2026-12-02
- **Decision log:** D15 in the [design plan](../02-design-plan.md#15-decisions-to-make-together)
- **Backlog:** P0-04 (spike S2), P1-06 (durable transport and ordered topics)

## Context

Orleans durable messaging doesn't guarantee delivery order. Total ordering costs throughput and latency (head-of-line blocking), and most agent events can be handled in any order. For example, the marketing sample's campaign view ignores stale revisions, so it reaches the same result in any delivery order ([design plan §4.3](../02-design-plan.md#43-topics-subscriptions-and-delivery)).

## Decision

Topics are unordered by default, and handlers are written to tolerate reordering. A topic can declare `ordered: true`, which the runtime implements with sequence numbers per publisher and subscriber, carried in a message header, and a journaled reorder buffer in the subscriber. A missing sequence number is awaited until a gap timeout, then dead-lettered, so later messages can proceed.

## Consequences

- Full throughput by default. Durable messaging reorders most deliveries in a burst and every retried one, so handlers must tolerate reordering; documentation and tests have to cover it.
- Ordered topics cost about half the burst throughput, and every retry stalls its publisher and subscriber pair for about a second, the retry floor of Orleans durable messaging.
- A message that arrives in order costs nothing more. One that arrives early is journaled twice: an inbox sink holds it in the buffer, and the subscriber's inbox takes it again when the buffer releases it, so that the handler's failures are contained as any other's. The first early message of a gap is journaled once more, since only the inbox's handler can start the gap's timer.
- A gap times out after 5 minutes by default, a few of the outbox's longest retry intervals. A message that arrives after its gap timed out is dead-lettered as late, to redrive, which handles it out of order.

## Alternatives considered

- **Always ordered:** simpler handlers, but every topic pays the cost, and the substrate doesn't provide it.

## Confirmation

Spike S2 ([findings](../../../spikes/S2-Messaging/FINDINGS.md)) measured ordering. In bursts, 80–96 % of durable deliveries arrived out of order. With one delivery in seven failing once, an unordered topic applied 64–83 % of events out of order, while an ordered topic applied every event in sequence.

P1-06 implements it, as [design plan §4.3](../02-design-plan.md#43-topics-subscriptions-and-delivery) describes: `OagentsOptions.AddOrderedTopic`, an `OrderingPolicy` with the gap timeout and the bound on held messages, `Missing` dead letters, and the metrics `oagents.ordered.held`, `oagents.ordered.gap_age` and `oagents.ordered.gaps`. Its tests deliver forty events with one delivery in seven failing once, and the receiver handles them in order where an unordered topic doesn't; and they time a gap out, recover held messages after a restart, and keep the bound.
