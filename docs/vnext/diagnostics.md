# Oagents diagnostics

> **Status:** v0.1 · **Date:** 2026-12-04 · the source generator's diagnostics (P1-03, part 1); the analyzers' follow (P1-03, part 2)
> **Companions:** [`02-design-plan.md`](02-design-plan.md) §4.4 (registrations from attributes) · [`03-implementation-plan.md`](03-implementation-plan.md) (P1-03)

Oagents' source generator ships in the `Oagents.Runtime` package. It registers the event types and subscriptions that an assembly declares with attributes:

- the payload types with `[EventType]` that the assembly declares, and those its agents handle from other assemblies, each with its JSON contract;
- its agents' `[Subscribe]`s.

Every assembly that references the runtime has registrations, even with nothing to register. Silos and clients add them for every assembly whose agents Orleans finds, and `OagentsOptions.AddAssembly` adds another assembly's. An assembly with agents but no registrations was built without the generator, so the runtime refuses it when it starts: its attributes would otherwise be lost.

When the generator can't register something, it reports where that thing is declared, with one of the diagnostics below. They're ordinary compiler diagnostics: `#pragma warning disable`, `.editorconfig` and `NoWarn` configure them. Each section is its diagnostic's help link.

| Id | Title | Severity |
|---|---|---|
| [OAG0001](#oag0001) | Subscription on neither an agent class nor one of its handlers | Error |
| [OAG0002](#oag0002) | Subscription that doesn't name its events | Error |
| [OAG0003](#oag0003) | Event type on a type that can't be a payload | Error |
| [OAG0004](#oag0004) | Event type name of more than one payload type | Error |
| [OAG0005](#oag0005) | Agent type of more than one agent class | Error |
| [OAG0006](#oag0006) | Event type without a JSON contract | Warning |
| [OAG0007](#oag0007) | Event type with more than one JSON contract | Warning |

## OAG0001

**Subscription on neither an agent class nor one of its handlers** (error)

`[Subscribe]` subscribes an agent type, so it goes in one of two places:

- an agent class: a class that derives from `Agent`, isn't abstract, and has `[Agent]`;
- one of that class's handlers: an implementation of `IHandle<TEvent>.HandleAsync`.

Anywhere else, it subscribes nothing.

```csharp
public sealed class Notifier
{
    [Subscribe] // OAG0001: Notifier isn't an agent class
    public ValueTask HandleAsync(OrderPlaced order, EventContext context) => default;
}
```

**Fix:** put it on the agent class or on its handler. A class that derives from `Agent` needs `[Agent]` to be one.

## OAG0002

**Subscription that doesn't name its events** (error)

On an agent class, `[Subscribe]` takes an event type, or with `Prefix = true` a prefix. On a handler, it subscribes to the event type that the payload's `[EventType]` names, so it takes neither. This diagnostic reports a `[Subscribe]` that leaves its events unnamed, or names them twice:

- an agent class's `[Subscribe]` without an event type;
- a handler's `[Subscribe]` with an event type or a prefix;
- a handler's `[Subscribe]` whose payload has no `[EventType]`;
- a handler's `[Subscribe]` that takes the envelope, `AgentEvent`, which carries any event;
- a prefix subscription with a `Key`: it routes each event to the agent whose key is the event's subject, so it takes no `Key`.

```csharp
[Agent("billing")]
[Subscribe] // OAG0002: which events?
public sealed class BillingAgent(AgentContext context) : Agent(context), IHandle<AgentEvent>
{
    public ValueTask HandleAsync(AgentEvent @event, EventContext context) => default;
}
```

**Fix:** on the class, name the event type (`[Subscribe("com.contoso.orders.placed.v1")]`) or the prefix (`[Subscribe("com.contoso.orders.", Prefix = true)]`). On a handler, name its payload's event type with `[EventType]`.

## OAG0003

**Event type on a type that can't be a payload** (error)

A payload is read from JSON into its type. So the type that `[EventType]` names must be:

- concrete, neither abstract nor static;
- not generic, and not nested in a generic type;
- reachable from the assembly's registrations, so not nested as private or protected.

```csharp
[EventType("com.contoso.orders.changed.v1")] // OAG0003: it's abstract
public abstract record OrderChanged(string OrderId);
```

**Fix:** put `[EventType]` on each concrete payload type, with an event type of its own.

## OAG0004

**Event type name of more than one payload type** (error)

An event type has one payload type, which the runtime reads its events into. So two payload types can't share an event type name. The generator registers neither of them, and reports both.

```csharp
[EventType("com.contoso.orders.placed.v1")]
public sealed record OrderPlaced(string OrderId);

[EventType("com.contoso.orders.placed.v1")] // OAG0004, here and on OrderPlaced
public sealed record PlacedOrder(string OrderId, decimal Total);
```

**Fix:** keep one of them, or name the other's event type: a breaking change gets the next major version (`.v2`), [ADR-0020](adr/0020-event-type-names.md).

## OAG0005

**Agent type of more than one agent class** (error)

Orleans hosts each code-defined agent type on a grain type of its own, so an agent type has one class. The generator reports each class that shares one.

```csharp
[Agent("billing")]
public sealed class BillingAgent(AgentContext context) : Agent(context);

[Agent("billing")] // OAG0005, here and on BillingAgent
public sealed class InvoicingAgent(AgentContext context) : Agent(context);
```

**Fix:** give each class an agent type of its own.

## OAG0006

**Event type without a JSON contract** (warning)

The generator registers a payload type with the JSON contract of the `JsonSerializerContext` that lists it with `[JsonSerializable]`. It takes that context from the payload's own assembly, so that every assembly that registers the payload, in every process, gives it the same contract. The registering assembly must be able to use the context: it must be public, or internal to an assembly that grants it access. When `[EventType]` names a context with `JsonContext`, only that one counts, and it must list the payload.

When no such context lists the payload, the generator doesn't register the event type, and the runtime can't send, publish or dispatch its events. A context of the registering assembly doesn't count for a payload of another, since another assembly could give the same payload a different contract.

```csharp
[EventType("com.contoso.orders.placed.v1")] // OAG0006: no JSON context lists OrderPlaced
public sealed record OrderPlaced(string OrderId);
```

**Fix:** list the payload in a `JsonSerializerContext` of its own assembly, public if other assemblies handle it:

```csharp
[JsonSerializable(typeof(OrderPlaced))]
public sealed partial class OrdersJsonContext : JsonSerializerContext;
```

If you can't change the payload's assembly, register the event type in code, with `OagentsOptions.AddEventType`, in every process alike, and suppress the warning where it's reported.

## OAG0007

**Event type with more than one JSON contract** (warning)

Two contexts of a payload's assembly that list it can give it different contracts, such as different naming policies. The generator can't choose between them, so it doesn't register the event type.

**Fix:** name the context with the payload's contract, or list the payload in one context only:

```csharp
[EventType("com.contoso.orders.placed.v1", JsonContext = typeof(EventsJsonContext))]
public sealed record OrderPlaced(string OrderId);
```

If you can't change the payload's assembly, register the event type in code, with `OagentsOptions.AddEventType`, in every process alike, and suppress the warning where it's reported. A contract registered in code comes before the generator's.
