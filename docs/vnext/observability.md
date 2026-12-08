# Observability

> **Status:** v0.2 · **Date:** 2026-12-08 · Oagents' spans and metrics, and Orleans', for OpenTelemetry: traces that follow each chain of events across its agents, from the request that started it, metrics by agent type and event type, which Prometheus reads, and logs that carry their traces (P1-11); v0.2 points to the chaos test (P1-15)
> **Companions:** [`02-design-plan.md`](02-design-plan.md) §10 (observability) · [`aspire.md`](aspire.md) (the dashboard) · [`testing.md`](testing.md) (recording measurements in tests) · [`policies.md`](policies.md#observability) (interceptions) · [`streams.md`](streams.md) · [`performance-baseline.md`](performance-baseline.md#8-telemetry-p1-11) (what spans cost) · [`03-implementation-plan.md`](03-implementation-plan.md) (P1-11)

Oagents reports on an activity source and a meter, both named `Oagents.Runtime`, which `OagentsTelemetry.ActivitySourceName` and `OagentsTelemetry.MeterName` name. It doesn't depend on OpenTelemetry's SDK: an application's OpenTelemetry configuration adds them by name, as it does Orleans', and exports them where it likes, such as to the Aspire dashboard, or to an OpenTelemetry Collector that forwards metrics to Prometheus and traces to Tempo.

## Turning it on

In every silo and client:

```csharp
builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing.AddSource(OagentsTelemetry.ActivitySourceName))
    .WithMetrics(metrics => metrics.AddMeter(OagentsTelemetry.MeterName, "Microsoft.Orleans"))
    .UseOtlpExporter();
```

The samples' service defaults ([marketing](../../samples/marketing/src/Marketing.ServiceDefaults/ServiceDefaults.cs), [starter](../../samples/starter/Starter.ServiceDefaults/ServiceDefaults.cs)) add these, ASP.NET Core's and Orleans' sources, and logs. Without a listener, Oagents creates no spans, and each event carries on the trace context of the event that caused it, as it always has, so a context that came in with an event still goes through.

## Traces

### Spans

| Span | Kind | `messaging.operation.type` | When |
|---|---|---|---|
| `oagents.publish {event type}` | Producer | `create` in an agent's turn, `send` in a client | An agent's handler or a client publishes an event on its topic |
| `oagents.send {event type}` | Producer | `create` in an agent's turn, `send` in a client | An agent's handler or a client sends an event to one agent; an agent's `Schedule` sends it to itself |
| `oagents.ask {request type}` | Client | `send` | An agent's handler, of an event or a request, or a client asks an agent |
| `oagents.handle {agent type} {event type}` | Consumer | `process` | An agent handles an event: one span for each attempt, from its interceptors to its turn's commit |
| `oagents.answer {agent type} {request type}` | Server | `process` | An agent answers a request, from its interceptors to its handler's answer |

An agent's turn creates the events that it publishes and sends, which go when it commits, so their spans end where the handler stages them; a client's spans end once the event is delivered, to every receiving agent's inbox, or to its stream or ephemeral transport. The runtime's own agents, which carry stream topics' events between the cluster and the stream, and the journal tap's, have no spans, nor do a schedule's occurrences that the agent cancelled before it got them, events of ordered topics while their agent holds them, or after it gave up on them, or deliveries that aren't events in the CloudEvents format.

### How a trace follows events

The trace context travels in each event's CloudEvents `traceparent` and `tracestate`, through outboxes, inboxes, streams and ephemeral topics, as OpenTelemetry's messaging conventions have it with a message's creation context as its processing's parent:

- **An event that the runtime creates from a payload** carries the span that publishes or sends it, or else the current span, as an ASP.NET Core request's in a client; or else, in an agent's turn, the context of the event that caused it. Its trace state goes with it where an event's attribute can carry it: one that's empty, as OpenTelemetry leaves a request's that isn't valid, or that has characters that W3C's doesn't is left out, and the tabs that W3C allows between its members become spaces.
- **An event passed in its envelope** is never changed: its bytes stand for its identity, which an agent that sends it again must keep. It keeps its own context, which its publish's or send's span links to.
- **The span of an event's handling** is a child of the event's context, and links to it. So the events that a chain of agents' turns cause are one trace, from the request that started it, which branches where an event goes to several agents: each subscriber's handling is a child of the one publish's span. A request's answer is its ask's child, in the same way.
- **Each attempt** at an event is a span of its own, with the same parent: a retry, the handling that a restart contains, and a redrive, however much later.
- **A delayed event,** which an agent schedules for itself, joins its trace when it's handled; **a schedule's occurrences** carry no context, so each starts a trace of its own, and a cron schedule doesn't make one trace that grows for ever.

The marketing sample's golden scenario is one trace of 36 spans in the Aspire dashboard, from the API's request through its five agents (abridged):

```text
api   POST /api/campaigns
api     oagents.publish com.contoso.marketing.campaign.requested.v1
api       IMessagingExtension/DeliverAsync                         Orleans' call, to each subscriber's inbox
silo      oagents.handle campaign-board com.contoso.marketing.campaign.requested.v1
silo      oagents.handle writer com.contoso.marketing.campaign.requested.v1
silo        oagents.publish com.contoso.marketing.article.drafted.v1
silo          oagents.handle auditor com.contoso.marketing.article.drafted.v1
silo            oagents.publish com.contoso.marketing.article.audited.v1
silo              oagents.handle writer com.contoso.marketing.article.audited.v1
silo                ...
silo                        oagents.handle community-manager com.contoso.marketing.article.finalized.v1
silo                        oagents.handle graphic-designer com.contoso.marketing.article.finalized.v1
```

### Attributes

| Attribute | Value |
|---|---|
| `messaging.system` | `oagents` |
| `messaging.operation.name` | `publish`, `send`, `ask`, `handle` or `answer` |
| `messaging.operation.type` | `create`, `send` or `process`, as in the table above |
| `messaging.destination.name` | The event type, or the request type |
| `messaging.message.id` | The event's or the request's id |
| `messaging.message.conversation_id` | Its correlation id |
| `oagents.agent.type`, `oagents.agent.key` | The span's own agent: the one that publishes, sends or asks, none for a client, or the one that handles or answers |
| `oagents.target.type`, `oagents.target.key` | The agent that an event is sent to, or a request asked of |
| `oagents.event.type` or `oagents.request.type` | The event type, or the request type |
| `oagents.event.source` | The event's source, which with its id identifies it |
| `oagents.tenant.id` | Its tenant, if it has one |
| `oagents.attempt` | The handling's attempt, from 1 |
| `oagents.outcome` | How the operation ended, below |
| `oagents.dead_letter.reason` | Why a handling dead-lettered its event: `permanent`, `attempts_exhausted`, `no_handler`, `denied` or `unreadable` |
| `error.type` | Where an operation failed: the exception's type, or else the outcome or the dead letter's reason |

The attributes that samplers see, as a span starts, are `messaging.system`, the operation's name and type, the destination, and `oagents.agent.type`, where the span has an agent of its own: so a sampler can keep one agent type's traces, or drop them.

### Outcomes and errors

- **Handling:** `completed`, or `dropped` by an interceptor, with no error; `retried`, `dead_lettered`, and `restarted`, where the turn failed after its handler changed state, or as it committed, so the agent restarts to discard it, and contains the failure after its recovery, which is another span: errors, with the exception where one failed the attempt.
- **Answer:** `answered`, `no_handler`, `unreadable`, `denied`, `failed`, `unavailable` or `cancelled`, as `oagents.requests.answered` counts them. As a gRPC server's span does, it's an error where the agent couldn't answer: `failed`, `unavailable` and `no_handler`, with the exception where its handler threw; not where the request was at fault, or its asker cancelled it.
- **Publish, send and ask:** an error with the exception where the operation threw, as where a policy denied it or the runtime refused to stage it; `dropped` where an interceptor dropped it. An ask's outcome is `answered`, or why not, as its `AgentRequestException` says.

### Orleans' spans

Orleans' activity sources add what Orleans does: `Microsoft.Orleans.Application` and `Microsoft.Orleans.Runtime` its grain calls, with `AddActivityPropagation()`, or `Orleans:EnableDistributedTracing`, which Aspire's Orleans integration, and so Oagents', sets by default; `Microsoft.Orleans.Lifecycle` activations; `Microsoft.Orleans.Storage` journal writes; and `Microsoft.Orleans.DurableJobs` durable jobs.

- **Grain calls** in a client's publish, send and ask, its deliveries to inboxes and its asks, are children of their Oagents span, as above. But Orleans' calls of its own, and Oagents' background ones, make small traces of their own: every process's long poll of the subscription registry (`ISubscriptionRegistry/WaitForChangeAsync`) every 2 seconds, timers, membership pings and statistics. In the Aspire dashboard, filter the traces by name or resource, or leave Orleans' sources out; in production, the Collector's tail sampling drops them (P5-08).
- **Journal writes** (`journal append`, with `orleans.journal.operation`) aren't children of the handling: the inbox commits a turn's state, events and completion with its next journal write, after the handler returns, and batches several turns' and deliveries' in one write, which Orleans.Durable runs with no context. So Orleans' storage spans and its `orleans-journaling-*` metrics, below, are the journal writes' signals, rather than a span of Oagents' ([upstream](#upstream)).

## Metrics

### Oagents'

On the `Oagents.Runtime` meter, labeled by agent type and event type, which Orleans' metrics can't do for a declarative agent, whose grain type is the same for every agent type. An event type label is the type of what reached the agent, so an agent that's sent events of many types, or handles every event (`IHandle<AgentEvent>`), labels them all.

| Instrument | Kind, unit | Labels (`oagents.`) | What |
|---|---|---|---|
| `oagents.events.published` | Counter, `{event}` | `agent.type` (none for a client), `event.type`, `operation` (`publish` or `send`) | Events that agents' turns committed, those that an agent sends itself included, and clients delivered: each once, however many agents get it, and however often a turn stages it |
| `oagents.events.handled` | Counter, `{event}` | `agent.type`, `event.type`, `outcome` (`completed`, `retried`, `dropped` or `dead_lettered`), `dead_letter.reason` | Events whose handling ended, by how |
| `oagents.handler.duration` | Histogram, `s` | `agent.type`, `event.type` | How long handlers took, 5 ms to 5 minutes |
| `oagents.events.age` | Histogram, `s` | `agent.type`, `event.type` | How long events waited in their agent's inbox, from when they were due, 5 ms to an hour |
| `oagents.events.upcast` | Counter, `{event}` | `agent.type`, `event.type`, `event.upcast_to` | Events handled as a later version of their type |
| `oagents.client.backpressure_retries` | Counter, `{retry}` | `agent.type` | Clients' deliveries that a full inbox turned away, to retry |
| `oagents.dead_letters.operations` | Counter, `{operation}` | `agent.type`, `operation` (`redrive` or `discard`) | Dead letters redriven or discarded |
| `oagents.ordered.held` | Gauge, `{event}` | `agent.type` | Events of ordered topics that active agents hold |
| `oagents.ordered.gap_age` | Gauge, `s` | `agent.type` | How long the oldest gap in an agent type's ordered topics has waited |
| `oagents.ordered.gaps` | Counter, `{gap}` | `agent.type`, `outcome` (`filled` or `timed_out`) | Gaps in ordered topics that closed |
| `oagents.ephemeral.published` | Counter, `{event}` | `event.type` | Events of ephemeral topics handed to their transport |
| `oagents.ephemeral.dropped` | Counter, `{event}` | `ephemeral.stage`, `ephemeral.reason`, `event.type` | Events of ephemeral topics dropped as they were published, dispatched or watched |
| `oagents.requests.answered` | Counter, `{request}` | `agent.type`, `request.type`, `outcome` | Requests that agents took up, by how it ended |
| `oagents.request.duration` | Histogram, `s` | `agent.type`, `request.type`, `outcome` | How long agents took to answer, from the request's arrival |
| `oagents.request.wait` | Histogram, `s` | `agent.type`, `request.type` | How long requests waited for their agent's turn |
| `oagents.requests.overdue` | Up-down counter, `{request}` | `agent.type`, `request.type` | Request handlers that run on after their requests gave up on them |
| `oagents.schedule.occurrences` | Counter, `{occurrence}` | `agent.type`, `outcome` (`triggered` or `discarded`) | Occurrences of agents' schedules |
| `oagents.interceptions` | Counter, `{operation}` | `operation`, `interception.decision`, `interception.by`, `agent.type`, `event.type` | Operations that interceptors and policies replaced, dropped or denied |
| `oagents.state.migrated` | Counter, `{activation}` | `agent.type`, `state.from_version`, `state.to_version` | Activations that migrated their agent's state |
| `oagents.state.refused` | Counter, `{activation}` | `agent.type` | Activations refused for state that a later release wrote |

### Orleans'

On the `Microsoft.Orleans` meter, labeled by `grain_type`, which is `oagents.agent.{agent type}` for an agent class's agents:

- **Inboxes and outboxes:** `orleans-messaging-inbox-depth`, the inbox's messages received and processed and how long it took to process them; `orleans-messaging-outbox-depth`, its messages sent and delivered, and how long deliveries took.
- **Activations:** `orleans-grains`, `orleans-catalog-activations`, and those created and destroyed.
- **Journals,** by operation and status: `orleans-journaling-state-write-duration`, its storage's operations, bytes and their duration, and recoveries.
- **Durable jobs,** the clock of retries, schedules and inboxes: jobs scheduled, and shards processed.

### In Prometheus

Prometheus's OTLP receiver, or the Collector's Prometheus exporter, writes OpenTelemetry's names as Prometheus's: dots and dashes become underscores, counters end in `_total` and units in their name, so `oagents.events.handled` is `oagents_events_handled_total`, `oagents.handler.duration` is `oagents_handler_duration_seconds_bucket`, `_sum` and `_count`, and `orleans-messaging-inbox-depth` is `orleans_messaging_inbox_depth`. Labels are written alike, as `oagents_agent_type`. The service's name and instance are each series' `job` and `instance`, and the rest of its resource is `target_info`'s.

```promql
# Events dead-lettered in the last 5 minutes, by agent type and reason.
sum by (oagents_agent_type, oagents_dead_letter_reason) (increase(oagents_events_handled_total{oagents_outcome="dead_lettered"}[5m]))

# Handlers' 95th percentile, by agent type.
histogram_quantile(0.95, sum by (oagents_agent_type, le) (rate(oagents_handler_duration_seconds_bucket[5m])))
```

`PrometheusTests` push a silo's metrics to Prometheus's OTLP receiver and read them back: with `OAGENTS_PROMETHEUS_URL` set to a Prometheus started with `--web.enable-otlp-receiver`, as CI does.

## Logs

Each agent has a logger, `AgentContext.Logger`, of category `Oagents.Agents.{agent type}`, which the runtime also logs to what concerns the agent, such as its retries and dead letters; the runtime's other components log under their own types' names. Within a handler, of an event or a request, its span is current, so OpenTelemetry's logging stamps each record that the handling logs with its trace and span, the runtime's too: in the Aspire dashboard, a trace's span lists its logs.

## In the Aspire dashboard

Run the marketing sample's AppHost, and send a brief: its trace starts with `POST /api/campaigns`, at the API. Its waterfall labels messaging spans with their attributes, `MSG oagents {operation} {destination}`, and each span's details show its name, with the agent type; Aspire 17.0's dashboard reads the operation from the earlier `messaging.operation` only, so it leaves the operation out. The Aspire CLI reads the dashboard's telemetry too: `aspire otel traces --search POST`, and `aspire otel spans`.

## What it costs

In memory, where a delivery costs least, recording every span costs 6 to 13 % of a client's deliveries a second to agents, and a listener that samples none, nothing measurable ([baseline](performance-baseline.md#8-telemetry-p1-11)). Without a listener, each operation checks that there's none, and creates no span.

## Semantic conventions

Oagents' spans follow OpenTelemetry's semantic conventions for messaging spans, of [v1.45.0](https://github.com/open-telemetry/semantic-conventions/tree/v1.45.0/docs/messaging), still in development, which `OagentsActivities` maps in one place: but for their names, which are the design plan's, `oagents.{operation}` and the destination. The AI layer's spans and metrics (P2) will follow the GenAI conventions of [`semantic-conventions-genai` v0.1.0](https://github.com/open-telemetry/semantic-conventions-genai/tree/v0.1.0), mapped in one place too, and upgraded deliberately (design plan §10): `invoke_agent` and `execute_tool` spans in an agent's handling, and token usage.

## Upstream

P1-11 found a question for Orleans.Durable, which P0-10 files with the spikes' issues:

1. **An inbox's journal write runs with no trace context.** The inbox commits what its handlers' turns did with its next journal write, after they return, and batches several turns' and deliveries' in one: the write's span starts a trace of its own, and nothing says which turns it committed, or when. Running the write under the context of a message that it commits, linking the others', or a callback once a message's outcome is durable, would let Oagents trace each turn's commit, as the design plan's `oagents.journal.write`.

## What's next

- **The AI layer** (P2): GenAI spans and metrics, of models, tools and agents, under the handling that calls them, and `gen_ai.conversation.id` from the session.
- **The pipeline** (P5-08): the OpenTelemetry Collector, with tail sampling and redaction, Grafana's dashboards and Prometheus's alerts, as spike S4 ran its metrics leg.
- **Chaos:** [the chaos test](chaos.md) (P1-15) checks what the agents applied, in their state, and their dead letters, rather than these metrics, whose last increments a killed silo loses; reading them while it disrupts silos comes with the chart's dashboards and alerts (P5-08, P5-09).
