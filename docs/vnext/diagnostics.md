# Oagents diagnostics

> **Status:** v0.7 · **Date:** 2026-12-07 · v0.1 documented the source generator's diagnostics (P1-03, part 1); v0.2 adds the analyzers' (P1-03, part 2); v0.3 adds those of request types and `[Interleave]` (P1-08, part 1); v0.4 adds those of upcasters (P1-04, part 2); v0.5 adds a state migration that never runs (P1-04, part 4); v0.6 adds state that the generator can't record (P1-04, part 5); v0.7 adds those of the schedules that agent classes declare (P1-09, part 2)
> **Companions:** [`02-design-plan.md`](02-design-plan.md) §4.4 (registrations from attributes), §4.6 (asks), §4.7 (schedules) · [`event-types.md`](event-types.md#upcasters) (upcasters) · [`journals.md`](journals.md#migrating-an-agents-state) (state migrations, and [the schemas of agents' state](journals.md#the-schemas-of-agents-state)) · [`schedules.md`](schedules.md#declaring-schedules) (declared schedules) · [`03-implementation-plan.md`](03-implementation-plan.md) (P1-03, P1-08, P1-04, P1-09)

Oagents' source generator and analyzers ship in the `Oagents.Runtime` package. The generator registers the event types, request types, upcasters, subscriptions and schedules that an assembly declares with attributes, and its agents' state:

- the payload types with `[EventType]` that the assembly declares, and those its agents handle or answer from other assemblies, each with its JSON contract;
- the request types that its agents answer, `IHandleRequest<TRequest, TResponse>`, each with its response's JSON contract, and those they answer while they handle an event, whose handlers have `[Interleave]`;
- the upcasters that lead to the payloads its agents handle, which implement `IUpcastFrom<TPrevious, TSelf>`, down the chain to the first version, with each earlier version's event type;
- its agents' `[Subscribe]`s;
- its agent classes' `[Schedule]`s, the schedules that every agent of the class keeps ([declaring schedules](schedules.md#declaring-schedules));
- the state that its agent classes declare with `AgentState`, in their own members and their base classes' in the assembly, by constant names, whose JSON Schemas a test checks ([the schemas of agents' state](journals.md#the-schemas-of-agents-state)).

Every assembly that references the runtime has registrations, even with nothing to register. Silos and clients add them for every assembly whose agents Orleans finds, and `OagentsOptions.AddAssembly` adds another assembly's. An assembly with agents but no registrations was built without the generator, so the runtime refuses it when it starts: its attributes would otherwise be lost.

When the generator can't register something, it reports where that thing is declared (OAG0001–OAG0007, OAG0017, OAG0018, OAG0020–OAG0022, OAG0024–OAG0026). The analyzers report, where code writes them, what the runtime would refuse when it runs, or wouldn't see:

- names that code writes as constants, in Oagents' attributes and as the arguments of its APIs: event type names, prefixes and agent types that break their conventions (OAG0008–OAG0010), event types defined with a name that doesn't say what happened (OAG0011), and schedules' names and cron expressions that the runtime refuses (OAG0027, OAG0028);
- agent classes: without their agent type, or with one where no agent can be (OAG0012, OAG0013); with methods that look like handlers, but handle nothing (OAG0014); with subscriptions to events that they can't handle (OAG0015); with durable state that the runtime doesn't see (OAG0016); with `[Interleave]`s that interleave nothing (OAG0019); with a state migration that never runs (OAG0023); and with schedules whose occurrences they don't handle (OAG0029).

Oagents' APIs name the parameters that take names `eventType`, `prefix`, `agentType` and `cron`, and a schedule's `name` where `AgentSchedules.Set` and `OagentsOptions.AddSchedule` take it, which is how the analyzers find them. They don't check the candidates of predicates, which return a `bool` for any string, such as `EventTypeName.IsValid` and `IDeclarativeAgentTypes.Contains`.

They're ordinary compiler diagnostics: `#pragma warning disable`, `.editorconfig` and `NoWarn` configure them. Each section is its diagnostic's help link.

| Id | Title | Severity |
|---|---|---|
| [OAG0001](#oag0001) | Subscription on neither an agent class nor one of its handlers | Error |
| [OAG0002](#oag0002) | Subscription that doesn't name its events | Error |
| [OAG0003](#oag0003) | Event type on a type that can't be a payload | Error |
| [OAG0004](#oag0004) | Event type name of more than one payload type | Error |
| [OAG0005](#oag0005) | Agent type of more than one agent class | Error |
| [OAG0006](#oag0006) | Event type without a JSON contract | Warning |
| [OAG0007](#oag0007) | Event type with more than one JSON contract | Warning |
| [OAG0008](#oag0008) | Event type name that breaks the naming convention | Error |
| [OAG0009](#oag0009) | Event type prefix that isn't whole segments | Error |
| [OAG0010](#oag0010) | Agent type that isn't a DNS subdomain | Error |
| [OAG0011](#oag0011) | Event type name that doesn't end in a past-tense verb | Info |
| [OAG0012](#oag0012) | Agent class without [Agent] | Error |
| [OAG0013](#oag0013) | [Agent] on a class that can't be an agent | Error |
| [OAG0014](#oag0014) | Method that looks like a handler, but handles no events | Warning |
| [OAG0015](#oag0015) | Subscription to events that the agent can't handle | Warning |
| [OAG0016](#oag0016) | Agent that takes durable state from its services | Warning |
| [OAG0017](#oag0017) | Request type without a JSON contract for its response | Warning |
| [OAG0018](#oag0018) | Request type with more than one JSON contract for its response | Warning |
| [OAG0019](#oag0019) | [Interleave] that interleaves no requests | Warning |
| [OAG0020](#oag0020) | Request type answered with more than one response type | Error |
| [OAG0021](#oag0021) | Upcast from a payload type without an event type name | Error |
| [OAG0022](#oag0022) | Upcasts that don't make a chain of versions | Error |
| [OAG0023](#oag0023) | State migration that never runs | Warning |
| [OAG0024](#oag0024) | State that the source generator can't record | Warning |
| [OAG0025](#oag0025) | Schedule on a class that isn't an agent class | Error |
| [OAG0026](#oag0026) | Schedule name declared more than once | Error |
| [OAG0027](#oag0027) | Schedule name that the runtime refuses | Error |
| [OAG0028](#oag0028) | Cron expression that isn't one | Error |
| [OAG0029](#oag0029) | Agent class that declares schedules whose occurrences it doesn't handle | Error |

## OAG0001

**Subscription on neither an agent class nor one of its handlers** (error)

`[Subscribe]` subscribes an agent type, so it goes in one of two places:

- an agent class: a class that derives from `Agent`, isn't abstract, and has `[Agent]`;
- one of that class's handlers: an implementation of `IHandle<TEvent>.HandleAsync`, or an override of one.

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

## OAG0008

**Event type name that breaks the naming convention** (error)

An event type name is the reverse-DNS name of the organization that defines the event, a dot-separated name ending in a past-tense verb, and the major version ([ADR-0020](adr/0020-event-type-names.md)): at least three segments of lowercase letters and digits, with hyphens inside a segment, then `.v` and a major version from 1, in at most 255 characters. The runtime refuses any other name, when it starts or where code passes it, so the analyzer reports one where code writes it as a constant:

- in `[EventType]`, and in an agent class's `[Subscribe]`;
- as the argument of an Oagents API's `eventType` parameter, such as `OagentsOptions.Subscribe` or `Subscription.ForType`, and of `TopicId`'s `type`; for `IAgentClient.WatchAsync`, which takes a prefix too, one that doesn't end with a dot.

It doesn't check the type of an `AgentEvent`, which can be any CloudEvents type.

```csharp
[EventType("OrderPlaced")] // OAG0008
public sealed record OrderPlaced(string OrderId);
```

**Fix:** name the event type by the convention: `com.contoso.orders.placed.v1`.

## OAG0009

**Event type prefix that isn't whole segments** (error)

A prefix subscription subscribes to the event types whose names start with its prefix: whole, dot-separated segments of them, ending with a dot, such as `com.contoso.orders.`. A prefix that ends inside a segment, such as `com.contoso.ord`, would also match other names, such as `com.contoso.ordinals.counted.v1`, so the runtime refuses it. The analyzer reports one in a `[Subscribe]` with `Prefix = true`, as the argument of an Oagents API's `prefix` parameter, such as `Subscription.ForPrefix`'s, as the event type of a `Subscription` whose kind is `SubscriptionKind.Prefix`, and as the argument of `IAgentClient.WatchAsync` that ends with a dot.

```csharp
[Agent("audit")]
[Subscribe("com.contoso.orders", Prefix = true)] // OAG0009: it doesn't end with a dot
public sealed class AuditAgent(AgentContext context) : Agent(context), IHandle<AgentEvent>
{
    public ValueTask HandleAsync(AgentEvent @event, EventContext context) => default;
}
```

**Fix:** end the prefix with a dot, after a whole segment: `com.contoso.orders.`.

## OAG0010

**Agent type that isn't a DNS subdomain** (error)

An agent type is a DNS subdomain of at most 63 characters, the longest a Kubernetes label's value can be: dot-separated labels of lowercase letters, digits and hyphens, each starting and ending with a letter or a digit, such as `billing` or `marketing.writer`. The runtime refuses any other agent type, so the analyzer reports one in `[Agent]`, as the argument of an Oagents API's `agentType` parameter, such as `OagentsOptions.SetRetryPolicy`'s, and as `AgentId`'s `type`.

```csharp
[Agent("Billing")] // OAG0010: it has an uppercase letter
public sealed class BillingAgent(AgentContext context) : Agent(context);
```

**Fix:** use lowercase letters, digits, hyphens and dots: `billing`.

## OAG0011

**Event type name that doesn't end in a past-tense verb** (info)

An event says what happened, so its name ends in a past-tense verb, before its version: `com.contoso.orders.placed.v1`, rather than `com.contoso.orders.place.v1` or `com.contoso.orders.order.v1` ([ADR-0020](adr/0020-event-type-names.md)). The analyzer checks the names that code defines, in `[EventType]` and `OagentsOptions.AddEventType`, rather than those that refer to an event type. It reports a name whose last word, the end of its last segment before the version after any hyphen, is neither a word of four letters or more that ends in -ed or -en, nor a common irregular past form, such as `sent`, `paid` or `rebuilt`.

It's a heuristic, so it only informs: it can't tell a past tense from a word that ends like one, such as `seed`, and it reports a past form that it doesn't know.

```csharp
[EventType("com.contoso.orders.place.v1")] // OAG0011: 'place' doesn't look like a past-tense verb
public sealed record PlaceOrder(string OrderId);
```

**Fix:** name what happened: `com.contoso.orders.placed.v1`. Where the name is right, suppress the diagnostic, or turn it off:

```ini
[*.cs]
dotnet_diagnostic.OAG0011.severity = none
```

## OAG0012

**Agent class without [Agent]** (error)

The runtime hosts a code-defined agent type on the class that names it with `[Agent]`, so a concrete class that derives from `Agent` without one hosts no agent: no event reaches it, and its subscriptions subscribe nothing (OAG0001). A generic class can't host one either (OAG0013), so the analyzer doesn't report one, which can be the base of agent classes.

```csharp
public sealed class BillingAgent(AgentContext context) : Agent(context); // OAG0012
```

**Fix:** name its agent type, `[Agent("billing")]`, or make it abstract if other agent classes derive from it.

## OAG0013

**[Agent] on a class that can't be an agent** (error)

`[Agent]` names the agent type of the class it's on, which Orleans activates for each agent of the type. So it names no agent on a class that:

- doesn't derive from `Agent`;
- is abstract: `[Agent]` isn't inherited, so each class that derives from it needs its own;
- is generic, or nested in a generic type, since nothing would choose its type arguments.

```csharp
[Agent("billing")] // OAG0013: it's abstract
public abstract class BillingAgent(AgentContext context) : Agent(context);
```

**Fix:** put `[Agent]` on a concrete class that derives from `Agent`, and isn't generic.

## OAG0014

**Method that looks like a handler, but handles no events** (warning)

The runtime calls an agent's handlers through `IHandle<TEvent>`, so a method `HandleAsync(TEvent, EventContext)` of an agent class that doesn't implement the interface for its payload is never called. The analyzer reports one in a concrete agent class. It doesn't report those of an abstract one, which can implement the interface of a class that derives from it.

```csharp
[Agent("billing")]
public sealed class BillingAgent(AgentContext context) : Agent(context), IHandle<OrderPlaced>
{
    public ValueTask HandleAsync(OrderPlaced order, EventContext context) => default;

    public ValueTask HandleAsync(OrderShipped order, EventContext context) => default; // OAG0014: no IHandle<OrderShipped>
}
```

**Fix:** add the interface, `IHandle<OrderShipped>`, or rename the method if it isn't a handler.

## OAG0015

**Subscription to events that the agent can't handle** (warning)

The runtime dispatches an event to the agent's handler of its payload type, or of a class that the payload type derives from, since `IHandle<in TEvent>` is contravariant, or else to its handler of the envelope, `AgentEvent`, which takes any event; an event with none is dead-lettered. When every payload type that an agent handles names its event type with `[EventType]`, and is sealed or a struct, so that no other payload type derives from it, the analyzer knows which events the agent can handle, and reports an agent class's `[Subscribe]` to none of them.

```csharp
[Agent("billing")]
[Subscribe("com.contoso.orders.shipped.v1")] // OAG0015: BillingAgent handles OrderPlaced, not OrderShipped
public sealed class BillingAgent(AgentContext context) : Agent(context), IHandle<OrderPlaced>
{
    public ValueTask HandleAsync(OrderPlaced order, EventContext context) => default;
}
```

It doesn't check the subscriptions of an agent that handles `AgentEvent`, `object`, a payload type without `[EventType]`, or a class that isn't sealed, whose events it can't know; nor a name that isn't one, which OAG0008 and OAG0009 report; nor the subscriptions of a class that isn't an agent class, which subscribe nothing (OAG0001).

**Fix:** handle the events' payload type, or `AgentEvent`; or correct the subscription.

## OAG0016

**Agent that takes durable state from its services** (warning)

An agent keeps its state in `AgentContext.State`, whose changes the runtime commits with the delivery of the event whose handler makes them, and rolls back when the handler throws after making them. It sees no other state: durable state that an agent takes from its services, such as a keyed `IDurableDictionary<TKey, TValue>`, commits on its own, so a change to it stays even when the handler that makes it throws, and is made again when the event is retried. The analyzer reports an agent constructor's parameter of a durable type: one of Orleans' durable collections and values, `IDurableStateManager` or `IPersistentState<T>`, or a type that implements one.

```csharp
[Agent("billing")]
public sealed class BillingAgent(
    AgentContext context,
    [FromKeyedServices("balances")] IDurableDictionary<string, decimal> balances) // OAG0016
    : Agent(context);
```

**Fix:** take the state from the agent's context:

```csharp
[Agent("billing")]
public sealed class BillingAgent(AgentContext context) : Agent(context)
{
    private readonly IDurableDictionary<string, decimal> _balances = context.State.GetOrAddDictionary<string, decimal>("balances");
}
```

## OAG0017

**Request type without a JSON contract for its response** (warning)

The generator registers each request type that an assembly's agents answer with its response's JSON contract: the `JsonSerializerContext` that lists the response with `[JsonSerializable]`, in the response's own assembly, or an array's element's. A response of the framework's, such as `string`, `int` or `IReadOnlyList<CampaignView>`, has no such context, so the generator then takes it from the request's assembly. As for payloads (OAG0006), every assembly that registers the request type, in every process, gives its response the same contract; the registering assembly must be able to use the context.

When neither assembly has such a context, the generator doesn't register the request type, and asking it throws where it's asked: the asker reads the response with the contract.

```csharp
[EventType("com.contoso.campaigns.view.requested.v1")]
public sealed record GetCampaign(string Id);

public sealed record CampaignView(string Id, string Status);

[Agent("campaign-board")]
public sealed class CampaignBoard(AgentContext context) : Agent(context), IHandleRequest<GetCampaign, CampaignView> // OAG0017: no JSON context lists CampaignView
{
    public ValueTask<CampaignView> HandleAsync(GetCampaign request, AgentRequestContext context) => …;
}
```

**Fix:** list the response in a context of its assembly, or of the request's, public if other assemblies answer the request:

```csharp
[JsonSerializable(typeof(GetCampaign))]
[JsonSerializable(typeof(CampaignView))]
public sealed partial class CampaignsJsonContext : JsonSerializerContext;
```

If you can't change those assemblies, register the request type in code, with `OagentsOptions.AddRequestType`, in every process alike, and suppress the warning where it's reported.

## OAG0018

**Request type with more than one JSON contract for its response** (warning)

When more than one context of the assembly that has the response's contract lists the response, the generator takes the one that the request's `[EventType]` names with `JsonContext`, or else the one that lists the request too. A framework's type such as `string` is often listed in more than one context, such as one for an agent's journaled state, so the context of the request is the one that goes with it. When neither picks one context, the generator can't choose, so it doesn't register the request type.

**Fix:** list the response in one context, or name the request's context, and list the response there:

```csharp
[EventType("com.contoso.campaigns.status.requested.v1", JsonContext = typeof(CampaignsJsonContext))]
public sealed record GetStatus(string Id);

[JsonSerializable(typeof(GetStatus))]
[JsonSerializable(typeof(string))]
public sealed partial class CampaignsJsonContext : JsonSerializerContext;
```

If you can't change those assemblies, register the request type in code, with `OagentsOptions.AddRequestType`, in every process alike, and suppress the warning where it's reported. A contract registered in code comes before the generator's.

## OAG0019

**[Interleave] that interleaves no requests** (warning)

`[Interleave]` lets an agent answer a request type while it handles an event, rather than waiting for its turn. The generator registers it by the agent type and the request type's name, with `OagentsOptions.InterleaveRequests`, so it goes on an agent class's implementation of `IHandleRequest<TRequest, TResponse>.HandleAsync`, or an override of one, whose request has `[EventType]`. The analyzer reports it anywhere else, or on the handler of a request without `[EventType]`, whose name the generator can't know.

```csharp
[Agent("campaign-board")]
public sealed class CampaignBoard(AgentContext context) : Agent(context), IHandle<CampaignRequested>
{
    [Interleave] // OAG0019: it handles events, not requests
    public ValueTask HandleAsync(CampaignRequested requested, EventContext context) => …;
}
```

**Fix:** put it on a request handler of the agent class, and name the request type with `[EventType]`; or, for a request type named in code, register the interleaving in code with `OagentsOptions.InterleaveRequests`, and suppress the warning where it's reported.

## OAG0020

**Request type answered with more than one response type** (error)

A request type has one response type, which its askers read: the runtime refuses to start with two. The generator reports each agent class of the assembly that answers the same request type with a different response type, and registers none of them.

```csharp
[Agent("campaign-board")]
public sealed class CampaignBoard(AgentContext context) : Agent(context), IHandleRequest<GetCampaign, CampaignView> // OAG0020
{
    public ValueTask<CampaignView> HandleAsync(GetCampaign request, AgentRequestContext context) => …;
}

[Agent("archive")]
public sealed class Archive(AgentContext context) : Agent(context), IHandleRequest<GetCampaign, string> // OAG0020
{
    public ValueTask<string> HandleAsync(GetCampaign request, AgentRequestContext context) => …;
}
```

**Fix:** answer the request type with one response type, or give one of them a request type of its own.

## OAG0021

**Upcast from a payload type without an event type name** (error)

An upcaster takes the events of an earlier version's event type, so the earlier version's payload names its type with `[EventType]`, as its events did. The generator reports a payload that upcasts from a type without one once, at the first agent class, by name, whose handled versions lead to it, and registers no upcaster for it.

```csharp
public sealed record Draft(string OrderId);

[EventType("com.contoso.orders.drafted.v2")]
public sealed record OrderDrafted(string OrderId) : IUpcastFrom<Draft, OrderDrafted> // OAG0021, at an agent that handles it
{
    public static OrderDrafted Upcast(Draft previous) => new(previous.OrderId);
}
```

**Fix:** give the earlier version the `[EventType]` that its events have, such as `com.contoso.orders.drafted.v1`.

## OAG0022

**Upcasts that don't make a chain of versions** (error)

Each version upcasts from the one before it, so an event of any version goes up one chain to the version that its agent handles: an event type upcasts to one other at most, and a chain ends. The generator reports an earlier version that more than one type upcasts from, and each version whose upcasts come back to it, once, at the first agent class, by name, whose handled versions lead to it, and registers no upcaster from them; the runtime refuses such upcasters registered in code.

```csharp
[EventType("com.contoso.orders.priced.v2")]
public sealed record PricedV2(string OrderId) : IUpcastFrom<PricedV1, PricedV2> { /* … */ }

[EventType("com.contoso.orders.priced.v3")]
public sealed record PricedV3(string OrderId) : IUpcastFrom<PricedV1, PricedV3> { /* … */ } // OAG0022: v1 upcasts to v2 and to v3
```

**Fix:** upcast each version from the one before it only: `PricedV3` from `PricedV2`. An event of the first version then goes up to whichever version its agent handles.

## OAG0023

**State migration that never runs** (warning)

The runtime migrates an agent's state as it activates, from the version that its journal holds to its class's `StateVersion`, by calling `MigrateState` ([state migrations](journals.md#migrating-an-agents-state)). A class that keeps version 0, the default, has no earlier version to migrate from, so its `MigrateState` never runs. The analyzer reports an agent class that overrides `MigrateState`, or inherits an override, without a `StateVersion` of its own or of a base class's.

```csharp
[Agent("billing")]
public sealed class BillingAgent(AgentContext context) : Agent(context), IHandle<OrderPlaced>
{
    private readonly IDurableDictionary<string, Invoice> _invoices = context.State.GetOrAddDictionary<string, Invoice>("invoices.v1");
    private readonly IDurableDictionary<string, decimal> _amounts = context.State.GetOrAddDictionary<string, decimal>("invoices");

    protected override void MigrateState(int version) { /* … */ } // OAG0023: version 0 has nothing to migrate from

    public ValueTask HandleAsync(OrderPlaced order, EventContext context) => default;
}
```

**Fix:** override `StateVersion` with the version that the migration migrates to, such as `protected override int StateVersion => 1;`.

## OAG0024

**State that the source generator can't record** (warning)

The generator records the state that an agent class declares with `AgentState`'s `GetOrAdd` methods, so that a test can check each piece's JSON Schema against its recorded revisions ([the schemas of agents' state](journals.md#the-schemas-of-agents-state)). It reports a declaration, in an agent class or one of its base classes in the assembly, that it can't record, whose schema the check then doesn't cover:

- a name that isn't a constant, which can differ from one agent to the next;
- a type that the registrations, a class of their own in a file of their own, can't name: a private nested type, which the JSON journal's source-generated contracts can't name either, a file's own type, or one that's obsolete as an error (the registrations name other obsolete types, such as an old state's kept to migrate it, and experimental ones without their warnings, which they suppress, as an agent class does where it names them);
- a type that depends on a type parameter, such as a generic helper method's;
- a name declared as two kinds or types of state, which a journal can't hold: neither is recorded.

```csharp
[Agent("orders")]
public sealed class OrdersAgent : Agent
{
    public OrdersAgent(AgentContext context, IOptions<ShardOptions> shard)
        : base(context)
    {
        _lines = context.State.GetOrAddList<Line>($"lines-{shard.Value.Name}"); // OAG0024: its name isn't a constant
    }

    private readonly IDurableList<Line> _lines;
}
```

**Fix:** name the state with a constant, such as a literal, a `const` or `nameof`, since a name identifies the state in the journal for as long as the agent exists; make its type one that the assembly's other files can name, such as an `internal` one, and not obsolete as an error; and declare each name as one kind and type. The generator doesn't see state that a helper class declares for an agent, nor that a base class in another assembly declares, and reports nothing there: register such state with `OagentsOptions.AddState`, and the silos warn of what isn't registered as an agent declares it.

## OAG0025

**Schedule on a class that isn't an agent class** (error)

`[Schedule]` declares a schedule that every agent of a class keeps ([declaring schedules](schedules.md#declaring-schedules)), so it goes on an agent class: a class that derives from `Agent`, isn't abstract, and has `[Agent]`. Anywhere else, it declares nothing, since no agent type has it: a base class's isn't inherited either.

```csharp
public abstract class NewsletterBase(AgentContext context) : Agent(context), IHandle<ScheduleTriggered>
{
    // …
}

[Schedule("digest", "@daily")] // OAG0025: an abstract class names no agent type
public abstract class DailyNewsletterBase(AgentContext context) : NewsletterBase(context);
```

**Fix:** put it on the agent class itself, with `[Agent]`.

## OAG0026

**Schedule name declared more than once** (error)

A name names one schedule in each agent, so an agent type declares each of its schedules' names once. The generator reports every `[Schedule]` of a name that the agent type declares more than once, in one declaration of its class or across several of a partial class, even alike, and registers none of them.

```csharp
[Agent("newsletter")]
[Schedule("digest", "0 9 * * *")]
[Schedule("digest", "0 17 * * *")] // OAG0026: twice a day is two schedules
public sealed class NewsletterAgent(AgentContext context) : Agent(context), IHandle<ScheduleTriggered>
{
    // …
}
```

**Fix:** give each schedule a name of its own, such as `morning-digest` and `evening-digest`, or one expression that occurs at both times, such as `0 9,17 * * *`.

## OAG0027

**Schedule name that the runtime refuses** (error)

A schedule's name is its key in the agent's journal, and its occurrences carry it in UTF-8. So it has 1 to 256 characters, none of them control characters, and no surrogate without its pair, as a name cut short in an emoji has; `AgentSchedules.Set` and `OagentsOptions.AddSchedule` throw for any other. The analyzer reports such a name where code writes it as a constant: in `[Schedule]`, and as the `name` of `AgentSchedules.Set` and `OagentsOptions.AddSchedule`. It doesn't check `AgentSchedules.Cancel`'s, which only returns that the agent has no such schedule.

```csharp
[Agent("newsletter")]
[Schedule("digest\n", "@daily")] // OAG0027: a control character
public sealed class NewsletterAgent(AgentContext context) : Agent(context), IHandle<ScheduleTriggered>
{
    // …
}
```

**Fix:** name the schedule with printable characters, at most 256 of them.

## OAG0028

**Cron expression that isn't one** (error)

The runtime reads a schedule's cron expression with Cronos: five fields, from the minute to the day of the week, or six, with the second first, or a macro ([cron schedules](schedules.md#cron-schedules)). The analyzer reports an expression whose form isn't one's, where code writes it as a constant, in `[Schedule]` and as the `cron` of Oagents' APIs:

- one with another number of fields, such as Quartz's seven, with the year;
- a macro other than `@yearly`, `@annually`, `@monthly`, `@weekly`, `@daily`, `@midnight`, `@hourly`, `@every_minute` and `@every_second`, in any case;
- a field with a character that no field takes: fields have numbers, names such as `MON` and `JAN`, and `*`, `?`, `,`, `-`, `/`, `#`, `L`, `W` and `H`.

It checks the form only, so it never refuses what the runtime takes; the runtime reads the whole expression as it starts, for a declared schedule, and as a handler sets one, and refuses more, such as a value outside its field's range, an expression that never occurs, such as February 30th, or a declared one that never occurs for some agents, such as `0 0 31 H *`, whose `H` is a month without a 31st day for some.

```csharp
[Agent("newsletter")]
[Schedule("digest", "0 0 9 * * ? 2030")] // OAG0028: seven fields
public sealed class NewsletterAgent(AgentContext context) : Agent(context), IHandle<ScheduleTriggered>
{
    // …
}
```

**Fix:** write the expression with five fields, or six, such as `0 9 * * *`, or a macro.

## OAG0029

**Agent class that declares schedules whose occurrences it doesn't handle** (error)

Each occurrence of a schedule is a `ScheduleTriggered` event that the runtime sends the agent, so an agent class with `[Schedule]`s handles it, with `IHandle<ScheduleTriggered>`, or every event, with `IHandle<AgentEvent>`, itself or through a base class. One that doesn't would dead-letter every occurrence, so the runtime refuses its agents' activation instead, and the analyzer reports the class.

```csharp
[Agent("newsletter")]
[Schedule("digest", "@daily")]
public sealed class NewsletterAgent(AgentContext context) : Agent(context), IHandle<IssuePublished> // OAG0029
{
    public ValueTask HandleAsync(IssuePublished issue, EventContext context) => default;
}
```

**Fix:** implement `IHandle<ScheduleTriggered>`, and handle each schedule by its name.
