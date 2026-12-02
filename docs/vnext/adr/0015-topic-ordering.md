# ADR-0015: Unordered topics by default, ordered topics opt-in

- **Status:** Accepted, confirmed by spike S2 ([findings](../../../spikes/S2-Messaging/FINDINGS.md))
- **Date:** 2026-12-02
- **Decision log:** D15 in the [design plan](../02-design-plan.md#15-decisions-to-make-together)
- **Backlog:** P0-04 (spike S2), P1-06 (durable transport and ordered topics)

## Context

Orleans durable messaging doesn't guarantee delivery order. Total ordering costs throughput and latency (head-of-line blocking), and most agent events can be handled in any order. For example, the marketing sample's campaign view ignores stale revisions, so it reaches the same result in any delivery order ([design plan §4.3](../02-design-plan.md#43-topics-subscriptions-and-delivery)).

## Decision

Topics are unordered by default, and handlers are written to tolerate reordering. A topic can declare `ordered: true`, which the runtime implements with sequence numbers per publisher and subscriber, carried in a message header, and a journaled reorder buffer in the subscriber. A missing sequence number is awaited until a gap timeout, then dead-lettered, so later messages can proceed.

## Consequences

- Full throughput by default. Durable messaging reorders most deliveries in a burst and every retried one, so handlers must tolerate reordering; documentation and tests have to cover it.
- Ordered topics cost about half the burst throughput and a quarter more journal bytes, and every retry stalls its publisher and subscriber pair for about a second, the retry floor of Orleans durable messaging.
- A held message is journaled twice, in the inbox and in the buffer, unless the buffer becomes an inbox sink.

## Alternatives considered

- **Always ordered:** simpler handlers, but every topic pays the cost, and the substrate doesn't provide it.

## Confirmation

Spike S2 ([findings](../../../spikes/S2-Messaging/FINDINGS.md)) measured ordering. In bursts, 80–96 % of durable deliveries arrived out of order. With one delivery in seven failing once, an unordered topic applied 64–83 % of events out of order, while an ordered topic applied every event in sequence. P1-06 ships ordered-topic tests, the gap timeout, a bound on held messages and their metrics.
