# Schedules, deadlines and wake-ups

> **Status:** v0.2 · **Date:** 2026-12-07 · agents' schedules, one-shot and cron, in time zones and across daylight saving time, journaled with the agent's state and chained by one wake-up per agent, which trigger once due, survive restarts, and can be replaced or cancelled until the agent handles them (P1-09, part 1); v0.2 adds the schedules that agent classes declare, which every agent of the class keeps from its first activation, as the release that it runs declares them (P1-09, part 2)
> **Companions:** [`02-design-plan.md`](02-design-plan.md) §4.7 (time, schedules and budgets) · [`testing.md`](testing.md) (fake time) · [`journals.md`](journals.md) (what each release recovers) · [`event-types.md`](event-types.md) · [`diagnostics.md`](diagnostics.md) (OAG0025–OAG0029) · [`03-implementation-plan.md`](03-implementation-plan.md) (P1-09)

Agents that act on their own act at times: they follow up on a post a day later, escalate a request that no one answered, write a digest every weekday morning. Oagents gives them three ways to:

- `AgentContext.Schedule(event, at)`: an event that the agent sends itself, for a time, which it handles then. Once its handler commits, it's on its way, and nothing changes or cancels it.
- `AgentContext.Schedules`: named schedules, which trigger once, at a time, or at each occurrence of a cron expression, in a time zone. The runtime sends the agent a `ScheduleTriggered` event as each triggers, and the agent can replace or cancel a schedule until it handles that event.
- `[Schedule]` on an agent class: a cron schedule that every agent of the class keeps, from its first activation, as the class declares it ([declaring schedules](#declaring-schedules)).

All are journaled with the agent's state, so they survive restarts, deployments and crashes, and all run on the agent's clock, `AgentContext.Time`, which a test advances ([testing](#testing-schedules)).

## Setting a schedule

```csharp
[Agent("community-manager")]
public sealed class CommunityManagerAgent(AgentContext context)
    : Agent(context), IHandle<PostPublished>, IHandle<ReplyReceived>, IHandle<ScheduleTriggered>
{
    public ValueTask HandleAsync(PostPublished post, EventContext context)
    {
        // A deadline: a post that no one answers within a day is escalated.
        Context.Schedules.Set($"reply/{post.PostId}", Context.Time.GetUtcNow().AddDays(1));

        // A digest every weekday morning, in the brand's time zone, at a minute of the hour after 9:00 of its own: set again as
        // it is, it goes on as it was.
        Context.Schedules.Set("digest", "H 9 * * MON-FRI", "Europe/Amsterdam");
        return ValueTask.CompletedTask;
    }

    public ValueTask HandleAsync(ReplyReceived reply, EventContext context)
    {
        Context.Schedules.Cancel($"reply/{reply.PostId}");
        return ValueTask.CompletedTask;
    }

    public ValueTask HandleAsync(ScheduleTriggered triggered, EventContext context)
    {
        if (triggered.Name == "digest")
        {
            // The posts since the digest before, which is when this schedule last triggered.
            context.Publish(new DigestRequested(Since: triggered.Previous ?? triggered.Occurrence.AddDays(-1)));
        }
        else if (triggered.Name.StartsWith("reply/", StringComparison.Ordinal))
        {
            context.Publish(new ReplyOverdue(triggered.Name["reply/".Length..]));
        }

        return ValueTask.CompletedTask;
    }
}
```

- **In a handler.** `Set` and `Cancel` stage their change in the event that the agent handles, as `Publish` stages an event: it commits when the handler returns, with its state changes and its events, and not at all if it throws. Outside an event's handler, and in a request's, which only reads, they throw.
- **By name.** A name is unique in its agent: at most 256 characters, none of them control characters, and no surrogate without its pair, as a name cut short in an emoji has. Names are compared ordinally, so `josé` in its two Unicode forms names two schedules.
- **Replacing.** Setting a name again replaces its schedule with a new one, whose occurrences start afresh: the earlier one's that haven't been handled are discarded, and the new one's first has no `Previous`. A cron schedule set again with its expression and time zone isn't new, though: it goes on as it was, so a handler can set the schedule that it needs whenever it runs, as the one above does. `Cancel` removes a schedule, returning whether there was one.
- **A one-shot schedule**, `Set(name, at)`, triggers once, at a time on the agent's clock; one that has passed triggers at once. It's done in the turn that handles its occurrence, which can set it again.
- **A cron schedule**, `Set(name, cron, timeZone)`, triggers at each occurrence of the expression, from the first after now, in the time zone, or UTC without one ([cron schedules](#cron-schedules)). It recurs until it's cancelled or replaced.
- **Reading.** `TryGet`, `Count` and enumerating, in the order of their names, give each schedule's next time, when it last triggered, a cron schedule's expression and time zone, and whether its class declares it. A handler sees what it staged; a request sees what the agent's handled events left.
- **The class handles the occurrences.** An agent class with schedules implements `IHandle<ScheduleTriggered>`, or handles every event with `IHandle<AgentEvent>`: setting a schedule otherwise throws, rather than dead-lettering each occurrence. The Oagents source generator registers the event type in an assembly whose agents handle it ([event types](#the-event)).

A schedule that every agent of the class has, such as the digest above, the class can declare instead.

## Declaring schedules

```csharp
[Agent("community-manager")]
[Schedule("digest", "H 9 * * MON-FRI", TimeZone = "Europe/Amsterdam")]
public sealed class CommunityManagerAgent(AgentContext context) : Agent(context), IHandle<ScheduleTriggered>
{
    public ValueTask HandleAsync(ScheduleTriggered triggered, EventContext context)
    {
        if (triggered.Name == "digest")
        {
            context.Publish(new DigestRequested(Since: triggered.Previous ?? triggered.Occurrence.AddDays(-1)));
        }

        return ValueTask.CompletedTask;
    }
}
```

- **A cron schedule, by name**, with its expression, and its time zone unless it's UTC, as `Set(name, cron, timeZone)` takes them ([cron schedules](#cron-schedules)): `H` stands for values of each agent's own, so that the class's agents don't all wake at once. The Oagents source generator registers it with the assembly's other declarations; `OagentsOptions.AddSchedule` declares one in code, for an agent type whose class the generator doesn't build.
- **Every agent of the class, from its first activation.** An agent has its class's schedules from the first time it activates, for whatever reason: an event, a request, a call. An agent exists once something addresses it, so one that nothing has addressed has none: a singleton agent, such as a brand's community manager, starts its schedules with its first event.
- **As the release that it runs declares them.** Each time an agent activates, its schedules follow its class's declarations. One that the class declares as the agent has it goes on as it was. One that the agent doesn't have, or has with another expression or time zone, starts afresh, from its first occurrence after now, and the occurrences of the one before it are discarded. One that the class no longer declares is removed, as if cancelled. So a deployment changes each agent's schedules as the agent next activates; until then, it keeps those that the release before left it, which wake it. While a deployment rolls, an agent that activates in both releases' silos follows each in turn.
- **The class's, not its handlers'.** A handler reads a declared schedule as any other, and `AgentSchedule.Declared` says which it is; setting or cancelling it throws. A schedule of the name that a handler set before the class declared it is the class's from then on: as it was, if it has the declared expression and time zone, and afresh otherwise.
- **Caused by no event.** Its occurrences carry no correlation, tenant, session or actor, so the events that their handler publishes from payloads start a conversation of their own, in no tenant: an agent of one tenant publishes them in their envelopes, with its tenant (`AgentEvent.TenantId`).
- **Checked as the code compiles, and as the runtime starts.** The analyzers report a `[Schedule]` on a class that isn't an agent class ([OAG0025](diagnostics.md#oag0025)), a name that a class declares twice ([OAG0026](diagnostics.md#oag0026)), a name or an expression's form that the runtime refuses ([OAG0027](diagnostics.md#oag0027), [OAG0028](diagnostics.md#oag0028)), and a class that doesn't handle the occurrences, whose agents wouldn't activate ([OAG0029](diagnostics.md#oag0029)). The runtime reads each expression as it starts, and refuses one that Cronos doesn't read, or that never occurs for some of the class's agents, as `0 0 31 H *` doesn't for those whose `H` is a month without a 31st day; a silo doesn't start in a time zone that it doesn't know, since its agents couldn't work out the occurrences. A client, which runs no agents, doesn't check.

## Occurrences

Each occurrence is an event that the runtime sends the agent from the agent's own source: `ScheduleTriggered`, with the schedule's name, when the occurrence was due, and when the schedule triggered before it, if it has since it was set. It's caused by the event whose handler set the schedule (`causationid`), and carries that event's correlation, tenant, session and actor, so the events that its handler publishes stay in the tenant, and in the conversation.

- **Handled as any event.** The agent handles it in a turn of its own. If the handler throws, the runtime retries it, as the agent's retry policy says, and dead-letters it once the attempts run out, or at once for a `PermanentFailureException`: a one-shot schedule is done then, in the dead letter's journal write.
- **Cancelled is cancelled.** Once the turn that cancels or replaces a schedule commits, the agent handles none of the occurrences of what it replaced, even one that triggered already and waits in the agent's inbox, or a retry of one whose handler threw: the runtime discards them (`oagents.schedule.occurrences`, `discarded`). A deadline that a reply cancels doesn't fire after the reply, however close they came. Only an operator's redrive of an occurrence's dead letter has it handled whatever became of its schedule ([dead letters](#how-it-works)).
- **Order.** A schedule's occurrences come in order, but for a retry, which comes after later ones; those of schedules that come due together come in no particular order, as an agent's events do. `Occurrence` tells them apart.

### Missed occurrences

An occurrence that comes due while its agent can't run, such as while its cluster is down, triggers once the agent can. A cron schedule then triggers for its latest occurrence that's due, and skips those before it (log 1010): a digest that was due on three mornings while the cluster was down triggers once, the morning it's back, with `Previous` the morning of the digest before. A one-shot schedule triggers late. Either way, the next occurrence is the first after now.

## Cron schedules

An expression has five fields, from the minute to the day of the week, or six, with the second first; or it's a macro. Oagents reads them with [Cronos](https://github.com/HangfireIO/Cronos), whose syntax is Vixie cron's:

| Field | Values | Also |
|---|---|---|
| Second (with six fields) | 0–59 | `*`, lists `1,5`, ranges `1-5`, steps `*/10`, `H` |
| Minute | 0–59 | as the second |
| Hour | 0–23 | as the second; reversed ranges, such as `22-02` |
| Day of the month | 1–31 | `L` (the last), `W` (the nearest weekday), `?` |
| Month | 1–12, `JAN`–`DEC` | reversed ranges, such as `NOV-FEB` |
| Day of the week | 0–7 (0 and 7 are Sunday), `SUN`–`SAT` | `L`, `#` (the third Friday: `FRI#3`), `?` |

The macros are `@yearly` (or `@annually`), `@monthly`, `@weekly`, `@daily` (or `@midnight`), `@hourly`, `@every_minute` and `@every_second`. An expression that never occurs, such as February 30th, is refused.

- **Jitter, with `H`.** `H` in a field stands for a value of the field's own for each agent and schedule, the same every time: `H 9 * * *` is once a day, at a minute of the hour after 9:00 that's each agent's own. A schedule that a million agents share doesn't wake them all at once. The value comes from the SHA-256 of the agent's id and the schedule's name, so every silo picks the same; a macro keeps its fixed time, and only an uppercase `H` is jitter.
- **Time zones** are named by their IANA id, such as `Europe/Amsterdam`, and the process must know them: give container images the time zone database, such as the `tzdata` package, which .NET's chiseled images leave out. Setting a schedule in a time zone that the process doesn't know throws; a silo that doesn't know a schedule's time zone, such as one of an image without the database, logs an error (1012) and tries again a minute later, while the schedule waits.
- **Daylight saving time** skips and repeats local times. Oagents follows Vixie cron, as Cronos does:

| Where daylight saving time | A fixed time, such as `30 2 * * *` | An interval, with `*`, a range or a step in its second, minute or hour |
|---|---|---|
| Skips local times, as clocks go forward | occurs as the gap ends: at 03:00, the night Amsterdam goes from 02:00 to 03:00 | goes on from the gap's end |
| Repeats local times, as clocks go back | occurs once, the first time | occurs both times |

So a daily schedule triggers once a day, whatever the clocks do, and an interval keeps its pace. Half-hour transitions, such as Lord Howe Island's, follow the same rules.

## How it works

- **Journaled with the agent's state**, in `oagents.schedules`: each schedule's setting, when it's next due and when it last triggered, a cron schedule's expression and time zone, and what its occurrences carry of the event that set it; and in `oagents.schedules.wake-ups`, the wake-ups that the agent sent itself. Their schemas are recorded with Oagents' own ([journals](journals.md#the-schemas-of-agents-state)).
- **Declared schedules** are marked as the class's in `oagents.schedules`, so that a release that no longer declares one removes it, as it does any schedule that no event caused, which only a class declares. As the agent activates, once its inbox has started and what it dead-lettered is dealt with, as below, the agent sets them as its class declares them, and writes its journal at once if that changed anything, as on its first activation, or the first after a deployment that changes them: their wake-up is durable before the agent handles anything.
- **One wake-up for all of an agent's schedules.** The agent sends itself a message, due when its first schedule is, which its inbox keeps until then: Durable Jobs wakes the agent for it, even if it's deactivated, or its silo crashed. The wake-up triggers the schedules that are due, at most 100 in a journal write, the rest in the next, and sends the next wake-up, for the first schedule that's due after them. So an agent's schedules take one place in its inbox, however many it has. A schedule put off, such as a deadline that each event moves a day later, needs no wake-up of its own: the one for its earlier time wakes the agent, and moves on. One brought forward sends another.
- **Discarding.** Each occurrence's event carries its schedule's name and setting in a header, which a retry's copy keeps: the agent handles it only if the schedule still has that setting. A redrive's copy drops the header, so it's handled as the operator asked.
- **What the inbox dead-letters.** As it starts, an inbox dead-letters a message whose attempts activations cut short for six hours, stopping without recording them (`InboxRetryTimeout`): such as an occurrence whose handler never returns while silos crash under it, or the wake-up, while the agent's turns keep failing after they change its state. As the agent activates, once its inbox has started, it sends itself a wake-up that the inbox dead-lettered again, and a one-shot schedule whose occurrence the inbox dead-lettered is done, as if the agent had dead-lettered it; a cron schedule goes on.
- **The journal tap** gets each occurrence, as it gets the events that agents send themselves.
- **What it costs.** Each occurrence is two messages in the agent's journal, the wake-up and the event, and, with the tap, a delivery to it. Declared schedules cost each agent a journal write as it first activates, and as it first activates in a release that declares them otherwise; other activations write nothing for them.

## Observability

| Signal | What it says |
|---|---|
| `oagents.schedule.occurrences` | Occurrences by agent type and outcome: `triggered`, when the runtime sent the agent the occurrence's event, or `discarded`, when the agent cancelled or replaced the schedule before it handled it. |
| Log 1010 (warning) | A cron schedule triggered late, for its latest occurrence that's due, and skipped those before it. |
| Log 1011 (information) | A cron schedule triggered its last occurrence: its expression has none after it. |
| Log 1012 (error) | A silo couldn't work out a schedule's occurrences, such as in a time zone that it doesn't know, and tries again a minute later. |
| Log 1013 (debug) | An occurrence was discarded, since its schedule was cancelled or replaced. |
| Log 1014 (debug) | An agent set a schedule that its class declares, afresh: on its first activation, or once its class declared it otherwise. |
| Log 1015 (debug) | An agent removed a schedule that its class no longer declares. |
| Log 1016 (warning) | A schedule that an agent's class declares has no occurrence for the agent, with the values that `H` stands for in it, so it never triggers. |

The occurrences' events also count as the agent's other events do, in `oagents.events.handled`, `oagents.handler.duration` and `oagents.events.age`.

## Testing schedules

The test cluster's fake clock, `UseFakeTime`, is the agents' clock: a schedule triggers once the test advances the clock to its time, and never before ([testing](testing.md)).

```csharp
await using var cluster = await new OagentsTestClusterBuilder().UseFakeTime().StartAsync();
await cluster.Agents.SendAsync(new AgentId("community-manager", "contoso"), new PostPublished("p-1"));

await cluster.AdvanceTimeAsync(TimeSpan.FromHours(23));   // the reply's deadline hasn't come yet
await cluster.AdvanceTimeAsync(TimeSpan.FromHours(2));    // now it has
```

Advancing the clock past several occurrences of a cron schedule at once triggers it once, for the latest, as an outage would: advance it to each occurrence to see each. A declared schedule starts from the agent's activation, by the fake clock: activate the agent, such as with its first event, before advancing the clock to its occurrences.

## The event

`ScheduleTriggered` is the event type `io.oagents.schedule.triggered.v1`, whose JSON contract `OagentsEventsJsonContext` has: `{"name": …, "occurrence": …, "previous": …}`. The Oagents source generator registers it in an assembly whose agents handle it, with that contract, as it registers any payload from another assembly ([event types](event-types.md)); so an application's event types include it, and its schema test records its revisions. Oagents keeps it compatible, and records its revisions in its own tests.

## Rolling back

Schedules need a release that knows them. A release without them has no handler for the wake-ups that its inbox recovers: the agent restarts each time one comes due, until the inbox dead-letters it, six hours later. And it dead-letters the occurrences, as events of a type that it doesn't handle. Rolled forward again, a release with schedules sends a wake-up that the inbox dead-lettered again as the agent next activates; but an agent that only its schedules wake waits until something else does, such as an event, a request, or an operator listing its dead letters. So once agents have schedules, roll back only to releases that have them.

A release with schedules but without declared ones keeps an agent's declared schedules as if its handlers had set them: they go on, and it drops their mark as it writes them again, such as each time they trigger. Rolled forward again, a release that declares them makes them the class's again, as they are; and one that doesn't removes them all the same, since no event caused them, which a schedule that a handler set always has.

## What's next

- **Declared schedules of declarative agents** (P4): `spec.schedule`, which every agent of a definition keeps, as every agent of a class keeps its `[Schedule]`s.
- **Deadlines in durable code** (P2-03): a durable task waits with `DelayUntil`, and races its deadline against what it waits for.
- **Budgets** (P2-09): turns, tokens, cost and time, per agent, session and tenant.
