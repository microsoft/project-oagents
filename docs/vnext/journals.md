# Journals that each release recovers

> **Status:** v0.5 · **Date:** 2026-12-07 · journals with work pending in every piece of state that Oagents journals, recorded in both of Orleans' journal formats, snapshotted or not, which each build recovers: its own, earlier builds', and a later release's (P1-04, part 3); v0.2 adds state versions and migrations (P1-04, part 4); v0.3 adds the JSON Schemas of agents' state, Oagents' and applications', which a test checks against their recorded revisions (P1-04, part 5); v0.4 adds agents' schedules, which the warehouse's clock leaves pending (P1-09, part 1); v0.5 adds a schedule that the clock's class declares (P1-09, part 2)
> **Companions:** [`02-design-plan.md`](02-design-plan.md) §4.5 (state and journaling) · [`testing.md`](testing.md#journals-to-recover) (journal sets) · [`event-types.md`](event-types.md#journals-name-no-types) (journals name no types) · [`03-implementation-plan.md`](03-implementation-plan.md) (P1-04) · [Phase 0 review](04-phase-0-review.md#3-conditions-of-the-go) (deliberate upgrades)

An agent's journal is its state and its pending work: events accepted and not yet handled, events sent and not yet delivered, retries, events scheduled for later, schedules, an ordered topic's held events and gaps, dead letters. A deployment stops the silos of one build and starts the next, whose agents recover from their journals: those with pending work at once, since durable messaging wakes them through Durable Jobs, whose new silos take over the stopped silos' shards. So each release must read what the one before it wrote, and finish the work it left; and, when a deployment is rolled back, what the one after it wrote. Oagents' tests check both with recorded journals, as MAF's durable extension does with its versioned state fixtures.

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
| The clock's schedules: a stocktake every half minute, which triggered once, a restock and an audit for later, and a census every hour, which its class declares | `oagents.schedules`, which marks the census as the class's; `oagents.schedules.wake-ups` and the inbox: the wake-up for the first that's due, and the census's, which the clock sent as it activated; a Durable Jobs shard |

The warehouse's state is at version 1, in `oagents.state.version`: its orders keep their items as lines with quantities, which earlier releases kept as lists of items, and migrate as the warehouse activates ([below](#migrating-an-agents-state)). So the recordings that earlier builds made at version 0 recover through the migration.

The cluster's silos stop gracefully, as a deployment stops them, and a new cluster recovers a copy of its journals ([journal sets](testing.md#journals-to-recover)). Its clock starts where the stopped one's left off, so its agents recover as if no time had passed: durable messaging measures a delivery's retries, and an inbox the events it remembers, from when they were sent, by that clock. The new cluster finishes the work: the deliveries go out, the retry runs, the held count follows the missing one when it arrives, the count given up on is dead-lettered as late, and the reminders, the task and the clock's restock come due an hour later, as the stocktake triggers once more, for its latest occurrence ([schedules](schedules.md#missed-occurrences)), and the census for its hour; the audit waits. The clock is newer than the recordings before it, which the scenario doesn't check it in; and its census newer than the clock, which a clock that an earlier build recorded has from its activation in the cluster that recovers it ([declaring schedules](schedules.md#declaring-schedules)). The scenario starts just after the top of an hour, so that the census doesn't trigger before the journals are copied, which then hold the same of it in every run. Then it checks each agent's state and dead letters, that the subscriptions made in code and at run time still route, and that the sender numbers its next ordered event after its last.

The scenario runs in four variants: Orleans' JSON journal, the default, and its binary format, each with the store taking a snapshot after every append, or not, so that both a journal's log and its snapshots are recovered.

## This build's journals

[`JournalCompatibilityTests`](../../tests/Oagents.Runtime.Tests/Journals/JournalCompatibilityTests.cs) runs the scenario in each variant, and recovers each: the build recovers what it writes.

## Earlier builds' journals

`tests/Oagents.Runtime.Tests/Journals/Recorded/{date}-{shape}/{variant}` keeps the journals that earlier builds wrote in the scenario, as their stores held them. `RecordedJournalTests` recovers each, which must finish its work and pass the checks: a change, in Oagents or in Orleans, that an earlier build's journals don't survive fails it.

A recording's shape names what its build writes: for each kind of journal, each state and each command, the structure of what it holds, without its values. A structure keeps objects' property names, the kinds of their values, the kinds of records (such as an inbox's `accept` and `complete`), and the attributes of the events in payloads. The shape comes from the JSON journals without snapshots, which keep every write: what a snapshot holds depends on when the store took it. A build whose shape no recording has writes something new, which later builds must recover too, so the test fails until it's recorded: run it with `OAGENTS_RECORD_JOURNALS=1`, and commit the recording with the change. CI never records.

A recording is deleted only to stop supporting upgrades from the builds that wrote it, deliberately, in a pull request of its own. The warehouse's agents change only as an application's do across a deployment, since every recording must still pass: compatibly, or with a migration, as their orders did.

## A later release's journals

A rollback leaves the earlier release with journals that the later one wrote. `JournalCompatibilityTests` adds to the JSON variants what a later release may add, and checks that this build recovers them, finishes the work, and keeps what it doesn't know:

| A later release adds | This build |
|---|---|
| A piece of state that this build doesn't declare | keeps it, through its snapshots, for the journal's retirement grace period, seven days unless `JournaledStateManagerOptions.RetirementGracePeriod` says otherwise, so that rolling forward again finds it; Orleans removes it at a compaction after that |
| Properties of the objects that Oagents journals | ignores them, and drops them at its next snapshot |
| An attribute of an event, and a protobuf field that CloudEvents doesn't define | keeps the event as it was sent, since inboxes, outboxes, held events and dead letters store it as bytes; it reads the attribute as an extension, and skips the field |

The grace period is the journal's, not each rollback's. It starts when an earlier release first writes a journal after recovering state that it doesn't declare, and it carries over to later rollbacks: only a compaction by a release that declares the state, once the period has passed, ends it. So once a first rollback's period has passed, a second rollback, however short, removes the state at the earlier release's first compaction, unless the later release has compacted the journal since.

So a later release adds only what an earlier one can ignore: a piece of state, an optional property, an extension attribute. A property that an earlier release mustn't drop needs a piece of state of its own, and a change that an earlier release can't read is a new piece of state with a [migration](#migrating-an-agents-state), which the earlier release then doesn't run. What Orleans journals for itself, such as its inboxes' and outboxes' records, evolves with Orleans, which keeps the codecs of retired states and formats through the rollback window.

## Migrating an agent's state

An agent's state changes across releases in one of two ways.

**Compatibly,** under the same name: the next release reads what the earlier one journaled, and, after a rollback, the earlier release reads what the next one journaled. So a piece of state's type changes as an event type's payload does, compatibly both ways ([evolving an event type](event-types.md#evolving-an-event-type)): an optional property, with a default, can come and go; a required one, a property's type, even a wider one, an enum's values and a rename can't. The JSON journal reads a type by its JSON contract, which skips the properties that the type lacks; Orleans' binary format reads its members by their `[Id]`s, so a new member takes a new id, and an id is never given to another member, nor its member another type. An earlier release drops the properties that it doesn't know at its next snapshot ([above](#a-later-releases-journals)). A new piece of state is compatible too, while rollbacks stay within the journal's retirement grace period: an earlier release keeps the state that it doesn't declare that long, and then removes it ([above](#a-later-releases-journals)).

**Incompatibly,** under a new name, with the next state version. The agent class keeps the old name's state, with its old type, and moves it to the new one in `MigrateState`:

```csharp
[Agent("billing")]
public sealed class BillingAgent(AgentContext context) : Agent(context), IHandle<OrderPlaced>
{
    // Version 1: invoices with their currency, which version 0's amounts lack.
    private readonly IDurableDictionary<string, Invoice> _invoices = context.State.GetOrAddDictionary<string, Invoice>("invoices.v1");

    // Version 0's amounts, kept to migrate them.
    private readonly IDurableDictionary<string, decimal> _amounts = context.State.GetOrAddDictionary<string, decimal>("invoices");

    protected override int StateVersion => 1;

    protected override void MigrateState(int version)
    {
        if (version < 1 && _amounts.Count > 0)
        {
            foreach (var (order, amount) in _amounts)
            {
                _invoices[order] = new Invoice(amount, "EUR");
            }

            _amounts.Clear();
        }
    }

    public ValueTask HandleAsync(OrderPlaced order, EventContext context) { /* … _invoices … */ }
}
```

- **When:** as an agent activates, once it has recovered its journal, and before it handles an event or a request, or `OnActivateAsync` runs. The runtime journals the agent's state version, `oagents.state.version`, and calls `MigrateState` when it's lower than the class's `StateVersion`, with the recovered version: 0 for an agent whose journal no version wrote, and for a new agent, whose state is empty. A migration that finds nothing to migrate changes nothing: hence `Count` before `Clear`, which journals a change.
- **Commit:** the migration's changes, and the new version, commit with the agent's next journal write, as a handler's changes do. Until then, each activation migrates again, from the journal as it was: a migration reads the agent's state and changes it, and nothing else, such as staging events. One that throws fails the activation, and leaves the journal as it was: the agent's events wait, as for an agent whose state a later release wrote (below), until a fix is deployed.
- **A later release's state:** an agent whose journal holds a higher version than its class reads doesn't activate, so that no release changes the state of a later version than its own. In a rollout, an agent that migrated on a silo of the new release, and later activates on one of the old release, waits so: its senders deliver again, as when a silo goes away, outboxes for six hours, the client a few times before its call fails, until a silo of the new release activates it. After a rollback across a migration, the migrated agents wait until a release that reads their version runs again: roll forward.
- **This version of Oagents first:** the release before a migration must run on this version of Oagents, or a later one, for a rollback to refuse what the migration wrote. An earlier version runs the earlier class against the migrated journal: the old state holds what the migration left of it, nothing if it cleared it, and the new state and the version are state that the earlier version doesn't declare, which it keeps for the journal's retirement grace period, and removes at its first compaction after that ([above](#a-later-releases-journals)). Rolled forward before then, the agent keeps its version, so what the earlier release wrote to the old state never migrates; rolled forward after, the agent migrates again, from what's left of the old state. Either way, state is lost: so a release on this version of Oagents goes before a release that migrates.
- **How long to keep a migration:** an agent that doesn't activate keeps its earlier version's state until it does, however many releases later. So keep the old state's declaration, and the migration, while such agents may remain. An agent that activates on a release that no longer declares its old state can't migrate it, and takes its class's version all the same, so no later release migrates it either: Orleans keeps the old state for the journal's retirement grace period, and removes it at a compaction after that.
- **Metrics:** `oagents.state.migrated` counts the activations that migrated their agent's state, by agent type, `oagents.state.from_version` and `oagents.state.to_version`. A new agent's activations count too, from version 0, until its first journal write: its state starts empty, at version 0, and Orleans doesn't tell a new journal from one that no version wrote. So a count from a version above 0 shows that agents of that version still activate, and one from version 0 can be new agents; neither shows the agents that don't activate. `oagents.state.refused` counts the activations that failed because a later release had written their agent's state, by agent type.
- **Analyzer:** [OAG0023](diagnostics.md#oag0023) reports a `MigrateState` of a class that keeps version 0, which never runs.

A test of a migration recovers the journals that an earlier release recorded, with the test kit's [journal sets](testing.md#journals-to-recover), as the warehouse's tests do: its orders migrate from the recordings made before version 1. Oagents changes the state that it journals itself only compatibly, which the recordings check.

## The schemas of agents' state

Each piece of state that an agent class declares has a JSON Schema, from the JSON contracts that the JSON journal writes it with, as an event type has one from its payload's contract ([event types](event-types.md#schemas)). A test checks it against the revisions that the source tree records, as event types' are, so a change that would break the journals that hold the state fails the test, and tells that the change needs a [migration](#migrating-an-agents-state).

**What the generator records.** The Oagents source generator records the state that each agent class declares with `AgentState`'s `GetOrAdd` methods, in its own members and its base classes' in its assembly, each by its name, which must be a constant, and with the types it holds, in the assembly's registrations, as it records event types:

```csharp
options.AddState("billing", "invoices.v1", global::Oagents.StateKind.Dictionary, typeof(global::Contoso.Billing.Invoice), keyType: typeof(string));
```

[OAG0024](diagnostics.md#oag0024) reports a declaration that it can't record: a name that isn't a constant, a type that the registrations can't name, such as a private nested type, one that depends on a type parameter, or a name declared as two kinds or types of state. It doesn't see the state that a helper declares for an agent, or that a base class in another assembly declares: register it with `OagentsOptions.AddState`. A silo warns, once, of a piece of state that an agent declares and the registrations don't have as it declares it (log 1008): of ten names of an agent type's at most, and then once that there are more (log 1009), since names that aren't constants can be as many as the agents.

**The schemas.** A silo's services have `IAgentStates`, each agent type's state with its schema, which it generates from the silo's JSON journal's contracts when it's first read, so a silo that journals in another format starts all the same. `OagentsOptions.BuildAgentStates` builds it without a host, from the contracts that the silos register with `UseJsonJournalFormat`, as `BuildEventTypes` builds the event types. A schema describes the state as a JSON document holds it:

| Kind | Its schema |
|---|---|
| A value | as its contract writes it; and null too for a reference type, which the value is until it's set, but not where a type that holds itself holds itself: its references go to a copy of its schema in `$defs` |
| A list, a queue or a log | an array of its items, in order |
| A set | an array of unique items |
| A dictionary | an array of its entries, each an object with its `key` and its `value` |

Its title is the agent type and the state's name, such as `billing invoices.v1`, its `x-oagents-state` the kind, and its id `urn:oagents:schema:` and the digest of its content, as an event type's. So the check compares each part with its own revisions', at a path that names it, such as `$[*].value.Amount`:

```json
{
  "$schema": "https://json-schema.org/draft/2020-12/schema",
  "$id": "urn:oagents:schema:…",
  "title": "billing invoices.v1",
  "x-oagents-state": "dictionary",
  "type": "array",
  "items": {
    "type": "object",
    "properties": {
      "key": { "type": "string" },
      "value": { "type": "object", "properties": { "Amount": { "type": "number" }, "Currency": { "type": "string" } }, "required": ["Amount", "Currency"] }
    },
    "required": ["key", "value"]
  }
}
```

**The check.** `AgentStateSchemas.Verify`, in Oagents.Testing, checks each piece of state's schema against the revisions that a directory of the source tree records, `{directory}/{agent type}/{state}/{digest}.json`, with each name escaped as a URI's component is, such as `open%20orders` for `open orders`:

```csharp
[Fact]
public void TheAgentsStateKeepsSchemasCompatibleWithItsRecordedRevisions()
{
    // The contracts that the silos' JSON journal writes the agents' state with.
    var states = new OagentsOptions().AddAssembly(typeof(BillingAgent).Assembly).BuildAgentStates(BillingJsonContext.Default);

    AgentStateSchemas.Verify(states, Path.Combine(SourceDirectory, "state-schemas"));
}
```

- The schema must be compatible both ways with every revision recorded, by the rules of [event types' check](event-types.md#the-compatibility-check): this release reads the journals that each revision's release wrote, and, after a rollback, each reads this release's.
- A change that isn't needs a migration: the state keeps its name and its type, as they were, and the agent class migrates it to a new name, with the next `StateVersion`, whose schema is recorded anew. The check says so, with the path of each incompatibility. A state's kind never changes, which the check reports apart.
- A compatible change is a new revision, recorded with `OAGENTS_RECORD_SCHEMAS=1`, never in CI; a recorded revision must match its digest; and names of an agent type's that differ only in case are reported, since their revisions would share a folder where file names ignore case.
- A recorded revision of a piece of state that no agent class declares any more is reported: a release that doesn't declare it removes it from the journals that hold it, unmigrated, so keep declaring it, with the migration from it, while journals may hold it ([how long](#migrating-an-agents-state)), and then delete its folder.
- What schemas can't show, the check can't see, as for event types; and Orleans' binary format reads members by their `[Id]`s, which schemas don't show either: its rules, above, still hold.

A silo's `IAgentStates` has the same schemas as `BuildAgentStates` with the contracts that the silo registers, unless the silo changes the journal's serializer options, such as its naming policy, or a piece of state holds a type that only Orleans' own contracts have, which the silo's journal has, and `BuildAgentStates` doesn't: then check the silo's, from a test cluster's silo's services.

**Oagents' own state.** Oagents records the schemas of the state that it journals for itself in `tests/Oagents.Runtime.Tests/Journals/Schemas/Oagents`: every agent's, under `oagents.agent`, its sent events and their deliveries, its ordered streams' sequences, streams, held and missed events, its state version, and its schedules and their wake-ups; and the subscription registry's, its epoch, version and subscriptions. It changes them only compatibly, which the check enforces, and the warehouse's are in `Journals/Schemas/Warehouse`. An agent's ephemeral outbox journals nothing. What Orleans journals for itself, such as inboxes, outboxes and Durable Jobs shards, evolves with Orleans, and the recorded journals cover it.

## Upgrading Orleans

The pinned nightly build is upgraded in a pull request of its own ([conventions](03-implementation-plan.md)). The recordings check that the new build recovers the journals that the old one wrote, with their pending work; if the new build writes another shape, the pull request records it.

## Not yet

- Other journal stores: the tests' store keeps journals as Orleans' volatile store does. Providers such as Redis and Azure Storage keep the same bytes, with metadata of their own.
- Migrating every agent of a type, such as before a release that drops an old state's declaration; and placement that keeps a rollout's migrated agents on the new release's silos (P5-09).

An application checks that its own releases recover each other's journals the same way, with the test kit's [journal sets](testing.md#journals-to-recover).
