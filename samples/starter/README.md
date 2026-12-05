# Oagents starter

A small Oagents app that runs locally with one command, on [Aspire](https://aspire.dev): Redis and NATS in containers, two Orleans silos that host the agents, an API, and the Aspire dashboard. A starting point for an app of your own; `dotnet new` templates will come from it (PX-04).

| Project | What it is |
|---|---|
| `Starter.AppHost` | The Aspire AppHost, on [`Oagents.Aspire.Hosting`](../../src/Oagents.Aspire.Hosting): Redis for the cluster's membership and the agents' journals, NATS for the ephemeral topic, two silos, and the API. |
| `Starter.Agents` | The agents and events: a greeter, one for each name, which counts its greetings in its journaled state, and publishes each greeting on an ephemeral topic. |
| `Starter.Silo` | An Orleans silo that hosts the agents. |
| `Starter.Api` | An Orleans client: `POST /greetings/{name}` asks the greeter of a name to greet it, and `GET /greetings` streams the greetings as server-sent events. |
| `Starter.ServiceDefaults` | OpenTelemetry for the dashboard, Orleans' and Oagents' instruments included, and health checks. |
| `tests/Starter.Tests` | Starts the AppHost, greets, and stops each silo in turn while the count goes on. It runs with `OAGENTS_ASPIRE=1`, with Docker. |

## Run it

You need the .NET 11 SDK, Docker, and the [Aspire CLI](https://get.aspire.dev) 17. From this directory:

```bash
aspire run
```

Then watch the greetings in one terminal, and ask for some in another:

```bash
curl -N http://localhost:5290/greetings
curl -X POST http://localhost:5290/greetings/ada
```

Stop a silo from the dashboard, and greet again: the other silo takes the greeter over from its journal, and the count goes on.

See [Running Oagents locally with Aspire](../../docs/vnext/aspire.md) for how the AppHost and the services fit together.
