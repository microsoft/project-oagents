# ADR-0004: Per-topic transports, durable messaging by default

- **Status:** Accepted, amended by spike S2 ([findings](../../../spikes/S2-Messaging/FINDINGS.md)), by P1-06 and by P1-07
- **Date:** 2026-12-02
- **Decision log:** D4 in the [design plan](../02-design-plan.md#15-decisions-to-make-together)
- **Backlog:** P0-04 (spike S2), P1-06 (durable transport), P1-07 (stream and ephemeral transports)

## Context

Choreography between agents must not lose or duplicate events. The candidate transports differ ([design plan §4.3](../02-design-plan.md#43-topics-subscriptions-and-delivery), [analysis §4](../01-analysis.md#4-orleans-10x-and-microsoftorleansdurable--the-substrate)):

- **Orleans.Durable messaging:** a publisher outbox delivers to each subscriber's inbox, at least once and deduplicated by message id, which makes delivery effectively-once per subscriber. Outgoing events commit atomically with the publisher's state. It has backpressure, dead letters and scheduled delivery.
- **Orleans persistent streams:** high volume and a bridge to external systems, but no exactly-once delivery. The NATS JetStream provider is alpha, Event Hubs and Kinesis are stable, and Kafka isn't built in.
- **Broadcast channels:** best effort, in memory. *Amended by P1-07:* P1-05 found that they deliver to grains only, one activation per channel, and never to clients.

## Decision

Each topic chooses its transport:

| Transport | Use for |
|---|---|
| `durable` (default) | Agent-to-agent events and commands; anything that must not be lost |
| `stream` | High volume, ingress from external systems, and consumers that need a broker. NATS JetStream is the Kubernetes-native backbone; Event Hubs on Azure. *Amended by P1-07:* on Oagents' own JetStream integration over NATS.Net, rather than the alpha Orleans provider (see Consequences) |
| `ephemeral` | UI notifications, progress and other best-effort signals. *Amended by P1-07:* on core NATS subjects (see below) |

The `durable` transport comes with four runtime rules, from spike S2:

- **Handler failures are contained.** An exception never reaches the inbox, where it would fail the activation and dead-letter every message that was due with it. The dispatcher completes the delivery and, in the same journal write, sends the agent a delayed copy that counts the attempt; after the last attempt it dead-letters that message alone. Permanent failures are dead-lettered at once. *Amended by P1-06:* a handler that changed state before it threw, or a turn that failed to commit, can only be discarded by restarting the agent, so that one exception reaches the inbox, and the dispatcher contains the failure when the delivery runs again, without handling the event again. And a value that the journal can't write throws where the handler sets it, since the journal's own write would fail outside any handler.
- **Backpressure is an alarm, not flow control.** Inboxes are sized for bursts, backpressure retries raise an alert, and KEDA scales on inbox depth before inboxes fill. Each retry costs at least a second.
- **Large fan-outs journal their payload once**, through an outbox message source, or use a `stream` topic. *Amended by P1-06:* every event that an agent sends another agent goes through the runtime's message source, which journals it once for all its receivers, with a reference of about half a kilobyte for each, and learns when each delivery is done, so that a different event with a pending one's identity is refused where the handler stages it. With ten receivers, the publisher journals 5.7 KB per event for 256 bytes of data and 10.7 KB for 4 KB, where a copy for each would cost about 10 and 60 KB.
- **Handlers tolerate reordering** ([ADR-0015](0015-topic-ordering.md)).

The journal tap and egress to other languages publish CloudEvents, driven by the outbox, to a JetStream stream of their own with Limits retention, which readers can replay. They don't use the Orleans stream provider.

*Amended by P1-07:* a `stream` topic's events go through a JetStream stream of the cluster's, with Limits retention, which producers outside the cluster publish CloudEvents to and readers read ([guide](../streams.md)). A client's publish returns once the stream has the event, and fails if the stream refuses it. An agent's publish commits with its turn, and its outbox hands the event to a publisher grain that answers once the stream has it, so the outbox retries a refusal and dead-letters the event once it gives up: a refusal can't fail a turn that has committed. Every silo pulls from one durable consumer and acknowledges an event once a dispatcher agent's inbox has it; the dispatcher sends it to each subscriber through its outbox, so each subscriber gets it once, and a slow subscriber holds nothing up in the stream. What the cluster can't take goes to a quarantine stream, and the stream goes on.

*Amended by P1-07, part 2:* the journal tap has every event that an agent's turn commits, published or sent, which the turn hands to the tap's publishers through its outbox, in its journal write. It's structured JSON, falling back to the committed protobuf for what JSON can't carry, at least once and unordered ([guide](../streams.md#the-journal-tap)). Clients' events aren't in it, since no journal commits them before they reach inboxes.

*Amended by P1-07, part 3:* an `ephemeral` topic's events go on core NATS, a subject per event type, in structured JSON, and nothing keeps them ([guide](../streams.md#ephemeral-topics)). An agent's aren't journaled: a state of its journal that journals nothing holds them until the write that commits the turn, and releases them to the silo's publisher once that write is durable, so a turn that fails publishes none; the publisher's queue is bounded, and drops what doesn't fit, so NATS never holds a turn up. A client's publish returns once NATS.Net has taken the event. The silos share the subjects in a queue group, and the silo that gets an event makes one attempt to deliver it to each subscriber's inbox, which then handles it as any event; and processes watch the topics through `IAgentClient.WatchAsync`, from any language too. Core NATS reaches clients and other languages, and does the fan-out, where the alternatives within Orleans don't (see Alternatives).

## Consequences

- The default is effectively-once and atomic with agent state, with no broker to operate for agent-to-agent traffic. In spike S2 it recovered from a silo crash in under 2 s and kept slow subscribers from delaying others.
- Fan-out has a journal cost: each subscriber's copy is journaled in the publisher's outbox and in the subscriber's inbox (16 KB per event at ten subscribers and 256-byte payloads).
- Topics gain a configuration surface (the optional `Topic` resource).
- Stream topics need NATS JetStream (or Event Hubs) in the deployment, and their consumers need a deduplication window: after a crash they receive again everything since the last acknowledgement. *Amended by P1-07:* the dispatchers' inboxes are that window, for 7 hours.
- The Orleans NATS JetStream provider is alpha. At the pinned version it loses a publish that JetStream rejects, stalls at about 10 events/s per partition with default settings, waits for JetStream's 30 s AckWait to recover from a crash, drops a failing event without a dead letter, and uses a WorkQueue stream that can't be replayed or shared. P1-07 either uses a provider with these fixed ([upstream issues](../../../spikes/S2-Messaging/UPSTREAM.md)) or owns its JetStream integration over NATS.Net. *Amended by P1-07:* Oagents owns it, in `Oagents.Streams.Nats`.
- KEDA can scale on inbox depth (an Oagents metric) and on broker lag (existing scalers).
- *Amended by P1-07, part 3:* ephemeral topics need NATS too, and their subjects are the cluster's private bus: a watch sees every tenant's events, and the envelope's tenant, actor and source are the publisher's word, so a tenant-facing UI watches through the gateway. Lost events show only as local counts of drops.

## Alternatives considered

- **Persistent streams for every topic:** at-least-once only, a broker in every deployment, and publishing isn't atomic with state changes.
- **Durable messaging for every topic:** no path for high-volume or cross-system traffic, and durability that UI notifications don't need.
- **Ephemeral topics within Orleans** (P1-07, part 3): broadcast channels reach no client. A hub grain per topic with client observers would be a hot spot, lose its observers with its activation, and reach no other language; Orleans' memory streams need the pub-sub grain's storage, and reach no other language either. Publishing an agent's ephemeral events as its handler stages them, rather than once its write is durable, would announce turns that then fail.

## Confirmation

Spike S2 ([findings](../../../spikes/S2-Messaging/FINDINGS.md)) measured both transports on a three-silo cluster. Durable messaging applied every event exactly once for every subscriber, and recovered from a silo crash in under 2 s without help. It also showed the handler-failure and backpressure behaviors that the runtime rules above address, and the prototype validates the containment of handler failures. The NATS provider's defects are drafted as upstream issues.

Spike S4 ([findings](../../../spikes/S4-Kubernetes/FINDINGS.md)) ran the `durable` transport on Kubernetes, with Redis journals. It delivered every event exactly once through rolling updates, a scale-in, a killed silo process and a frozen node. A frozen node, though, stalls the senders' outboxes for receivers on healthy silos too, until membership declares it dead. Faster failure detection shortens that, and an upstream issue asks for per-receiver isolation. Each inbox also keeps a record of every message it processed for one to two deduplication windows, 7 to 14 days by default, so P1-06 sets the window deliberately.
