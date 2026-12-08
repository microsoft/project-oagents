# Running Oagents locally with Aspire

> **Status:** v0.4 · **Date:** 2026-12-08 · the Aspire hosting integration and the starter app (P1-13); v0.2 adds the marketing sample's AppHost (PM-02); v0.3 its front end (PM-02); v0.4 Oagents' traces (P1-11)
> **Companions:** [`02-design-plan.md`](02-design-plan.md) §9.5 (local and CI) · [`streams.md`](streams.md) (the NATS transports) · [`observability.md`](observability.md) (traces and metrics) · [`03-implementation-plan.md`](03-implementation-plan.md) (P1-13)

`Oagents.Aspire.Hosting` runs an Oagents cluster from an [Aspire](https://aspire.dev) AppHost, with one command:

- the stores that the silos share: Redis for the cluster's membership and the agents' journals, which Durable Jobs keep their schedules in too;
- NATS, for stream topics, ephemeral topics and the journal tap;
- the silos, which host the agents, in as many replicas as the AppHost asks for;
- the clients, which publish and send events, and watch ephemeral topics, such as an API;
- the Aspire dashboard, with every service's traces, metrics and logs.

It builds on Aspire's Orleans integration, `Aspire.Hosting.Orleans`, and adds what Oagents needs: the journals' provider, which Orleans 10 configures as it does the membership, NATS' connection, and the order in which the services start.

The [starter](../../samples/starter) is a complete app on it: an AppHost, two silos, an API, and a greeter agent. So is the [marketing sample](../../samples/marketing) from stage 1, whose acceptance tests run its scenarios on its AppHost with `MARKETING_TARGET=Aspire`.

## Running the starter

You need the .NET 11 SDK, Docker, and the [Aspire CLI](https://get.aspire.dev) 17. Then, from `samples/starter`:

```bash
aspire run
```

The CLI builds the AppHost and starts Redis and NATS in containers, two silos and the API, and prints the dashboard's address. `dotnet run --project Starter.AppHost` does the same, through the CLI: where none is installed, the AppHost's build fetches the one that matches it, with `dnx`.

Watch the greetings, then ask for some, from another terminal:

```bash
curl -N http://localhost:5290/greetings
curl -X POST http://localhost:5290/greetings/ada
curl -X POST http://localhost:5290/greetings/ada
```

```text
event: ready
data: watching

event: greeted
data: {"name":"ada","count":1,"message":"Hello, ada, for the first time!"}

event: greeted
data: {"name":"ada","count":2,"message":"Hello, ada, for the 2nd time!"}
```

The greeter counts its greetings in its journal, in Redis: stop either silo from the dashboard, and the other takes the greeter over, and goes on counting. Redis and NATS live as long as the AppHost does, so a new run starts from nothing: give them data volumes and a persistent lifetime to keep their data between runs.

## The AppHost

```csharp
var builder = DistributedApplication.CreateBuilder(args);

var redis = builder.AddRedis("redis");
var nats = builder.AddNats("nats").WithJetStream();

var oagents = builder.AddOagents("starter")
    .WithClustering(redis)
    .WithJournals(redis)
    .WithNats(nats);

var silo = builder.AddDotnetProject("silo", "../Starter.Silo/Starter.Silo.csproj")
    .WithReference(oagents)
    .WithReplicas(2)
    .WithHttpHealthCheck("/health");

builder.AddDotnetProject("api", "../Starter.Api/Starter.Api.csproj")
    .WithReference(oagents.AsClient())
    .WaitFor(silo)
    .WithHttpHealthCheck("/health")
    .WithExternalHttpEndpoints();

builder.Build().Run();
```

An AppHost is a plain SDK project with `Aspire.Hosting.AppHost`, and `Aspire.Hosting.Dotnet` for `AddDotnetProject`, as Aspire 17 has them, plus `Aspire.Hosting.Redis`, `Aspire.Hosting.Nats` and `Oagents.Aspire.Hosting`.

| Method | What it does |
|---|---|
| `AddOagents(name)` | Adds a cluster, and the Orleans service that its silos and clients join, which `cluster.Orleans` exposes for Orleans' own settings. The silos and clients take the cluster's name as theirs, `OagentsOptions.ClusterName`, in their events' sources and NATS' names, so clusters that share NATS keep apart: a DNS subdomain, such as `starter`. |
| `WithClustering(store)` | Keeps the membership in a store, through which silos and clients find each other. Its Orleans provider is inferred from its resource type, as Aspire's Orleans integration does: `Redis` from Redis. A cluster needs one. |
| `WithJournals(store)` | Keeps the agents' journals in a store: their state, inboxes and outboxes, and Durable Jobs' schedules. Its provider is the one that Aspire's Orleans integration sees in it, as for the membership: inferred from its type, or set with `WithOrleansProviderType`, for a store that stands in for another, such as Garnet for Redis. Without journals, the silos configure their journal storage themselves. |
| `WithNats(nats)` | Connects the silos and clients to NATS. Stream topics and the journal tap need JetStream. |
| `WithReference(cluster)` | Makes a project a silo. |
| `WithReference(cluster.AsClient())` | Makes a project a client, hosting no agents. |

What each project gets:

| | Silo | Client |
|---|---|---|
| The cluster's name, `Oagents:ClusterName`, which the runtime takes unless code sets it | ✓ | ✓ |
| Orleans' settings, from Aspire's Orleans integration: `Orleans:ClusterId`, `Orleans:ServiceId`, `Orleans:Clustering` | ✓ | ✓ |
| Its own silo and gateway endpoints, `Orleans:Endpoints:SiloPort` and `GatewayPort` | ✓ | |
| The journals' provider, `Orleans:Journaling:Default:ProviderType`, and the store's name as its `ServiceKey` | ✓ | |
| The connection strings of the stores and NATS, such as `ConnectionStrings:redis` | ✓ | Membership and NATS |
| A start once the stores and NATS are ready | ✓ | ✓ |

A client waits for the stores, not for the silos: in the starter, the API waits for the silo with `WaitFor`, since Orleans' client starts by connecting to a silo's gateway.

## The silos and clients

Orleans reads its settings from the `Orleans` section of the configuration, which the AppHost writes, and resolves each store's client by the name that its `ServiceKey` gives. So a silo registers Redis' client under its resource's name, then adds what configuration can't:

```csharp
var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();
builder.AddKeyedRedisClient("redis");

builder.UseOrleans(silo => silo
    .UseJournaledDurableJobs()
    .UseJsonJournalFormat(GreetingsJsonContext.Default)
    .AddOagents(options => options.AddGreetings())
    .AddNatsEphemeralTopics(nats => nats.Url = builder.Configuration.GetConnectionString("nats")!));
```

- `AddKeyedRedisClient`, from `Aspire.StackExchange.Redis`, is the connection that Orleans' Redis membership and Orleans.Durable's Redis journals both use. They come from `Microsoft.Orleans.Clustering.Redis` and `Microsoft.Orleans.Durable.Redis`.
- `UseJournaledDurableJobs` keeps Durable Jobs' schedules, scheduled events' and redeliveries', in the journals.
- NATS' connection string carries the credentials that Aspire generates for it, which NATS.Net reads from the URL. Oagents' messages give the URL without them.

A client does the same with `UseOrleansClient`, without the journals. The starter's service defaults export Orleans' and Oagents' instruments, `Microsoft.Orleans` and `Oagents.Runtime`, and their traces, to the dashboard, where each chain of events across agents is one trace ([observability](observability.md#in-the-aspire-dashboard)).

## A front end

An AppHost runs a JavaScript front end with `Aspire.Hosting.JavaScript`. The marketing sample's runs its legacy Next.js front end, which reaches the API from the browser:

```csharp
var frontEnd = builder.AddNextJsApp("frontend", "../frontend")
    .WithNpm()                                                       // installs its packages first
    .WithEndpoint("http", endpoint => endpoint.Port = 5302)
    .WithEnvironment("NEXT_PUBLIC_BACKEND_URI", api.GetEndpoint("http"))
    .WaitFor(api)
    .WithExternalHttpEndpoints();
api.WithEnvironment("Marketing__FrontEndOrigin", frontEnd.GetEndpoint("http"));   // the origin that the API's CORS lets in
```

- `AddNextJsApp` runs the app's `dev` script with `-- -p {port}`, so the script runs `next dev` itself: a wrapper whose `-p` means something else, as Refine's CLI's does, fails.
- The page reaches the API at the API's own endpoint, from the front end's origin, which the AppHost gives the API for its CORS policy. In development, the API lets in any local origin too, so the front end can also run on its own, with `npm run dev`.
- The sample's tests leave the front end out, with `Marketing:FrontEnd=false`, since it needs Node.js and its packages, and go through the API's SignalR hub, as the front end does.

## Testing an AppHost

`Aspire.Hosting.Testing` starts an AppHost in a test, as `aspire run` does. The starter's test starts it, greets, then stops each silo in turn and checks that the count goes on. It needs Docker and the Aspire CLI's bundle, so it runs with `OAGENTS_ASPIRE=1`, as CI does.

Two things to know when testing replicas:

- Aspire reaches a project's replicas through one proxy, so their health checks can't tell them apart: one healthy replica answers for all of them. The starter's test waits for each silo's host to log that it started, which it does once its silo has joined the cluster.
- Aspire's waits find a resource by its name, which replicas share. A test tells them apart by their resource ids, as resource commands do.

## Versions

- Aspire 17. Its AppHost SDK, `Aspire.AppHost.Sdk`, is obsolete, so AppHosts use the plain SDK; and an AppHost runs on the Aspire CLI's bundle, DCP and the dashboard, which the CLI installs, or the AppHost's build fetches.
- `Aspire.Hosting.Nats` checks NATS' health with NATS.Net 2.8.2 or later. The AppHost, a process of its own, takes that version with `VersionOverride`; the services keep the one that `Oagents.Streams.Nats` and Orleans' NATS provider are built with.

## Not yet

- The gateway (P2-11), which an AppHost will add as a client.
- Publishing to Kubernetes through `Aspire.Hosting.Kubernetes` (Phase 5), and dashboards in Grafana (P5-08).
- `dotnet new` templates from the starter (PX-04).
