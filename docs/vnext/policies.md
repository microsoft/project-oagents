# Policies and interceptors

> **Status:** v0.1 · **Date:** 2026-12-08 · rules in CEL that what agents and clients publish, send, ask, receive and subscribe must meet, which fail closed, and interceptors that see the same operations and let each through, change it, drop it or deny it, for authorization, redaction, enrichment and rate limits (P1-10, part 2)
> **Companions:** [ADR-0012](adr/0012-cel-policies.md) (CEL policies) · [`expressions.md`](expressions.md) (the engine that compiles and evaluates the rules) · [`02-design-plan.md`](02-design-plan.md) §4.8 (interceptors and policy hooks), §9.3 (identity and access control) · [`event-types.md`](event-types.md) (the schemas that type an event's data) · [`performance-baseline.md`](performance-baseline.md#7-policies-and-interceptors-p1-10) (what they cost) · [`03-implementation-plan.md`](03-implementation-plan.md) (P1-10)

Every event that an agent or a client publishes, sends or asks, and every event and request that an agent receives, goes past the process's interceptors and policies, and every subscription that a process makes at run time past its policies. A policy is a rule in [CEL](expressions.md), true where it allows the operation: every policy that applies to an operation must allow it, and one that can't be evaluated on what it reads denies it, so policies fail closed ([ADR-0012](adr/0012-cel-policies.md)). An interceptor is code: it sees the same operations, and lets each through as it is, changes it, drops it or denies it.

## Adding a policy

```csharp
builder.UseOrleans(silo => silo.AddOagents(options => options
    // Agents' events stay within their tenants.
    .AddPolicy(AgentPolicy.TenantIsolation)
    // Receipts over 1,000 need an approval: the rule reads the receipt's data, typed by its event type's schema.
    .AddPolicy(new AgentPolicy("receipts-up-to-1000", AgentOperations.Publish | AgentOperations.Send, "data.amount <= 1000")
    {
        EventTypes = ["com.contoso.billing.receipt-issued.v1"],
        Message = "A receipt over 1,000 needs an approval.",
    })
    // Only clerks ask vaults; a client, which no agent is, doesn't.
    .AddPolicy(new AgentPolicy("vaults-asked-by-clerks", AgentOperations.Ask, "receiver.type != 'vault' || (has(sender.type) && sender.type == 'clerk')"))));
```

- **A name,** which denials, logs and metrics give: ASCII letters, digits, `.`, `-` and `_`, at most 253 of them. A process has one policy of a name; the same policy added again is added once.
- **Operations,** `AgentOperations`: `Publish`, `Send`, `Ask`, `Receive` and `Subscribe`, any of them.
- **A rule,** a CEL expression that's true where the policy allows the operation. It compiles as the policy is constructed, which throws for a mistake, with its position, or for a rule that isn't a boolean.
- **A match,** optionally: a CEL expression on the same variables that's true where the policy applies. Where it's false, the policy allows what it would otherwise judge; one that can't be evaluated denies, as the rule does.
- **Event types,** optionally: names, and prefixes of whole segments ending with a dot, such as `com.contoso.billing.`. The policy applies to those event types' events, and to subscriptions whose type or prefix overlaps them. Without any, it applies to every event type.
- **A message** for whoever is denied, optionally: without one, a denial names the policy and its rule.

A process enforces its own policies: on what its agents and its clients publish, send and ask, as they do, and on what its agents receive, before their handlers. So configure them alike in silos and clients, as event types are. A silo's checks are what keep its agents: every event and request reaches a silo before its handler, whoever sent it, while a client's checks let it fail fast, before anything is sent.

## What a rule reads

Every variable but `data` has a value in every evaluation, an empty object where it doesn't apply, so a rule tests what's there with `has()`, and one that reads what isn't fails, closed. `data` has one only where the event has JSON data, so a rule that reads it denies the other events, and subscriptions: give its policy the event types that have it.

| Variable | What it holds |
|---|---|
| `operation` | `publish`, `send`, `ask`, `receive` or `subscribe`. |
| `event` | The event's attributes, as CloudEvents names them: `id`, `type`, `source`, `subject`, `time`, `datacontenttype`, `dataschema`, `correlationid`, `causationid`, `tenantid`, `sessionid`, `actor` and `deliverat`, those it has; and `extensions`, a map of its other extension attributes. For an ask, the request's. Empty for a subscription. |
| `data` | The event's data, where it's JSON: typed by its event type's JSON Schema where the type is registered, so `data.amout` is an error as the process starts, and `dyn` otherwise. |
| `sender` | The agent that publishes, sends or asks: its `type`, `key`, and the `tenant` that its key names, if it has a `/` ([tenants](#keeping-tenants-apart)). Empty for a client, and where an agent receives: an event's `source` says who published it, but an agent can forward another's event as it is. |
| `receiver` | The agent that an event is sent to, a request asked, or that receives either. Empty for a publish, whose topic's subscribers get it, and for a subscription. |
| `cause` | The attributes of the event or the request that the sending agent handles. Empty for a client, and where an agent receives. |
| `subscription` | A subscription made at run time: its `kind` (`type`, `prefix` or `fixed`), `eventtype` (or prefix), `agenttype`, `agentkey` and `tenant`. Empty for the other operations. |

A rule written for some operations denies the others whose values lack what it reads, so `Operations` says which it's for. A rule reads the variables in the [expression engine's environment](expressions.md#the-environment): no clock, randomness or network, and its comprehensions bounded by an iteration budget and a deadline. Each check binds only what the rules that apply read: the variables they name, the attributes and fields of each that they select, and of the data only its properties that they select, so a large payload isn't read whole for one field.

## Where they run

| Operation | Checked | A denial |
|---|---|---|
| An agent publishes or sends | In its handler, as it stages the event: interceptors, then policies | `OperationDeniedException`, from `Publish` or `Send` |
| An agent asks | In its handler, before the request goes | `OperationDeniedException`, from `AskAsync` |
| A client publishes, sends or asks | In the client, before anything is sent | `OperationDeniedException`, from the call |
| An agent receives an event | In its silo, before its handler, at each attempt: policies, then interceptors | The event is dead-lettered, with reason `denied` |
| An agent receives a request | In its silo, before its handler: policies, then interceptors | `AgentRequestException` with `AgentRequestFailure.Denied`, for the asker |
| A process subscribes at run time (`ISubscriptions`) | In the process, before the registry has it | `OperationDeniedException`, from `SubscribeAsync`: the subscription isn't made |

Interceptors run before the policies on what goes out, so that the policies judge the event as it's sent, redacted or enriched; and after them on what comes in. An `OperationDeniedException` says what denied the operation, in `DeniedBy`: a policy's name, or an interceptor's type. Nothing of the denied operation took place, so a handler can catch it and go on: its other events and state changes commit as ever. A denial that escapes the handler dead-letters the event that it handles at once, without retrying it, since retrying meets the same policy; so does an `AgentRequestException` with `Denied`. A redrive handles the event again, once the policy allows it.

What an agent sends itself, with `Send` or `Schedule`, and its schedules' occurrences, are its own: they aren't checked where they're sent nor where they're received, nor when an operator redrives them. Nor are the runtime's own agents, which carry stream topics' events: a stream topic's events are checked as they're published, by an agent or a client, and as each subscriber receives them, as are events that producers outside the cluster publish to the stream. Subscriptions declared in code, by `[Subscribe]` or `OagentsOptions.Subscribe`, are the release's own, and aren't checked; nor is removing a subscription.

A process doesn't start if a rule that reads `data` doesn't compile for a registered event type in its policy's scope, with the data typed by the type's schema. At run time, a policy that can't be evaluated denies: a field that a value lacks, data that isn't JSON, a match or a rule that isn't a boolean, or one that runs past its [limits](expressions.md#limits).

## Keeping tenants apart

Routing keeps a tenant's published events within the tenant: a subscription for a tenant keys the tenant's agents `{tenant}/{subject}` ([subscriptions](02-design-plan.md#43-topics-subscriptions-and-delivery)). `AgentPolicy.TenantIsolation`, `oagents.tenant-isolation`, does the same for what agents send and ask, and for what they receive, whoever sent it:

```cel
(!has(cause.tenantid) || (has(event.tenantid) && event.tenantid == cause.tenantid))
&& (!has(receiver.tenant) || (has(event.tenantid) && event.tenantid == receiver.tenant))
```

- An agent that handles a tenant's event publishes, sends and asks only that tenant's: what it creates from a payload carries its cause's tenant, so only an event that it passes in its envelope, with another tenant or none, is denied.
- An agent whose key names a tenant, the part before its first `/`, as routing escapes it (`%2F` and `%25`), receives, is sent and is asked only that tenant's events and requests.
- A shared agent, whose key has no `/`, such as `default`, takes every tenant's events, and its own carry the tenant of what it handles.

It's opt-in, since a key with a `/` names a tenant only where an application keys its agents so. A schedule that a handler sets keeps the tenant of the event that it handled, and its occurrences carry it, as does what the agent creates while it handles them. A schedule that an agent class declares has no cause, so its occurrences have no tenant: what the agent creates while it handles one carries none, which it can send itself or a shared agent, but not a tenant's agent.

## Interceptors

```csharp
public sealed class CardRedaction : IAgentInterceptor
{
    public Interception Outgoing(OutgoingEvent outgoing) =>
        outgoing.Event.Type == "com.contoso.billing.receipt-issued.v1"
            ? Interception.Replace(outgoing.Event with { Data = Redacted(outgoing.Event.Data) })
            : Interception.Proceed;
}

builder.Services.AddSingleton<IAgentInterceptor, CardRedaction>();
```

- **Outgoing** sees what an agent or a client publishes, sends or asks: the event, its sender (none for a client), its receiver (none for a publish), and the event that the sending agent handles. **Incoming** sees what an agent receives, before its handler: the event or the request, the agent, and which attempt it is. Both let everything through by default.
- **Decisions:** `Interception.Proceed`; `Replace(event)`, with the event changed, which keeps the id, the source and the type of the one it replaces, since they identify it, or the operation throws `InvalidOperationException`; `Drop(reason)`, so that an outgoing event silently goes nowhere, and an incoming one is done without its handler; or `Deny(reason)`, as a policy denies. An ask, and a request, that's dropped is denied, since its asker awaits the answer.
- **An inbound replacement** reaches the handler, and what the handler sends is caused by it; the agent's inbox keeps the event that came, as its dead letters do.
- **Synchronous, on any thread.** An agent's handler stages its events as it calls `Publish` and `Send`, and its turn commits without waiting, so an interceptor decides at once. Interceptors are singletons in each process, silos and clients alike, resolved as the first operation needs them, so one can depend on `IAgentClient`; they run in the order they're registered, each seeing the event as the ones before it changed it.
- **Deny what's never allowed; throw for what's allowed later.** An interceptor that throws on what an agent receives fails the attempt, which is retried as after its handler's failure; and on what an agent sends, the handler's call throws, so its event is retried unless it catches it. So a rate limit throws, and the event is handled later, rather than denied, which dead-letters it. A request whose interceptor throws fails, with `AgentRequestFailure.Failed`.

## Observability

| Signal | What it says |
|---|---|
| `oagents.interceptions` | Operations that interceptors and policies didn't let through as they were, by operation, decision (`replace`, `drop` or `deny`), what decided (`oagents.interception.by`: a policy's name, or an interceptor's type), agent type (the sender's, the receiver's or the subscription's; none for a client) and event type. |
| `oagents.events.handled` | Outcome `dropped`, for an event that an interceptor dropped before its handler; and `dead_lettered` with reason `denied`, for one that a policy or an interceptor denied. |
| `oagents.requests.answered` | Outcome `denied`, for a request that a policy or an interceptor denied. |
| Log 1017 (warning) | An agent was denied an event or a request that it received. |
| Log 1018 (debug) | An interceptor dropped an event that an agent received. |
| Log 1019 (information) | An agent or a client was denied a publish, a send or an ask. |
| Log 1020 (debug) | An interceptor dropped what an agent or a client would publish or send. |
| Log 1021 (information) | A subscription was denied. |
| Log 1022 (warning) | An interceptor failed on a request that an agent received, which fails. An interceptor that fails on an event that an agent received is logged as a handler's failure is, as the event is retried or dead-lettered. |

## What they cost

A process without policies and interceptors checks nothing. A check binds what the rules that apply read, once for all of them, and then evaluates each: on one thread, tenant isolation takes about 2.5 µs, a rule on an event's data about 1.5 µs, and each further rule about half a microsecond; on ten cores, about a million checks a second ([baseline](performance-baseline.md#7-policies-and-interceptors-p1-10)). A client's send to an agent with tenant isolation, a rule on data and an interceptor in both is checked twice, as it's sent and as it's received: in memory, where a delivery costs least, the cluster delivered up to 19 % fewer events a second in three runs, and as many in one, about as much as runs vary; with a journal store's latency, the checks' microseconds don't show.

## Limits

- **Clients' processes are trusted,** as Orleans' are: a process in the cluster can call agents' grains without the runtime's client, and mark what it delivers as an agent's own. A silo's policies check what agents receive from every other source.
- **A receiver doesn't know who sent an event,** only its `source`, which an agent can forward, so rules on the sender go on sends, where the sender is known.
- **Policies apply to what's in flight as they're added:** an event that a release without them sent is checked as it's received, even one that an agent sent itself, which isn't marked as its own; a denied one is dead-lettered, and a redrive handles it once allowed.
- **Watches** of ephemeral topics (`IAgentClient.WatchAsync`) aren't checked.

## What's next

- **`AgentPolicy` resources** (P4-01): policies declared with agents' definitions, as [CEL Policy](https://github.com/cel-expr/cel-policy) declares rules with variables and outcomes, and admitted by Kyverno or OPA on Kubernetes (P4-03, ADR-0012).
- **Identity** (P2-11, §9.3): the gateway authenticates callers, whose identity, in `actor`, rules can trust.
- **Budgets** (P2-09): turns, tokens, cost and time, per agent, session and tenant, enforced by the runtime.
- **Cheaper binding** (PX-03): a binder that builds the rules' values from the event, without JSON, which most of a check's time and memory goes to.
