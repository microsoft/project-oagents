# Journals that each release recovers

> **Status:** v0.1 · **Date:** 2026-12-06 · journals with work pending in every piece of state that Oagents journals, recorded in both of Orleans' journal formats, snapshotted or not, which each build recovers: its own, earlier builds', and a later release's (P1-04, part 3); the JSON Schemas of what Oagents journals, and state migrations, come with its fourth part
> **Companions:** [`02-design-plan.md`](02-design-plan.md) §4.5 (state and journaling) · [`testing.md`](testing.md#journals-to-recover) (journal sets) · [`event-types.md`](event-types.md#journals-name-no-types) (journals name no types) · [`03-implementation-plan.md`](03-implementation-plan.md) (P1-04) · [Phase 0 review](04-phase-0-review.md#3-conditions-of-the-go) (deliberate upgrades)

An agent's journal is its state and its pending work: events accepted and not yet handled, events sent and not yet delivered, retries, events scheduled for later, an ordered topic's held events and gaps, dead letters. A deployment stops the silos of one build and starts the next, whose agents recover from their journals: those with pending work at once, since durable messaging wakes them through Durable Jobs, whose new silos take over the stopped silos' shards. So each release must read what the one before it wrote, and finish the work it left; and, when a deployment is rolled back, what the one after it wrote. Oagents' tests check both with recorded journals, as MAF's durable extension does with its versioned state fixtures.

## The scenario

A small application, the [warehouse](../../tests/Oagents.Runtime.Tests/Journals/Warehouse.cs), leaves work pending in every piece of state that Oagents journals, and in Orleans' inboxes, outboxes and Durable Jobs shards:

| Pending when the cluster stops | Where it's journaled |
|---|---|
| An order, in every kind of durable state: a value, a dictionary, a list, a queue, a set and a log | the agent's own states |
| An event published to two packers, and delivered to one | `oagents.sent.events`, `oagents.sent.deliveries`, the outbox |
| An event published to two dispatchers for an hour later: one's inbox holds it until then, and the other's delivery waits | `oagents.sent.events`, with its `DeliverAt`; `oagents.sent.deliveries`; the outbox; the receiver's inbox, and a Durable Jobs shard |
| A task sent to the picker for an hour later, not delivered yet | `oagents.sent.deliveries`, with the event and its `DeliverAt`; the outbox |
| A count held until the one before it arrives | `oagents.ordered.held` and `oagents.ordered.streams`, and the sender's `oagents.ordered.sequences` |
| A count that the receiver gave up on, which arrives late | `oagents.ordered.missed`, the outbox |
| A failed task's retry | the inbox: the retry's copy, with its attempt |
| A task dead-lettered | the inbox |
| A subscription made at run time | the subscription registry's `epoch`, `version` and `subscriptions` |

The cluster's silos stop gracefully, as a deployment stops them, and a new cluster recovers a copy of its journals ([journal sets](testing.md#journals-to-recover)). Its clock starts where the stopped one's left off, so its agents recover as if no time had passed: durable messaging measures a delivery's retries, and an inbox the events it remembers, from when they were sent, by that clock. The new cluster finishes the work: the deliveries go out, the retry runs, the held count follows the missing one when it arrives, the count given up on is dead-lettered as late, and the reminders and the task come due an hour later. Then it checks each agent's state and dead letters, that the subscriptions made in code and at run time still route, and that the sender numbers its next ordered event after its last.

The scenario runs in four variants: Orleans' JSON journal, the default, and its binary format, each with the store taking a snapshot after every append, or not, so that both a journal's log and its snapshots are recovered.

## This build's journals

[`JournalCompatibilityTests`](../../tests/Oagents.Runtime.Tests/Journals/JournalCompatibilityTests.cs) runs the scenario in each variant, and recovers each: the build recovers what it writes.

## Earlier builds' journals

`tests/Oagents.Runtime.Tests/Journals/Recorded/{date}-{shape}/{variant}` keeps the journals that earlier builds wrote in the scenario, as their stores held them. `RecordedJournalTests` recovers each, which must finish its work and pass the checks: a change, in Oagents or in Orleans, that an earlier build's journals don't survive fails it.

A recording's shape names what its build writes: for each kind of journal, each state and each command, the structure of what it holds, without its values. A structure keeps objects' property names, the kinds of their values, the kinds of records (such as an inbox's `accept` and `complete`), and the attributes of the events in payloads. The shape comes from the JSON journals without snapshots, which keep every write: what a snapshot holds depends on when the store took it. A build whose shape no recording has writes something new, which later builds must recover too, so the test fails until it's recorded: run it with `OAGENTS_RECORD_JOURNALS=1`, and commit the recording with the change. CI never records.

A recording is deleted only to stop supporting upgrades from the builds that wrote it, deliberately, in a pull request of its own. The warehouse's agents are frozen as an application's are across a deployment: change them only compatibly, since every recording must still pass.

## A later release's journals

A rollback leaves the earlier release with journals that the later one wrote. `JournalCompatibilityTests` adds to the JSON variants what a later release may add, and checks that this build recovers them, finishes the work, and keeps what it doesn't know:

| A later release adds | This build |
|---|---|
| A piece of state that this build doesn't declare | keeps it, through its snapshots, for the journal's retirement grace period, seven days unless `JournaledStateManagerOptions.RetirementGracePeriod` says otherwise, so that rolling forward again finds it; Orleans removes it at a compaction after that |
| Properties of the objects that Oagents journals | ignores them, and drops them at its next snapshot |
| An attribute of an event, and a protobuf field that CloudEvents doesn't define | keeps the event as it was sent, since inboxes, outboxes, held events and dead letters store it as bytes; it reads the attribute as an extension, and skips the field |

So a later release adds only what an earlier one can ignore: a piece of state, an optional property, an extension attribute. A property that an earlier release mustn't drop needs a piece of state of its own, and a change that an earlier release can't read is a new piece of state with a migration (P1-04, part 4). What Orleans journals for itself, such as its inboxes' and outboxes' records, evolves with Orleans, which keeps the codecs of retired states and formats through the rollback window.

## Upgrading Orleans

The pinned nightly build is upgraded in a pull request of its own ([conventions](03-implementation-plan.md)). The recordings check that the new build recovers the journals that the old one wrote, with their pending work; if the new build writes another shape, the pull request records it.

## Not yet

- Other journal stores: the tests' store keeps journals as Orleans' volatile store does. Providers such as Redis and Azure Storage keep the same bytes, with metadata of their own.
- The JSON Schemas of what Oagents journals, and migrations of state whose type changes incompatibly (P1-04, part 4).

An application checks that its own releases recover each other's journals the same way, with the test kit's [journal sets](testing.md#journals-to-recover).
