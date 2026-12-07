# Testing Oagents applications

> **Status:** v0.10 · **Date:** 2026-12-07 · the test cluster (P1-12, part 1) and the fake chat client (P1-12, part 2); the replay chat client comes with the turn engine (P2-02); v0.3 reads agents' state by asking them (P1-08); v0.4 points to the marketing sample's deterministic mode (PM-02); v0.5 adds the check of event types' schemas against their recorded revisions, and every journal of the cluster's (P1-04); v0.6 checks request types' responses too (P1-04, part 2); v0.7 adds copies of the cluster's journals, which a later build's cluster recovers (P1-04, part 3); v0.8 tests state migrations with them (P1-04, part 4); v0.9 adds the check of agents' state's schemas (P1-04, part 5); v0.10 adds agents' schedules, which trigger as the fake clock reaches them (P1-09, part 1)
> **Companions:** [`02-design-plan.md`](02-design-plan.md) §12 (testing and developer experience), §4.6 (asks) · [`event-types.md`](event-types.md) (event types and their schemas) · [`journals.md`](journals.md) (journals that each release recovers) · [`03-implementation-plan.md`](03-implementation-plan.md) (P1-12, P1-08, P1-04)

`Oagents.Testing` runs an application's agents in the test's process, on Orleans' in-process test cluster, and lets a test see and steer what happens there:

- the events that the agents' inboxes accept, and a wait for the one a test expects;
- every write of every agent's journal, with the state that each entry changes;
- copies of every journal, to save in the source tree and recover in a later build's cluster;
- faults: deliveries withheld, journal writes failed, and silos killed or stopped where an agent is active;
- durable time, which is the agents' time, on a fake clock that only the test advances;
- the measurements of Oagents' instruments;
- a fake chat client, which answers from scripts, and records the requests it gets;
- a check of event types' schemas against the revisions of them that the source tree records.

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

A test reads an agent's state as the application does, by asking the agent (`Agents.AskAsync`). A request isn't ordered with the events sent before it, so a test asks until the answer shows them, with `Eventually.ReadAsync`, which reads again until the answer is done or 15 seconds have passed:

```csharp
await cluster.Agents.SendAsync(board, new CampaignRequested("c-1", "Spring sale"));
var view = await Eventually.ReadAsync(
    () => cluster.Agents.AskAsync<GetCampaign, CampaignView>(board, new GetCampaign("c-1")).AsTask(),
    view => view.Status == CampaignStatus.Drafting);
```

## Deliveries

`Deliveries` records each event that an agent's inbox accepts, from a client or another agent, with its receiver: once, however many times its sender delivers it. `WaitForAsync` waits for the first delivery that matches, whether it's recorded already or not, and throws a `TimeoutException` that lists the latest deliveries when none comes: in 15 seconds, unless the test says otherwise.

An event that an agent sends itself, such as a retry of one that its handler failed, or one it schedules with `AgentContext.Schedule`, goes straight to its inbox: it isn't recorded. The events that it sends on are.

## Journals

`Journals.Of(agent)` is an agent's journal as the store recorded it. `Of` also takes a grain id, for grains that aren't agents, and `All` has every journal the store has, such as to check something of all of them.

| Member | What it is |
|---|---|
| `Writes` | Each write the store appended, as the UTF-8 text that the JSON journal writes. |
| `Snapshots` | Each snapshot that replaced the journal, the same way: for a journal that the cluster recovered (below), the first is what it recovered. |
| `Entries` | The entries of the writes: the write each is in, the name of the state it changes, which the journal's directory gives, in a write or a snapshot, and the change, a JSON array such as `["set", 42]`. `Command` is the change's first element, and `Kind` the kind of a durable messaging record, such as an inbox's `complete`. |
| `FailNextWrite()` | Fails the journal's next write, as if the store were unavailable. |

A test can see that a handler's state change committed with the event's delivery:

```csharp
var journal = cluster.Journals.Of(new AgentId("billing", "contoso"));
var invoiced = Assert.Single(journal.Entries, entry => entry.State == "invoices");
var completed = Assert.Single(journal.Entries, entry => entry.State == "orleans.messaging.inbox" && entry.Kind == "complete");
Assert.Equal(completed.Write, invoiced.Write);
```

The store keeps each journal as a silo's volatile journal storage would, in the silos' journal format and with their snapshot thresholds (`VolatileJournalStorageOptions`), so agents recover from it as in production. The entries read Orleans' JSON journal, which is what agents' journals are written in unless an application configures another format: with another, `Writes` and `Snapshots` hold that format's bytes as text, and `Entries` throws a `JsonException`.

## Journals to recover

`Journals.CopyAsync()` copies every journal in the cluster's store, as the store holds it, with its metadata: a `JournalSet`, in one journal format, and with the clock's time if the cluster runs on a fake one. Copy them once the cluster is disposed, which stops its silos as a deployment does, so that each journal holds what its agent writes when it stops: the store outlives the cluster. `Save` writes a set to a directory, with a file for each journal's content, named by the journal's id and a digest of it, `.jsonl` for the JSON journal, which a reviewer can read, and `journals.json`, which lists the journals with their metadata and files; `JournalSet.Load` reads it back. Keep the files' line endings as they are.

`RecoverJournals` starts a cluster with a set in its store, whose agents recover it as they activate, and finish the work it left pending: such as the journals that an earlier build of an application wrote, to check that this build recovers them. With `UseFakeTime`, the clock starts at the set's time, so that the agents recover as if no time had passed: durable messaging measures a delivery's retries, and an inbox the events it remembers, from when they were sent, by that clock. The silos must write the set's journal format, and they keep dead letters, which durable messaging stamps and expires on real time, for a century. A Durable Jobs shard keeps its due times, without the owner and membership version that the stopped cluster recorded, so that the new silos take it over, and wake the agents whose work it holds. `Journals.All` lists every journal that the cluster recovered, and a recovered journal's `Snapshots` start with its recovered content.

```csharp
var before = await new OagentsTestClusterBuilder().UseFakeTime().StartAsync(cancellationToken);
await before.Agents.SendAsync(new AgentId("billing", "contoso"), new OrderPlaced("o-1", 42m), cancellationToken);
// … until the work that the test checks is pending.
await before.DisposeAsync();
(await before.Journals.CopyAsync(cancellationToken)).Save(Path.Combine(SourceFolder(), "journals", "1.0"));

// In a later build: recover the journals that 1.0 wrote, and finish their work.
var journals = JournalSet.Load(Path.Combine(SourceFolder(), "journals", "1.0"));
await using var after = await new OagentsTestClusterBuilder().UseFakeTime().RecoverJournals(journals).StartAsync(cancellationToken);
await after.AdvanceTimeAsync(TimeSpan.FromHours(1), cancellationToken);
```

Oagents' own tests recover the journals that its earlier builds recorded, and those that a later release would write, this way: [journals that each release recovers](journals.md). So does a test of a [state migration](journals.md#migrating-an-agents-state): the journals that the release before it recorded migrate as their agents activate.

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

- a retry after its policy's delay, an event scheduled with `AgentContext.Schedule`, a schedule's occurrence ([schedules](schedules.md#testing-schedules)), and an ordered topic's gap timeout;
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

## Chat clients

`FakeChatClient` is an `IChatClient` that answers from scripts, and records the requests it gets: a model for tests, and for an application's deterministic mode, which runs without one, such as the marketing sample's in CI.

```csharp
var model = new FakeChatClient()
    .Script("Hello!")                                                // the client's own script
    .Script(request => request.Options?.Instructions == WriterInstructions,
        "Meet Contoso Stride.", "Meet Contoso Stride, revised.");    // a script for the writer's requests

await using var cluster = await new OagentsTestClusterBuilder()
    .ConfigureSilo(silo => silo.Services.AddSingleton<IChatClient>(model))
    .StartAsync(cancellationToken);
// …
Assert.Equal(2, model.Requests.Count(request => request.Options?.Instructions == WriterInstructions));
```

A script answers requests in order, an answer each. A script for the requests that match a condition, such as an agent's, answers them before the client's own script, which answers the rest: the first script, in the order they were added, that matches a request and has an answer left answers it. So once a request's scripts run out, the client's own script answers it. A request that no script answers gets the answer of the function that the client was created with, if it has one; otherwise, or if the function has no answer for it, it fails with an `InvalidOperationException` that says which request it was.

| Answer | What the request gets |
|---|---|
| Text, or `ScriptedResponse.Text(text)` | The assistant's message. |
| `ScriptedResponse.ToolCall(name, arguments)` | A call of a tool, whose id, unless given, is `call-`, the number of messages in the request, and a digest of their roles, text, and the ids of the calls and results in them: the same whichever client answers the request, and different for a conversation's later requests, even when its provider keeps it, and gets only the new messages. The same message sent twice in such a conversation gets the same id. The caller runs the tool, and sends its result in the next request. |
| A `ChatResponse`, or `ScriptedResponse.From(response)` | The response: such as one that calls several tools, or says how many tokens it used. |
| `ScriptedResponse.From(request => …)` | The response that the function makes of the request. |
| `ScriptedResponse.Fail(exception)` | The exception that the provider's client would throw: such as the OpenAI SDK's `ClientResultException` with status 429, when the model throttles its callers. |

**Scripts or a function.** A script is the client's state: it suits a test whose silos share one client, as the test cluster's in-process silos can, and whose model calls each happen once. A function answers from the request alone, so a request gets the same answer whichever client, process or attempt it comes to. An application's deterministic mode needs that, since each silo has a client of its own, and an agent can move to another; and so does a test whose handlers can run again after a fault, and call the model again.

```csharp
// The scenario's answer to each call, found by what the request carries, such as the agent's instructions and the call's
// number: the same in every silo, and after a retry.
var model = new FakeChatClient(request => scenario.Answer(AgentOf(request), CallOf(request)))
{
    RecordsRequests = false,   // nobody reads them in a deployment, and they add up
};
```

The marketing sample's deterministic mode is such a client: [`ScriptedModel`](../../samples/marketing/src/Marketing.Deterministic/ScriptedModel.cs) knows the agent by the instructions that its request starts with, and the answer by the campaign's brief or the revision that the request is about.

**As a model answers.** It answers asynchronously, and each request with a copy of its answer, which holds the values that the script does. Its response, messages, text, tool calls and usage are its own, so a caller can change them, as M.E.AI's tool loop marks the calls it ran and adds their usage up, without changing the next answer; its other contents, and the values of its properties, are the script's. A streamed answer comes a word at a time, among its other contents in their order, so a reader sees it as it streams; text with citations comes whole. A conversation that a model provider would reject fails, without taking an answer: a tool call needs its result in the tool messages that follow the message that made it, before any other message, even when a tool loop marked the call informational once it ran it; and a result needs its call. A call that the provider ran itself has its result after it in the same message. A request with a conversation id isn't checked, since a provider that keeps the conversation gets only what's new to it.

`Requests` holds every request the client got, answered or not: its messages, its options as they were when it got them, and whether it streamed. The test cluster's silos are in the test's process, so they can share one client, which records every agent's requests: it's safe to share.

## Event type schemas

`EventTypeSchemas.Verify` checks each event type's JSON Schema against the revisions of it that a directory of the source tree records: compatible both ways with each, so that a change to a payload breaks neither the readers nor the events of another revision. It checks each request type's response the same way, in the request type's `response` folder. It needs no cluster: `OagentsOptions.BuildEventTypes` builds the registry of an application's event types, from the assemblies that register them.

```csharp
[Fact]
public void TheEventTypesSchemasAreCompatibleWithTheirRecordedRevisions() =>
    EventTypeSchemas.Verify(
        new OagentsOptions().AddAssembly(typeof(BillingAgent).Assembly).BuildEventTypes(),
        Path.Combine(SourceFolder(), "schemas"));
```

A new event type, or a compatible change, fails the test until its revision is recorded: run the test with `OAGENTS_RECORD_SCHEMAS=1`, and commit the file. A breaking change fails it, with each incompatibility, and is never recorded: it's the next major version. [Event types and their schemas](event-types.md#the-compatibility-check) says what the check compares, and how to evolve an event type.

## The schemas of agents' state

`AgentStateSchemas.Verify` checks the JSON Schema of each piece of the agents' state, which the source generator records from agent classes, against the revisions that a directory of the source tree records, alike: a change that breaks one needs a migration. It needs no cluster either: `OagentsOptions.BuildAgentStates` builds the agents' state, with schemas from the JSON contracts that the silos' journal writes it with, which the silos register with `UseJsonJournalFormat`. A silo's own, `IAgentStates`, is in its services.

```csharp
[Fact]
public void TheAgentsStateKeepsSchemasCompatibleWithItsRecordedRevisions() =>
    AgentStateSchemas.Verify(
        new OagentsOptions().AddAssembly(typeof(BillingAgent).Assembly).BuildAgentStates(BillingJsonContext.Default),
        Path.Combine(SourceFolder(), "state-schemas"));
```

New pieces of state, and compatible changes, are recorded with `OAGENTS_RECORD_SCHEMAS=1` too. [The schemas of agents' state](journals.md#the-schemas-of-agents-state) says what the schemas describe, and how a change that breaks one migrates.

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
