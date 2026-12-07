# Event types and their schemas

> **Status:** v0.6 · **Date:** 2026-12-07 · the event-type registry, schemas and their ids, and the schema compatibility check (P1-04, part 1); v0.2 adds upcasters, request types' response schemas, and schema generator versions (P1-04, part 2); v0.3 points to the journals that each release recovers (P1-04, part 3); v0.4 points to state migrations (P1-04, part 4); v0.5 points to the schemas of agents' state, which the same check checks (P1-04, part 5); v0.6 adds Oagents' own event type for schedules' occurrences (P1-09, part 1)
> **Companions:** [`02-design-plan.md`](02-design-plan.md) §4.2 (the event envelope) and §4.5 (state and journaling) · [ADR-0005](adr/0005-json-schema-first.md) (JSON Schema-first payloads) · [ADR-0020](adr/0020-event-type-names.md) (event type names) · [`testing.md`](testing.md) · [`03-implementation-plan.md`](03-implementation-plan.md) (P1-04)

Every event has a type, such as `com.contoso.orders.placed.v1`, which names what happened and, through the event-type registry, the JSON Schema of its data. Agents in other languages, declarative agents and models read events by those schemas, and each event says which schema its data follows, in its `dataschema`. A change to a payload is either compatible, so the type stays, or a new type, the next major version: a test checks which, against every revision of the schema recorded before.

## Names

An event type name has three parts ([ADR-0020](adr/0020-event-type-names.md)): the reverse-DNS name of the organization that defines the event, a dot-separated name ending in a past-tense verb, and the major version, as in `com.contoso.marketing.article.drafted.v1`. Oagents' own events start with `io.oagents.`. The registry refuses other names, and the analyzers report them where code writes them ([OAG0008](diagnostics.md#oag0008)).

## Registering an event type

A payload is a record whose `[EventType]` names its type, with a JSON contract: a source-generated JSON context that lists it.

```csharp
[EventType("com.contoso.orders.placed.v1")]
public sealed record OrderPlaced(string OrderId, decimal Total, string? Note = null);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(OrderPlaced))]
public sealed partial class OrdersJsonContext : JsonSerializerContext;
```

The source generator registers it in the assembly that declares it, and in those whose agents handle it (P1-03): silos and clients add the registrations of their agents' assemblies, and `OagentsOptions.AddAssembly` another's. `OagentsOptions.AddEventType` registers one in code. Every process reads and writes an event type's events with the same contract.

Oagents' own events are registered the same way: `ScheduleTriggered`, `io.oagents.schedule.triggered.v1`, which the runtime sends an agent as one of its schedules triggers ([schedules](schedules.md#the-event)), has its contract in the runtime's `OagentsEventsJsonContext`, and the generator registers it in an assembly whose agents handle it. So an application's event types include it if its agents have schedules, and its schema test records its revisions as it records any other's; Oagents keeps it compatible, and records its revisions in its own tests.

## The registry

`IEventTypes`, in every silo's and client's services, is the registry of the event types that the process registered: for each, its name, payload type and JSON contract, its JSON Schema and the schema's id, and whether it's a request type, which agents ask rather than publish.

```csharp
var eventTypes = services.GetRequiredService<IEventTypes>();
if (eventTypes.TryGet("com.contoso.orders.placed.v1", out var orderPlaced))
{
    Console.WriteLine($"{orderPlaced.SchemaId}: {orderPlaced.Schema}");
}
```

`OagentsOptions.BuildEventTypes` builds the same registry without a host, for tools and tests, from the event types that the options register: add the assemblies whose registrations to include, as a silo adds its agents' assemblies.

```csharp
var eventTypes = new OagentsOptions().AddAssembly(typeof(BillingAgent).Assembly).BuildEventTypes();
```

## Schemas

Each event type's schema is generated from its payload's JSON contract, with `JsonSchemaExporter`, so it describes the JSON that the contract reads and writes: its property names, number handling, nullability and converters, which only the contract knows. Oagents adds what the exporter leaves out of what the contract writes: that an object can hold properties it doesn't declare, that a property left out when it's null or its default isn't required, and each number type's range. It's a JSON Schema 2020-12 document, whose `$id` is the schema's id and whose `title` is the event type:

```json
{
  "$schema": "https://json-schema.org/draft/2020-12/schema",
  "$id": "urn:oagents:schema:de1a4ff99dc31a15",
  "title": "com.contoso.orders.placed.v1",
  "type": "object",
  "properties": {
    "orderId": { "type": "string" },
    "total": {
      "type": ["string", "number"],
      "pattern": "^-?(?:0|[1-9]\\d*)(?:\\.\\d+)?$",
      "minimum": -7.922816251426434E+28,
      "maximum": 7.922816251426434E+28
    },
    "note": { "type": ["string", "null"], "default": null }
  },
  "required": ["orderId", "total"]
}
```

What the exporter writes for a contract:

| In the contract | In the schema |
|---|---|
| A constructor parameter without a default value, a `required` member, `[JsonRequired]` | The property is in `required`, unless the contract leaves it out when it's null or its default, by its own `[JsonIgnore]` or the options' default; a `required` member stays |
| A constructor parameter with a default value, a property outside the constructor | An optional property; a constructor parameter's default is its `default` |
| A nullable type | `"null"` among its `type`s |
| A number type | `integer` or `number`, with the type's range as `minimum` and `maximum`, except a `double`'s; a bound beyond 2^53 is the double it rounds to, as I-JSON needs |
| A number that the contract reads from a string too, or writes as one (`JsonNumberHandling`; web defaults read them) | `["string", "integer"]` or `["string", "number"]`, and the string's `pattern` |
| An enum with `JsonStringEnumConverter` | `enum`, the names as the contract writes them; a `[Flags]` enum, a `string`; without the converter, an `integer` with its underlying type's range |
| `Guid`, `DateTimeOffset`, `DateTime`, `Uri` | A string with its `format`: `uuid`, `date-time`, `uri` |
| `byte[]` | A string with `contentEncoding`: `base64` |
| A list or an array; a dictionary | `items`; `additionalProperties`, its values' schema |
| A dictionary of any values (`object`, `JsonElement`), a `JsonObject`, `[JsonExtensionData]` | `additionalProperties: true` |
| `[JsonPolymorphic]` with `[JsonDerivedType]`s | `anyOf`, a form for each derived type, with its discriminator as a `const` |
| A type that contains itself | A `$ref` to where the type first appears |
| `[JsonUnmappedMemberHandling(Disallow)]` | `additionalProperties: false` |
| `JsonElement`, or a custom converter | `true`: any value |

A contract that no schema describes, such as one that preserves references (`ReferenceHandler.Preserve`), is refused where the registry is built, since every event type has a schema ([ADR-0005](adr/0005-json-schema-first.md)): by `OagentsOptions.BuildEventTypes`, so the [compatibility check](#the-compatibility-check) fails on it, and in a silo or client when it first needs the registry, as its first agent activates or it first publishes, with the other checks of its configuration.

## Schema ids and `dataschema`

A schema's id is `urn:oagents:schema:` and the first 16 hexadecimal digits (lowercase) of the SHA-256 of the schema document's canonical form, [RFC 8785](https://www.rfc-editor.org/rfc/rfc8785), without its `$id`. The id names the schema's content, its `title` included: every process computes the same id for the same schema, a tool in any language computes it with an RFC 8785 implementation, and a recorded schema shows if it was edited. Any change to a payload's contract that changes its schema, even a compatible one, changes its id.

Every event that the runtime creates from a payload, as an agent publishes, sends, schedules or asks, and as a client does, carries its schema's id as its `dataschema`, the CloudEvents attribute for it. An event passed in its envelope keeps the `dataschema` it has. So a reader of the journal tap or a stream topic, in any language, finds the schema of each event's data, even of an event written with an older revision. The id costs 53 bytes in an event's protobuf, and 72 in the JSON journal, which stores events as base64: 7.5 % more for an event with 256 bytes of text and a trace, a correlation and a cause.

## Evolving an event type

A change keeps the event type if it's compatible both ways: the new readers read the events written before the change, and the readers of before read the new events. Both happen during a rollout, when old and new versions of the agents run side by side, and for as long as events written before it wait in inboxes, streams, the journal tap and dead letters.

| Compatible: keep the type | Breaking: the next major version |
|---|---|
| Add an optional property: a constructor parameter with a default value, or a property outside the constructor | Add a required property, or make an optional one required |
| Remove an optional property | Remove a required property, or make a required one optional |
| Change only descriptions and defaults | Change a property's type, even to a wider one: `int` to `long` or `double`, `T` to `T?`, `string` to `Guid` |
| | Rename a required property, as a different naming policy does |
| | Add or remove an enum value, or a derived type |
| | Refuse unknown properties, then add one |
| | Start or stop writing numbers as strings, or reading them from strings |
| | Leave a required property out when it's null or its default |

Some changes the schemas can't show, so the check below can't see them:

- **Renaming an optional property** looks like removing one optional property and adding another, both compatible: readers of each revision then read the other's events without its value, silently. Rename it in a new major version, or keep both names for a while.
- **A dictionary's key type**, the **values of an enum** written as a number or with `[Flags]`, and a number's **precision**, as from `decimal` to `double`, aren't in the schema.
- **A `required` member that its own `[JsonIgnore]` leaves out** when it's null or its default: the schema keeps it required, since its readers need it, and they can't read such events.
- **What a property means**, such as its unit.

A payload with `[JsonExtensionData]` keeps the properties it doesn't declare, so its events can hold any value under any name: adding or removing a property that takes less than any value (`JsonElement`, `object`) breaks the readers of the other revision.

A breaking change is a new event type, the next major version, such as `com.contoso.orders.placed.v2`, with a payload of its own, published alongside the old one while the old one's events remain ([ADR-0020](adr/0020-event-type-names.md)). Keep the old one registered until none of its events can remain: an upcaster does, for the agents that handle the new one.

An agent's state evolves by the same rules, and changes incompatibly under a new name, which the agent migrates to as it activates: [migrating an agent's state](journals.md#migrating-an-agents-state).

## Upcasters

During a transition, both versions' events exist: producers move to the new version one at a time, and the old version's events wait in inboxes, streams and dead letters. An agent that handles only the new version takes the old one's events through an upcaster: the new version's payload implements `IUpcastFrom<TPrevious, TSelf>`, a pure function that makes the earlier version's payload into its own.

```csharp
[EventType("com.contoso.orders.placed.v1")]
public sealed record OrderPlacedV1(string OrderId, decimal Total);

[EventType("com.contoso.orders.placed.v2")]
public sealed record OrderPlaced(string OrderId, decimal Total, string Currency) : IUpcastFrom<OrderPlacedV1, OrderPlaced>
{
    public static OrderPlaced Upcast(OrderPlacedV1 previous) => new(previous.OrderId, previous.Total, "EUR");
}

[Agent("billing")]
[Subscribe("com.contoso.orders.placed.v1")]   // the earlier version's events, while producers still publish them instead of v2's
public sealed class BillingAgent(AgentContext context) : Agent(context), IHandle<OrderPlaced>
{
    [Subscribe]
    public ValueTask HandleAsync(OrderPlaced order, EventContext context) { /* … */ }
}
```

- **Registration:** the source generator registers the upcaster, and the earlier version's event type, with its contract from its own assembly, in the assemblies of the agents that handle the next version, down the chain to the first version: so the versions can live in a contracts assembly without the generator. `OagentsOptions.AddUpcaster<TPrevious, TNext>(upcast)` registers one in code, where both payload types need event type names.
- **Dispatch:** an agent handles an event with its own version's handler, if it has one. Otherwise the runtime reads the payload with its version's contract and upcasts it up the chain, to the first version that the agent handles, whose handler gets it, with that handler's retry policy; and otherwise an `IHandle<AgentEvent>` handler gets the envelope. `EventContext.Event` stays as it was published: the earlier version's type, data and `dataschema`.
- **Chains:** each version upcasts from the one before it, and to one other at most, so versions make a chain that ends. The generator reports an earlier version without an event type name ([OAG0021](diagnostics.md#oag0021)) and upcasts that don't make a chain ([OAG0022](diagnostics.md#oag0022)), and the runtime refuses them where it builds the registry. Request types aren't upcast: an asker reads the response of the request type it asks.
- **Failures:** an upcaster is a pure function, so one that throws always will: the event is dead-lettered at once, as an `unreadable` payload is. Redrive it once a fix is deployed.
- **Subscriptions don't follow upcasters:** an agent receives an earlier version's events where it subscribes to them, or where they're sent to it, so it chooses which versions reach it. Subscribed to both, as the example is, it takes each fact in whichever version its producer published. Producers that publish each fact in both versions would reach it twice, so their consumers subscribe to one version. The analyzer counts a subscription to an earlier version as one that the agent can handle ([OAG0015](diagnostics.md#oag0015)).
- **Metrics:** `oagents.events.upcast` counts the events that agents handled as a later version, by agent type, event type and `oagents.event.upcast_to`: while an event type has some, its events remain.

A transition, consumers first, with producers that publish each fact in one version:

1. Add the next version's payload, with its upcaster, and handle it instead of the earlier version, subscribed to both: the agents take the earlier version's events, upcast, while producers publish them.
2. Move the producers to the next version.
3. Once `oagents.events.upcast` shows none of the earlier version's events, and none can remain, as in dead letters or a stream's retention, drop the subscription to it, then its payload and the upcaster, and delete its recorded schemas.

Producers that publish each fact in both versions for a while, as ADR-0020 also allows, need consumers that subscribe to one version only, or each fact reaches them twice: upcasters then take the earlier version's events that already wait for them, as in inboxes and dead letters.

## Request types' responses

A request type, which agents ask rather than publish ([P1-08](02-design-plan.md#46-direct-calls)), has a schema for its response too, generated from the response's contract as an event type's is: `EventTypeInfo.Response` has the response's type, contract, schema and schema id. Its `title` is the request type and `response`, such as `com.contoso.marketing.campaign-view.requested.v1 response`, so two request types with one response type have two schemas. A response of a reference type can be null, which a request's handler can answer, so its schema takes null too.

Answers travel in no envelope, so no `dataschema` names their schemas: they're for askers in other languages, and for the compatibility check, which checks them both ways too, since askers and answerers of different revisions meet during a rollout.

## The compatibility check

`EventTypeSchemas.Verify`, in `Oagents.Testing`, checks each event type's schema against the revisions recorded in a directory of the source tree, and fails the test that calls it when a change is breaking, or when a revision isn't recorded yet:

```csharp
[Fact]
public void TheEventTypesSchemasAreCompatibleWithTheirRecordedRevisions() =>
    EventTypeSchemas.Verify(
        new OagentsOptions().AddAssembly(typeof(BillingAgent).Assembly).BuildEventTypes(),
        Path.Combine(SourceFolder(), "schemas"));
```

The directory has a folder for each event type, with a file for each revision of its schema, named after its id's digest, so a reader finds the schema of an event by its `type` and `dataschema`:

```text
schemas/
  com.contoso.orders.placed.v1/
    de1a4ff99dc31a15.json
    c2a9e60b5f41d873.json
```

- **Both ways, against every revision:** the current schema must be compatible both ways with each recorded revision, not only the latest, since events of each can remain. A change that isn't is never recorded: the test lists each incompatibility, where it is in the events and which readers it breaks, and names the next major version.
- **New revisions:** a new event type, or a compatible change, makes a revision that isn't recorded yet, which fails the test until it's recorded. Run the test with the environment variable `OAGENTS_RECORD_SCHEMAS=1` to record it, and commit the file: events carry its id. CI only checks.
- **Recorded revisions are history:** each must match its digest, its id and its event type, so one can't be edited unseen; reformatting it changes nothing. Delete a revision once none of its events can remain anywhere, which lets the schema leave it behind.
- **Unregistered event types:** a recorded event type that the application no longer registers fails the test, since its events that remain can't be read. Delete its folder once none can remain.
- **Responses:** a request type's response has its revisions in its folder's `response` folder, checked alike. An event type that has recorded responses, but isn't a request type any more, fails the test: askers that run an earlier version wait for answers that no agent gives.

Tests run in their output folder, and CI's builds name source files by paths of their own (`/_/`), so a test finds the source tree by looking above its output folder, as the [marketing sample's](../../samples/marketing/tests/Marketing.AcceptanceTests/SchemaTests.cs) does for `samples/marketing/schemas`.

The check reads each schema both as what its writers write and as what its readers take, which the schemas say: a required property is one that writers always write and readers need; and an object holds only the properties it declares, unless its `additionalProperties` says otherwise, and readers ignore others unless they refuse unknown properties. A number that the contract reads from a string too may be written as one too, as `JsonNumberHandling.WriteAsString` does, since a schema can't tell; but an integer's strings are a decimal's and any number's, so with web defaults, `int` to `double` breaks only old readers. The check knows the keywords that the exporter writes, the bounds of lengths, sizes and ranges, and local `$ref`s; any other keyword that differs between two revisions counts as breaking, since it can't tell, and annotations, such as `description` and `default`, don't count.

The same check checks the schemas of agents' state against theirs, with `AgentStateSchemas.Verify`: a change that breaks it needs a migration, rather than a new event type ([the schemas of agents' state](journals.md#the-schemas-of-agents-state)).

**Generator versions.** What Oagents generates for a contract is part of its schemas' history, since the revisions were recorded with it, so each revision follows the rules of the generator version that wrote it. The first version's documents carry no mark; a later version's carry `x-oagents-generator` with its version, which their ids digest. A release that changes what the generator writes takes the next version, and keeps writing each earlier version's documents of the current contract, to compare each recorded revision with its own version's: what the later generator adds, such as a constraint that it newly describes, doesn't count as a change of the payloads. A revision that a later generator wrote than the test's `Oagents.Testing` has fails the check, which can't compare it, and blocks recording.

## Journals name no types

A journal is an agent's state, which it recovers from, so a type's name in it would tie recovery to the type's name. The JSON journal writes no type names, and Orleans' binary format writes types by their aliases: every type and interface that Orleans writes for Oagents has an `[Alias]`, and every grain class names its grain type. A test checks both, and that journals in either format name no type that Orleans serializes for Oagents or the application. Errors that a journal keeps as text, such as why a delivery failed, can name anything: recovery reads no type by them. Durable entry points will live on Oagents' own interfaces (spike S1), with the turn engine (P2-03). That each release recovers the journals that earlier ones wrote, with their pending work, other tests check: [journals that each release recovers](journals.md).

## Not yet

- Event types defined by a JSON Schema alone, for declarative agents (P4-01), and descriptions in schemas.
- Publishing the schemas, such as in AsyncAPI documents (P6-07).
