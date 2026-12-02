# ADR-0015: Unordered topics by default, ordered topics opt-in

- **Status:** Proposed; spike S2 (P0-04) validates the ordered design
- **Date:** 2026-12-02
- **Decision log:** D15 in the [design plan](../02-design-plan.md#15-decisions-to-make-together)
- **Backlog:** P0-04 (spike S2), P1-06 (durable transport and ordered topics)

## Context

Orleans durable messaging doesn't guarantee delivery order. Total ordering costs throughput and latency (head-of-line blocking), and most agent events can be handled in any order. For example, the marketing sample's campaign view ignores stale revisions, so it reaches the same result in any delivery order ([design plan §4.3](../02-design-plan.md#43-topics-subscriptions-and-delivery)).

## Decision

Topics are unordered by default, and handlers are written to tolerate reordering. A topic can declare `ordered: true`, which the runtime implements with sequence numbers per producer and consumer and a reorder buffer in the inbox.

## Consequences

- Full throughput by default.
- Handlers must tolerate reordering; documentation and tests have to cover it.
- Ordered topics pay for the reorder buffer in latency and memory.

## Alternatives considered

- **Always ordered:** simpler handlers, but every topic pays the cost, and the substrate doesn't provide it.

## Confirmation

Spike S2 measures ordering behavior and the cost of the reorder design; P1-06 ships ordered-topic tests.
