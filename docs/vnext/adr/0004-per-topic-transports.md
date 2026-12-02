# ADR-0004: Per-topic transports, durable messaging by default

- **Status:** Proposed; spike S2 (P0-04) confirms or adjusts it with numbers
- **Date:** 2026-12-02
- **Decision log:** D4 in the [design plan](../02-design-plan.md#15-decisions-to-make-together)
- **Backlog:** P0-04 (spike S2), P1-06 (durable transport), P1-07 (stream and ephemeral transports)

## Context

Choreography between agents must not lose or duplicate events. The candidate transports differ ([design plan §4.3](../02-design-plan.md#43-topics-subscriptions-and-delivery), [analysis §4](../01-analysis.md#4-orleans-10x-and-microsoftorleansdurable--the-substrate)):

- **Orleans.Durable messaging:** a publisher outbox delivers to each subscriber's inbox, at least once and deduplicated by message id, which makes delivery effectively-once per subscriber. Outgoing events commit atomically with the publisher's state. It has backpressure, dead letters and scheduled delivery.
- **Orleans persistent streams:** high volume and a bridge to external systems, but no exactly-once delivery. The NATS JetStream provider is alpha, Event Hubs and Kinesis are stable, and Kafka isn't built in.
- **Broadcast channels:** best effort, in memory.

## Decision

Each topic chooses its transport:

| Transport | Use for |
|---|---|
| `durable` (default) | Agent-to-agent events and commands; anything that must not be lost |
| `stream` | High volume, ingress from and egress to external systems, the journal tap, consumers in other languages. NATS JetStream is the Kubernetes-native backbone; Event Hubs on Azure |
| `ephemeral` | UI notifications, progress and other best-effort signals |

## Consequences

- The default is effectively-once and atomic with agent state, with no broker to operate for agent-to-agent traffic.
- Topics gain a configuration surface (the optional `Topic` resource).
- Stream topics need NATS JetStream (or Event Hubs) in the deployment, and their consumers need a deduplication window.
- KEDA can scale on inbox depth (an Oagents metric) and on broker lag (existing scalers).

## Alternatives considered

- **Persistent streams for every topic:** at-least-once only, a broker in every deployment, and publishing isn't atomic with state changes.
- **Durable messaging for every topic:** no path for high-volume or cross-system traffic, and durability that UI notifications don't need.

## Confirmation

Spike S2 measures throughput, p50/p99 latency, ordering, backpressure, dead letters and crash recovery for both durable and stream fan-out on a three-silo cluster, and records the recommendation. Accept or adjust this ADR with those numbers.
