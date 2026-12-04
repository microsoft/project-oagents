# Testing Oagents applications

> **Status:** v0.1 · **Date:** 2026-12-04 · the test cluster (P1-12, part 1); scripted chat clients follow (P1-12, part 2)
> **Companions:** [`02-design-plan.md`](02-design-plan.md) §12 (testing and developer experience) · [`03-implementation-plan.md`](03-implementation-plan.md) (P1-12)

`Oagents.Testing` runs an application's agents in the test's process, on Orleans' in-process test cluster, and lets a test see and steer what happens there:

- the events that the agents' inboxes accept, and a wait for the one a test expects;
- every write of every agent's journal, with the state that each entry changes;
- faults: deliveries withheld, journal writes failed, and silos killed or stopped where an agent is active;
- durable time, which is the agents' time, on a fake clock that only the test advances;
- the measurements of Oagents' instruments.

Oagents' own runtime tests run on it.

## A cluster

`OagentsTestClusterBuilder` builds an `OagentsTestCluster`: one silo unless `WithSilos` says more, and a client.

```csharp
await using var cluster = await new OagentsTestClusterBuilder()
    .ConfigureSilo(silo => silo.UseJsonJournalFormat(BillingJsonContext.Default))   // the agents' state's contracts
    .StartAsync(cancellationToken);

await cluster.Agents.PublishAsync(new OrderPlaced("o-1", 42m), subject: "contoso", cancellationToken);
var invoice = await cluster.Deliveries.WaitForAsync(
    delivery => delivery.Event.Type == "com.contoso.billing.invoice-issued.v1",
    cancellationToken: cancellationToken);
```

Each silo hosts agents with `AddOagents`, runs Durable Jobs in memory, and keeps its journals in an in-memory store that every silo shares, as silos share durable storage: an agent whose silo goes away recovers on another, with its state. The agents' event types and subscriptions come from their attributes, as in production (P1-03), so every project with agents needs Oagents' source generator: the `Oagents.Runtime` package brings it, and `Oagents.Testing` passes it on to a test project with agents of its own.

The configuration runs in this order, in each process:

1. The test cluster's: the cluster's ids, `AddOagents`, Durable Jobs and the journal store, and the recorders below.
2. `ConfigureOagents`, in every silo and the client alike, as an application configures each of its processes.
3. `ConfigureSilo` in each silo, and `ConfigureClient` in the client, which can change anything before them: such as durable messaging's options, or the journal's contracts for the agents' state with `UseJsonJournalFormat`.

A silo that `StartSiloAsync` starts later is configured as the others, whatever the builder says since. The cluster takes a second or two to start, so a test class can share one, as an xUnit class fixture, with each test using agents of its own.

`Cluster` is Orleans' `InProcessTestCluster`, for what the test cluster doesn't wrap. `Agents` and `DeadLetters` are the client's `IAgentClient` and `IDeadLetters`.

## Deliveries

`Deliveries` records each event that an agent's inbox accepts, from a client or another agent, with its receiver: once, however many times its sender delivers it. `WaitForAsync` waits for the first delivery that matches, whether it's recorded already or not, and throws a `TimeoutException` that lists the latest deliveries when none comes: in 15 seconds, unless the test says otherwise.

An event that an agent sends itself, such as a retry of one that its handler failed, or one it schedules with `AgentContext.Schedule`, goes straight to its inbox: it isn't recorded. The events that it sends on are.

## Journals

`Journals.Of(agent)` is an agent's journal as the store recorded it. `Of` also takes a grain id, for grains that aren't agents.

| Member | What it is |
|---|---|
| `Writes` | Each write the store appended, as the UTF-8 text that the JSON journal writes. |
| `Snapshots` | Each snapshot that replaced the journal, the same way. |
| `Entries` | The entries of the writes: the write each is in, the name of the state it changes, and the change, a JSON array such as `["set", 42]`. `Command` is the change's first element, and `Kind` the kind of a durable messaging record, such as an inbox's `complete`. |
| `FailNextWrite()` | Fails the journal's next write, as if the store were unavailable. |

A test can see that a handler's state change committed with the event's delivery:

```csharp
var journal = cluster.Journals.Of(new AgentId("billing", "contoso"));
var invoiced = Assert.Single(journal.Entries, entry => entry.State == "invoices");
var completed = Assert.Single(journal.Entries, entry => entry.State == "orleans.messaging.inbox" && entry.Kind == "complete");
Assert.Equal(completed.Write, invoiced.Write);
```

The store keeps each journal as a silo's volatile journal storage would, in the silos' journal format and with their snapshot thresholds (`VolatileJournalStorageOptions`), so agents recover from it as in production. The entries read Orleans' JSON journal, which is what agents' journals are written in unless an application configures another format: with another, `Writes` and `Snapshots` hold that format's bytes as text, and `Entries` throws a `JsonException`.

## Faults

| Fault | What happens |
|---|---|
| `Deliveries.Withhold(match)` | Until the returned handle is disposed, each delivery that matches fails before it reaches its receiver's inbox, as if the receiver were unreachable. Its sender delivers it again later: an agent's outbox after `DurableMessagingOptions.RetryInitialInterval`, a second unless set, and longer after each attempt; the client after a second, twice as long each time, failing the call after five retries. |
| `Journals.Of(agent).FailNextWrite()` | The journal's next write throws an `IOException`, and what made it fails: such as the delivery whose acceptance the write held, which its sender delivers again. |
| `KillSiloHostingAsync(agent)` | Kills the silo where the agent is active, abruptly, as a crash or a lost node would. |
| `StopSiloHostingAsync(agent)` | Stops it gracefully, as a rolling update or a scale-in would. |
| `StartSiloAsync()` | Starts another silo, configured as the others. |

The agent must be active to find its silo: send it an event first, and wait for it to arrive. With `UseFakeTime`, what a fault sets off, such as a delivery again or an agent's recovery, waits for the test to advance the clock (below).

## Time

With `UseFakeTime`, durable time runs on a fake clock, which starts at the current time and moves only when the test advances it with `AdvanceTimeAsync`. `Time` is the clock.

Durable time is the clock of Orleans' Durable Jobs, which the agents' clock, `AgentContext.Time`, is: it stamps their events, and it's what Durable Jobs, durable messaging and durable tasks wait for. So what waits for a time happens once the test advances the clock to it, and never before:

- a retry after its policy's delay, an event scheduled with `AgentContext.Schedule`, and an ordered topic's gap timeout;
- an agent's outbox delivering again a delivery that failed, such as one the test withheld, after its retry's delay;
- an agent's inbox running an event again after the agent's activation failed: its handler threw after changing its state, a journal write failed, or its silo went away in the middle of a turn. The inbox runs it at its next wake-up, a second after it accepted the event, and once a retry's delay (`DurableMessagingOptions.RetryInitialInterval`) has passed since. So the test advances the clock past both: a second at a time until the event runs again, say.

```csharp
await using var cluster = await new OagentsTestClusterBuilder().UseFakeTime().StartAsync(cancellationToken);
await cluster.Agents.SendAsync(reminders, new ReminderSet("standup", TimeSpan.FromHours(1)), cancellationToken);

// The handler runs after the inbox accepted the event, and schedules the reminder an hour after the clock's time then.
Assert.True(await Eventually.ReadAsync(
    () => Task.FromResult(cluster.Journals.Of(reminders).Entries.Any(entry => entry.Kind == "complete")),
    handled => handled,
    cancellationToken: cancellationToken));

await cluster.AdvanceTimeAsync(TimeSpan.FromHours(1), cancellationToken);
var reminder = await cluster.Deliveries.WaitForAsync(delivery => delivery.Receiver == attendee, cancellationToken: cancellationToken);
```

`SendAsync` returns once the receiver's inbox accepts the event, before its handler runs. So before a test advances the clock past a time that a handler counts from, it waits for the handler: here, for the inbox to complete the event.

Everything else stays on real time, so that advancing the clock doesn't run its loops, and none of it waits for the test: Orleans' membership, messaging, grain directory, placement and maintenance; grain timers; and what takes the default `TimeProvider`, such as the time that durable messaging stamps on a dead letter. The client stamps its events with the fake clock, and waits between its attempts to deliver one in real time. A test that waits for something to happen, rather than for a time, still waits in real time: with `WaitForAsync`, or with `Eventually.ReadAsync`, which reads something again until it's done.

## Measurements

`new MetricRecorder(cluster)` records the measurements of Oagents' instruments in the cluster's silos and client, until it's disposed: only the cluster's own, since each cluster in a test process has meters of its own. `Of` gets an instrument's measurements with the given tags, and `Observe` reads the gauges now.

```csharp
using var metrics = new MetricRecorder(cluster);
// …
Assert.Single(metrics.Of("oagents.events.handled", ("oagents.agent.type", "billing"), ("oagents.outcome", "completed")));
```

## With xUnit

The test cluster doesn't depend on a test framework, so a test passes its own cancellation token: with xUnit v3, `TestContext.Current.CancellationToken`.

```csharp
public sealed class BillingTests
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task InvoicesAnOrder()
    {
        await using var cluster = await new OagentsTestClusterBuilder().StartAsync(CancellationToken);
        // …
        var invoices = await Eventually.ReadAsync(ReadInvoicesAsync, invoices => invoices.Count == 1, cancellationToken: CancellationToken);
        Assert.Single(invoices);
    }
}
```
