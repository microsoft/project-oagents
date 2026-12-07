# Stream topics, the journal tap and ephemeral topics on NATS

> **Status:** v0.6 · **Date:** 2026-12-07 · the stream transport (P1-07, part 1), the journal tap (part 2), and ephemeral topics on core NATS (part 3); v0.4 notes that the URL's credentials stay out of messages (P1-13); v0.5 notes that the tap's events name their schemas (P1-04); v0.6 adds the occurrences of agents' schedules to the tap (P1-09)
> **Companions:** [`02-design-plan.md`](02-design-plan.md) §4.3 (topics, subscriptions and delivery) and §4.5 (state and journaling) · [ADR-0004](adr/0004-per-topic-transports.md) (per-topic transports) · [`03-implementation-plan.md`](03-implementation-plan.md) (P1-07)

By default a topic's events go from each publisher's outbox to each subscriber's inbox: the `durable` transport. A **stream topic**'s events go through a NATS JetStream stream instead, which systems outside the cluster publish to and read:

- producers outside the cluster, in any language, publish CloudEvents to the stream, and the topic's agents handle them;
- readers outside the cluster read the cluster's events from the stream, for as long as it keeps them;
- a publisher hands each event to the stream once, however many subscribers it has.

Each subscriber still handles each event once. The same package keeps a [journal tap](#the-journal-tap): a stream of every event that agents commit, for readers outside the cluster. And it carries [ephemeral topics](#ephemeral-topics) on core NATS, which keeps nothing: best-effort events, such as progress and status, for whoever is listening, in any language.

## Setting up

A stream topic is an event type that `AddStreamTopic` names. Silos and clients both name it, and both add the transport from `Oagents.Streams.Nats`:

```csharp
builder.UseOrleans(silo => silo
    .AddOagents(options => options.AddStreamTopic("com.contoso.iot.reading-taken.v1"))
    .AddNatsStreams(nats => nats.Url = "nats://nats.messaging:4222"));

builder.UseOrleansClient(client => client
    .AddOagents(options => options.AddStreamTopic("com.contoso.iot.reading-taken.v1"))
    .AddNatsStreams(nats => nats.Url = "nats://nats.messaging:4222"));
```

A topic can't be both ordered and a stream topic. Subscriptions work as for any other topic: `[Subscribe]`, `OagentsOptions.Subscribe` and the subscription registry all route a stream topic's events.

`NatsStreamOptions` configures the transport, and the [journal tap](#the-journal-tap) and the [ephemeral topics' transport](#ephemeral-topics), which share them: `AddNatsStreams`, `AddNatsJournalTap` and `AddNatsEphemeralTopics` configure the same options, so a setting made for one applies to all. Set the options the same way in every silo and client:

| Option | Default | What it does |
|---|---|---|
| `Url` | `nats://localhost:4222` | The NATS server's URL. It can carry credentials, as the connection strings of [Aspire](aspire.md)'s NATS do: messages give the URL without them. |
| `Provision` | `true` | Creates the streams, the journal tap's included, and the consumer when they're missing ([Provisioning](#provisioning-and-nack)). |
| `MaxAge` | 7 days | How long the cluster's stream and its quarantine, when Oagents creates them, keep an event. |
| `JournalTapMaxAge` | 30 days | How long the journal tap's stream, when Oagents creates it, keeps an event. |
| `Replicas` | 1 | How many copies of each event those streams keep, each on its own NATS server: use 3 in production. |
| `DuplicateWindow` | 2 minutes | How long those streams remember an event's id, so that an event published again is kept once. |
| `AckWait` | 30 seconds | How long the stream waits for a silo to hand an event to a dispatcher before it delivers the event again. |
| `MaxAckPending` | 1,000 | How many events the cluster's silos can hold at once, in total, before handing them over. |
| `Concurrency` | 32 | How many of the stream's events each silo hands over at once, and how many ephemeral topics' events it delivers to subscribers at once. |
| `PublishTimeout` | 10 seconds | How long a publish waits for NATS to take a message before it fails, a day at most, and setting up a watch. On silos, it must be shorter than Orleans' response timeout, `SiloMessagingOptions.ResponseTimeout` (30 seconds by default), within which an outbox expects a publisher's answer. While the connection to NATS is lost, a publish fails at once. |

A silo or client that publishes a stream topic's event without the transport fails. For a client, `PublishAsync` throws `InvalidOperationException`. For an agent, the publish throws in its handler, and the handled event is dead-lettered at once, since retrying can't help.

## Names

Each cluster has its own streams, named after `OagentsOptions.ClusterName`. NATS doesn't allow dots in stream names, and in subjects a dot splits tokens, so the cluster name's dots become underscores. A cluster's name can't hold two underscores in a row, so `__` sets the quarantine's and the tap's streams apart from any cluster's stream:

| | Cluster `prod` | Cluster `contoso.eu-west` |
|---|---|---|
| Stream | `oagents_prod` | `oagents_contoso_eu-west` |
| An event type's subject | `oagents.prod.events.{type}` | `oagents.contoso_eu-west.events.{type}` |
| Quarantine stream | `oagents_prod__quarantine` | `oagents_contoso_eu-west__quarantine` |
| Quarantine subjects | `oagents.prod.quarantine.{kind}` | `oagents.contoso_eu-west.quarantine.{kind}` |
| Consumer, on the stream | `dispatch` | `dispatch` |
| [Journal tap](#the-journal-tap) stream | `oagents_prod__tap` | `oagents_contoso_eu-west__tap` |
| An event type's subject in the tap | `oagents.prod.tap.{type}` | `oagents.contoso_eu-west.tap.{type}` |
| An [ephemeral topic](#ephemeral-topics)'s subject, on core NATS | `oagents.prod.ephemeral.{type}` | `oagents.contoso_eu-west.ephemeral.{type}` |

Event types are dotted names, so a type prefix maps to a subject wildcard. For example, `oagents.prod.events.com.contoso.iot.>` matches every IoT event.

## Publishing

- **From a client:** `IAgentClient.PublishAsync` returns once the stream has stored the event. It throws if the stream refuses the event, for example because it's larger than the stream allows (`NatsJSApiException`); at once while the connection to NATS is lost (`NatsException`); and after `PublishTimeout`, 10 seconds by default, when NATS doesn't answer, or doesn't read what the process writes (`TimeoutException`), though the stream may store the event later. If the caller publishes the same event again within the stream's duplicate window, for example on a retry, the stream keeps only one copy.
- **From an agent:** `context.Publish` commits with the agent's turn, like any event the agent sends. The agent's outbox then hands the event to one of the cluster's 32 stream publishers, chosen by the event's identity. The publisher publishes the event, and answers only once the stream has stored it. Until then, the outbox retries, starting 1 second after the first attempt and doubling to 64 seconds, for up to 6 hours (`OutboxRetryTimeout`). After that it dead-letters the event in the agent's journal as undelivered, where `IDeadLetters` lists it for redrive. A refusal from the stream can't fail the turn, which has already committed. To spot refusals, watch dead letters and Orleans' outbox metrics.

Each event goes to the stream on its type's subject, in CloudEvents' protobuf format, with the header `Content-Type: application/cloudevents+protobuf`. Its `Nats-Msg-Id` is a digest of its source and id: the first 16 bytes of the SHA-256 of `{source}`, a NUL character and `{id}`, in UTF-8, as unpadded base64url (22 characters). Readers outside the cluster identify an event by its CloudEvents `source` and `id`, not by this header.

A silo or client that publishes before the streams exist creates them, unless `Provision` is off.

## Delivering

Every silo pulls from the stream's `dispatch` consumer, which shares the events among the silos. Each silo hands up to `Concurrency` events at once to the cluster's 32 stream dispatchers, chosen by each event's identity. Dispatchers are runtime agents, and their inboxes journal the events. A silo acknowledges an event to the stream once a dispatcher's inbox has it. The dispatcher's turn then looks up the topic's subscribers in its silo's routing table, and sends the event, unchanged, to each subscriber through its outbox. So:

- Each subscriber gets each event once, as from any publisher. Its inbox recognizes a repeat by the event's source and id.
- A subscriber that's slow, failing or away doesn't hold up the stream. The dispatcher's outbox retries the delivery. If it gives up, it dead-letters the event for that subscriber only; find it with `IDeadLetters` on the dispatcher (`oagents.streams.dispatcher/p0` … `p31`).
- A dispatcher routes only once its silo has the subscription registry's table, however long that takes. So a silo that's starting doesn't miss subscriptions made at run time.
- If a silo took an event and didn't hand it over, for example because the silo went away, the stream delivers the event again to another silo once `AckWait` is up. A dispatcher's inbox recognizes the event if it already has it.
- A dispatcher whose inbox is full turns the event back. The stream delivers it again after 1, 2, 4… seconds, at most 30.

A stream topic's events aren't ordered, which is why a stream topic can't be an ordered topic.

## Producers outside the cluster

A producer publishes a CloudEvent to its type's subject, in one of two formats:

- structured JSON, `application/cloudevents+json`. A message without a `Content-Type` header is read as JSON, and parameters such as a charset are ignored;
- protobuf, `application/cloudevents+protobuf`.

With the NATS CLI:

```shell
nats req oagents.prod.events.com.contoso.iot.reading-taken.v1 \
  -H "Content-Type:application/cloudevents+json" \
  -H "Nats-Msg-Id:r-1001" \
  '{"specversion":"1.0","id":"r-1001","source":"urn:contoso:sensors","type":"com.contoso.iot.reading-taken.v1","subject":"s-17","datacontenttype":"application/json","data":{"celsius":21.5}}'
```

`nats req` waits for the stream's acknowledgement, as a JetStream client's publish does; `nats pub` doesn't wait. With a `Nats-Msg-Id`, such as the event's id, the stream keeps only one copy of a message published again within its duplicate window. A producer that also publishes the same events through Oagents' clients uses their digest ([Publishing](#publishing)), so that the stream keeps one copy whichever way an event comes. Either way, the subscribers' inboxes recognize an event by its source and id.

The event reaches the agents that subscribe to its type, just like an event published in the cluster: for a type subscription, the agent whose key is the event's `subject`.

Binary-mode CloudEvents, which carry their attributes in `ce-` headers, aren't supported yet.

## The quarantine

If the cluster can't take a message, the message goes to the quarantine stream unchanged, with two headers added: `Oagents-Quarantine-Reason` says why, and `Oagents-Quarantine-Subject` gives its original subject. The stream then moves on without it. The reason is one line of at most about a kilobyte: control characters, such as those of an invalid value that it quotes, are escaped as `\u000D`, and a long reason is cut. The copy keeps the message's other headers, except NATS's own `Nats-` headers, which NATS would act on again, such as an expected sequence, and headers that NATS.Net won't write, such as a name with a control character. NATS.Net hands over a message whose headers it can't parse without its data, so the silo reads the data from the stream, and quarantines it as unreadable, without its headers. The quarantine subject's last token tells what went wrong:

| Subject | What it holds |
|---|---|
| `….quarantine.unreadable` | Messages that aren't events Oagents can read: an unknown content type, JSON or protobuf that isn't a CloudEvent, or headers that can't be parsed |
| `….quarantine.refused` | Events published on another type's subject; events of ordered topics, which only the cluster's agents publish, in order; and events that no inbox admits |
| `….quarantine.dead-lettered` | Events that a dispatcher's inbox refused permanently |

Each message is kept once, with the message id `{stream}:{sequence}`. To replay a message once its problem is fixed, publish it again to its original subject.

If JetStream refuses the copy for good, because it's larger than the quarantine takes, its headers are larger than JetStream takes, the quarantine is sealed, or another stream has its subject, the silo keeps a bare copy: the message's data with the two headers alone. If JetStream refuses that too, or the copy is larger than NATS's maximum payload, the silo terminates the message, so the stream doesn't deliver it again, and logs an error. NATS announces it on `$JS.EVENT.ADVISORY.CONSUMER.MSG_TERMINATED.{stream}.dispatch`, with its sequence in the stream; with Limits retention, the stream keeps it until `MaxAge`. Other failures pass, for example while NATS is away, while the quarantine is busy (429), while a duplicate is still in process (409), or while the account is out of storage: the stream delivers the message again later.

## Provisioning and NACK

By default, the silos create the stream, its quarantine and the consumer when they start, if they're missing. A client creates the streams if it publishes first. The streams use Limits retention and file storage, with `MaxAge`, `DuplicateWindow` and `Replicas` from the options. The consumer is durable, acknowledges explicitly, uses `AckWait` and `MaxAckPending` from the options, has no limit on deliveries, and starts from the stream's first event.

Oagents never changes streams or consumers that already exist, so whatever manages them owns their settings. In Kubernetes, NACK can manage them, with `Provision` off. A silo then dispatches only once the stream, its quarantine and the consumer all exist: without the quarantine, it couldn't set aside what the cluster can't take. Keep Limits retention on both streams: readers outside the cluster need it, and with WorkQueue or Interest retention, a stream deletes the messages that the silos acknowledge or terminate.

```yaml
apiVersion: jetstream.nats.io/v1beta2
kind: Stream
metadata:
  name: oagents-prod
spec:
  name: oagents_prod
  subjects: ["oagents.prod.events.>"]
  retention: limits
  storage: file
  maxAge: 168h
  duplicateWindow: 2m
  replicas: 3
---
apiVersion: jetstream.nats.io/v1beta2
kind: Stream
metadata:
  name: oagents-prod-quarantine
spec:
  name: oagents_prod__quarantine
  subjects: ["oagents.prod.quarantine.>"]
  retention: limits
  storage: file
  maxAge: 720h
  replicas: 3
---
apiVersion: jetstream.nats.io/v1beta2
kind: Consumer
metadata:
  name: oagents-prod-dispatch
spec:
  streamName: oagents_prod
  durableName: dispatch
  filterSubject: "oagents.prod.events.>"
  deliverPolicy: all
  ackPolicy: explicit
  ackWait: 30s
  maxAckPending: 1000
  maxDeliver: -1
```

Keep these consumer settings: the filter on the stream's events, `ackPolicy: explicit` and `maxDeliver: -1`. A silo turns an event back only while no dispatcher can take it yet, or while NATS fails for a while, and sets aside anything that the cluster can't take at all, in the quarantine or by terminating it. So a limit on deliveries would only drop events that could still be delivered.

JetStream doesn't share subjects between streams, so no other stream can have any of the cluster's streams' subjects: to copy their events into another stream, as to archive them, give that stream sources or a mirror instead. While another stream has some of them, the stream that would have them can't be created, and the silos' error names the stream that has them. Before the journal tap, the quarantine was `oagents_{cluster}_quarantine`, with one underscore: on a NATS where it's left, delete it, once nothing needs what it holds.

## Retention and deduplication

- The stream keeps each event for `MaxAge`, 7 days by default, whether or not the silos have dispatched it: Limits retention lets readers outside the cluster read events too. An event that no silo dispatches in time, for example because the silos were down that long, is lost.
- The stream recognizes an event published again by its `Nats-Msg-Id`, within `DuplicateWindow`. The dispatchers' and subscribers' inboxes recognize an event delivered again within their deduplication window of 7 hours (an hour above Orleans' `OutboxRetryTimeout`). An event published again after both windows have passed reaches its subscribers again.
- One edge case: suppose a silo hands events to dispatchers but stops before acknowledging them, and every silo then stays down for more than 7 hours. The stream delivers those events again after the outage, and their subscribers can handle them a second time.

## Scaling

The silos can scale on the `dispatch` consumer's pending events with KEDA's NATS JetStream scaler, alongside the saturation signals in design plan §9.2:

```yaml
triggers:
- type: nats-jetstream
  metadata:
    natsServerMonitoringEndpoint: "nats.messaging.svc.cluster.local:8222"
    account: "$G"
    stream: "oagents_prod"
    consumer: "dispatch"
    lagThreshold: "1000"
```

## The journal tap

The journal tap is a stream of its own, `oagents_{cluster}__tap`, with every event that an agent's turn commits. It's for analytics, projections, archives and readers in other languages, which can't read the agents' journals. Add it to every silo:

```csharp
builder.UseOrleans(silo => silo
    .AddOagents()
    .AddNatsJournalTap(nats => nats.Url = "nats://nats.messaging:4222"));
```

### What it has

Every event that an agent publishes, on any topic, stream topics included, and every event that it sends, to another agent or to itself, as when it schedules one; and the events of its schedules' occurrences ([schedules](schedules.md)), which the runtime sends it in the journal write that triggers them. A turn hands its events to the tap through its outbox, in the same journal write as its state and its other events. So the tap gets an event once its turn commits, and nothing of a turn that fails: there's no second write to keep in step.

The tap doesn't have:

- events that clients publish or send: no journal commits them before they reach agents' inboxes. The tap has the events that agents send in answer.
- the copies of a stream topic's event that a dispatcher sends the topic's subscribers: the publisher's turn tapped the event.
- events from producers outside the cluster, which the cluster's stream has.
- the copies of an event that the runtime sends an agent, to retry the event or to release one that it held for an ordered topic.

### Format

Each event goes on its type's subject, `oagents.{cluster}.tap.{type}`, in CloudEvents' structured JSON format, which any language reads with a JSON parser. It has the header `Content-Type: application/cloudevents+json`, and the same `Nats-Msg-Id` as in the cluster's stream, a digest of its source and id ([Publishing](#publishing)). Some events go otherwise:

| An event… | Goes |
|---|---|
| whose type isn't an event type name, so a subject can't hold it, such as one with a space | on `oagents.{cluster}.tap._`, with its type in the event |
| that JSON can't write, such as one whose JSON data nests deeper than 64 levels, or that's too large for the tap as JSON | as the protobuf that its turn committed, with `Content-Type: application/cloudevents+protobuf` |
| too large for the tap, or for NATS, even as protobuf | without its data, as JSON, with the header `Oagents-Tap-Data-Omitted` giving the data's size in bytes |

### Delivery

At least once, in no particular order:

- While the tap's stream refuses an event for a while, or NATS is away, the agent's outbox hands it to the tap again, for up to 6 hours, then dead-letters it as undelivered: `IDeadLetters` lists it, and redriving it taps it. So the tap catches up after an outage of up to 6 hours, not of its whole retention. An agent keeps its newest 1,000 dead letters, of every kind: an outage that leaves an agent more than that drops its oldest, which can't be redriven then.
- While NATS is away, a publish to the tap fails at once, and one that NATS doesn't answer fails after `PublishTimeout`, so the outboxes' retries hold nothing until NATS is back.
- The stream keeps an event that's published again within its duplicate window once. If it's published again later, as when an acknowledgement was lost and the outbox retried after the window, the stream keeps it twice: readers recognize an event by its `source` and `id`.
- The stream's order is the order in which the publishers stored the events, not the order in which agents committed them, so an ordered topic's events can be out of order.
- The tap is one more receiver of each event, and an agent refuses to send a different event with the identity, the source and id, of one that a receiver doesn't have yet ([§4.3 of the design plan](02-design-plan.md#43-topics-subscriptions-and-delivery)). So while NATS is away, an agent that reuses an identity for another event, which CloudEvents forbids, has the other event refused, where it would have been sent once its other receivers had the first.

### Retention and provisioning

A silo creates the tap's stream when it first publishes to it, if it's missing. The stream uses Limits retention and file storage, with `JournalTapMaxAge` (30 days by default), `DuplicateWindow` and `Replicas` from `NatsStreamOptions`. With `Provision` off, which turns off the creation of every stream, the cluster's included, create it first, as with NACK: until it exists, the outboxes retry. Each event costs one more delivery from its agent's outbox, about half a kilobyte in the agent's journal, as for one more receiver, and a publish to NATS.

### Reading it

Any NATS client, in any language, reads the tap: an ordered consumer from the stream's start replays it, and one on `oagents.{cluster}.tap.com.contoso.>` reads one organization's events. A reader checks each message's `Content-Type`, since an event that JSON can't carry is in protobuf. [`read_tap.py`](../../tests/Oagents.Streams.Nats.Tests/read_tap.py), which the tests run, reads both with nothing but Python's standard library. An event that an agent created from a payload carries its schema's id as its `dataschema`, which names the JSON Schema of its data ([event types](event-types.md#schema-ids-and-dataschema)).

## Ephemeral topics

An **ephemeral topic**'s events are for whoever is listening when they're published, such as a UI, a dashboard, or a bridge to another system: progress, status and telemetry-like signals that matter only then. They go on core NATS, which keeps nothing, rather than through journals or a stream, so they're cheap and lossy. An ephemeral topic is an event type that `AddEphemeralTopic` names; silos and clients both name it, and both add the transport:

```csharp
builder.UseOrleans(silo => silo
    .AddOagents(options => options.AddEphemeralTopic("com.contoso.campaigns.progressed.v1"))
    .AddNatsEphemeralTopics(nats => nats.Url = "nats://nats.messaging:4222"));

builder.UseOrleansClient(client => client
    .AddOagents(options => options.AddEphemeralTopic("com.contoso.campaigns.progressed.v1"))
    .AddNatsEphemeralTopics(nats => nats.Url = "nats://nats.messaging:4222"));
```

A topic is durable, ordered, a stream topic, or ephemeral: only one. Publishing an ephemeral topic's event without the transport fails as for a stream topic, and so does watching one.

### Publishing

- **From an agent:** `context.Publish` stages the event in the turn, written in the format it goes in, so that it goes as it was. It isn't journaled: once the journal write that commits the turn is durable, the silo publishes it. So a turn that fails, or whose write fails, publishes nothing, and when the agent's inbox runs the event again, that turn publishes its own. A handler's events show only once it returns: for progress within a long step, such as a model's reply, use the conversation's drafts ([design plan §5.1](02-design-plan.md#51-chatagent)), not an ephemeral topic. An ephemeral event can't be scheduled (`DeliverAt`), and the journal tap doesn't have them.
- **The silo's publisher:** each silo publishes its agents' ephemeral events one at a time, in the order their writes released them, from a queue that holds 10,000 events and 64 MiB at most. It never holds a turn up: while NATS is away, each publish fails at once, and while NATS doesn't read, after `PublishTimeout`; and what doesn't fit in the queue is dropped. A turn's ephemeral events can be lost after its write, as when the silo stops then.
- **From a client:** `IAgentClient.PublishAsync` returns once NATS.Net has taken the event to send, not once NATS, or anyone, has it. It throws at once while the connection to NATS is lost (`NatsException`), after `PublishTimeout` while NATS doesn't read (`TimeoutException`), and if the event is too large for NATS (`NatsPayloadTooLargeException`).

Each event goes on its type's subject, `oagents.{cluster}.ephemeral.{type}`, in CloudEvents' structured JSON format, `Content-Type: application/cloudevents+json`; or in protobuf, `application/cloudevents+protobuf`, if JSON can't write it, or it's too large for NATS as JSON. One too large even so isn't published. There's no `Nats-Msg-Id`, since core NATS keeps nothing to recognize it by.

### Delivering to subscribers

Subscriptions work as for any other topic. The cluster's silos share the ephemeral subjects in a queue group, `dispatch`, so each event reaches one silo. That silo makes one attempt to deliver it to each subscriber's inbox, as its routing table has the subscribers then. An inbox that accepts the event handles it as any event, retries and dead letters included, so the event costs the subscriber a journal write, as any event does; the publisher journals nothing. An event is lost for a subscriber whose inbox is full, or refuses it, and when the call fails, though such a call may have arrived. Nothing tries again.

A silo joins the group once it routes with the registry's subscriptions, so it doesn't take events from silos that route with them meanwhile. It takes only the events of the topics it declares ephemeral, on their types' subjects: a durable or stream topic's event published there, or anything that isn't an event, is dropped.

### Watching

A client, or a gateway co-hosted in a silo, watches ephemeral topics with `IAgentClient.WatchAsync`: those of an event type that the process declares ephemeral, or of the ones that a prefix of whole segments begins, such as `com.contoso.campaigns.`. The task completes once NATS has the subscription, so the watch gets what's published from then on: subscribe first, then act. Read the watch once, with `await foreach`, and dispose it to end it:

```csharp
await using var progress = await agents.WatchAsync("com.contoso.campaigns.progressed.v1", cancellationToken);
await agents.SendAsync(campaign, new CampaignStarted(brief), cancellationToken);
await foreach (var @event in progress.WithCancellation(cancellationToken))
{
    // Every tenant's events: a gateway passes on only the caller's.
}
```

Setting a watch up throws at once while the connection to NATS is lost (`NatsException`), and after `PublishTimeout` when NATS doesn't answer (`TimeoutException`). NATS may have the subscription by then, so the process unsubscribes once NATS answers again.

A watch is best effort. It loses what's published while NATS is away, and NATS.Net subscribes it again after reconnecting. One that reads too slowly loses events too: NATS.Net holds 1,024 for it, and makes room for each newcomer by dropping the newest it holds. So where it matters, as for a UI that shows a status, a reader goes back to the authoritative state, such as by asking the agent, and orders what it gets by the state's own revision, not by arrival.

### Other languages

Any NATS client, in any language, publishes and watches ephemeral topics: a subscription to `oagents.{cluster}.ephemeral.com.contoso.>` watches one organization's, and a publish of a CloudEvent in structured JSON, or in protobuf with its `Content-Type`, to its type's subject reaches the topic's subscribers and watchers. [`watch_ephemeral.py`](../../tests/Oagents.Streams.Nats.Tests/watch_ephemeral.py), which the tests run, watches with nothing but Python's standard library.

The ephemeral subjects are the cluster's private bus, as its streams are: grant them only to the cluster's processes and to producers that it trusts. Oagents doesn't check who published an event: the subject must be its type's, but its `tenantid`, `actor` and `source` are the publisher's word. A tenant-facing UI watches through the gateway, which passes on only the caller's tenant's events.

### Metrics

| Metric | Tags | What it counts |
|---|---|---|
| `oagents.ephemeral.published` | `oagents.event.type` | Events that the process handed to NATS: its agents', after their turns, and its clients'. |
| `oagents.ephemeral.dropped` | `oagents.ephemeral.stage`, `oagents.ephemeral.reason`, `oagents.event.type` | Events that the process dropped where it saw them. The event type is one that the process declares ephemeral, or empty. |

| Stage | Reason | Dropped because |
|---|---|---|
| `publish` | `overflow` | The silo's publisher's queue was full. |
| `publish` | `unavailable` | NATS was away, or didn't take the event within `PublishTimeout`. |
| `publish` | `too_large` | The event is too large for NATS, even as protobuf. |
| `publish` | `stopped` | The silo stopped first. |
| `publish` | `failed` | The transport failed unexpectedly: the silo's log says why. |
| `dispatch` | `backpressured` | The subscriber's inbox was full. |
| `dispatch` | `rejected` | The subscriber's inbox refused the event. |
| `dispatch` | `failed` | The call to the subscriber failed: it may have arrived. |
| `dispatch` | `stopped` | The silo stopped first: an event that it held, or a delivery still in hand 10 seconds later, which may have arrived. |
| `dispatch`, `watch` | `unreadable` | The message isn't an event that Oagents reads. |
| `dispatch`, `watch` | `refused` | The event isn't on its type's subject, or its type isn't a topic that the process declares ephemeral. |
| `dispatch`, `watch` | `slow` | NATS.Net dropped it, since the silo's dispatch, or the watch, read too slowly. |

Each count is local: a watch's drop is the watching process's, and a publisher's isn't anyone else's. At the `dispatch` stage, an event that the silo doesn't take counts once, and one that it fails to deliver counts once for each subscriber.

## Not yet

- Binary-mode CloudEvents (`ce-` headers).
- Streams other than NATS JetStream, such as Event Hubs.
- Clients' events in the journal tap, which needs durable ingress: a journal that commits a client's events before they reach agents.
- Ephemeral topics: a transport in memory for tests, and one within Orleans for deployments without NATS; typed watches, and watches filtered by subject or tenant; tenant-facing access to NATS, with subjects or accounts per tenant.
