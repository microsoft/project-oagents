# The chaos test

> **Status:** v0.1 · **Date:** 2026-12-08 · agents exchange events on a kind cluster while its silos are updated, scaled in, killed and frozen, and every event takes effect exactly once in every agent it's for, with no dead letters; nightly in CI (P1-15)
> **Companions:** [`02-design-plan.md`](02-design-plan.md) §4.3 (durable messaging) and §12 (testing) · [spike S4's findings](../../spikes/S4-Kubernetes/FINDINGS.md#disruptions) · [`performance-baseline.md`](performance-baseline.md#9-disruptions-on-the-product-p1-15) · [`03-implementation-plan.md`](03-implementation-plan.md) (P1-15, P5-09)

Oagents promises that an event takes effect once in each agent it's for: a handler's changes to its agent's state, and the events it stages, commit with the event's delivery in one journal write, and outboxes and inboxes deliver and recognize each event once, whatever happens to the silos in between (design plan §4.3). The chaos test checks that promise where it's hardest to keep: on Kubernetes, under load, while silos are rolled, drained, killed and frozen. It runs spike S4's disruption scenarios on the product, with Oagents agents where S4 had grains on Orleans' durable messaging.

## The workload

`tests/Oagents.Chaos/Silo` is an Orleans silo for Kubernetes that hosts three agent types:

| Agent type | Key | What it does |
|---|---|---|
| `chaos-source` | A source of a run, such as `r1a2b3c4d-p0` | Asked to advance up to a number, it makes an event of type `io.oagents.chaos.ticked.v1` for each number it hasn't reached: one event, which it sends to every sink of its run and publishes on its topic, whose subject is its key. It tallies the requests it handles, by the driver's numbers for them. The events, its sequence number and that tally commit in the turn's journal write. |
| `chaos-sink` | A sink of a run | Tallies the events that each source sends it. |
| `chaos-ledger` | A source's key | Subscribed to the event type, so it gets the events published with its key as their subject: its source's, which it tallies as a sink does. |

So an event reaches the sinks as one agent sends events to others, and the ledger as one publishes them to whatever subscribes. A tally is what an agent applied of one source's events, in its state: their count, the sum of their numbers and the sum of their squares. A source numbers its events from 1, so n events, each applied once, count n, sum to n(n+1)/2, and their squares to n(n+1)(2n+1)/6: an event missing lowers the count, one applied twice raises it, and both at once change the sums. A tally also keeps the longest that an event took from its source's turn to the agent's, and how many took over a second, which are late.

A run has three sources and ten sinks, and each source numbers 5,000 events, ten in a turn, 80 a second, each with 256 bytes of data: 165,000 deliveries in about a minute, as in spike S4. The silos place agents at random, so that a disruption takes about a third of a run's agents and most events cross silos: Orleans' default placement activates an agent on its caller's silo, which put a run's sinks together with the source that first sent them an event (spike S4).

## The driver

The scenarios drive the agents through an API that every silo serves, with its `IAgentClient`, as an application's API would. Each call reaches whichever ready pod kube-proxy picks.

| Endpoint | What it does |
|---|---|
| `POST /chaos/sources/{source}/advance` | Sends the source the driver's request to advance up to a number, as an event whose id is the request's number, so the same request again is the same event, which the source's inbox accepts once. It answers once the inbox has it. |
| `GET /chaos/sources/{source}/progress?atLeast={n}&below={m}` | Asks the source its number, until it's at least n, or below m, or 20 s have passed. |
| `POST /chaos/report` | Asks each source, sink and ledger of a run what it has, and how many dead letters it keeps. |
| `GET /chaos/cluster` | The membership table. |

The driver numbers its requests to each source from 1, and asks for the next ten events once the source has the last ten, and no sooner than 125 ms after it asked for them: 500 requests a source. A call that fails, it makes again: the request, until the source's inbox has it; then the source's progress, which the source makes on its own, from its inbox. It never repeats a request that an inbox has. A request asks for every number up to its own, so a later one would number the events of one that an inbox lost, or do nothing for one handled twice; the source's tally of its requests shows both.

A source answers from its state, which can be a little ahead of its journal, since the inbox writes a batch of turns at once (design plan §4.3). If its silo fails before the write, its next activation handles those requests again, from its inbox. The driver asks for the source's number below its last answer too, so it sees and records a lower one.

## What's checked

Until every sink and ledger has every event, the scenario reads the run's agents every 2 s, and fails at once on what time can't put right: an agent that keeps a dead letter, a source past the number it was asked for, or with more requests than the driver makes, a tally of more events than its source numbered, a sink's tally of a source not of its run, or a ledger's of a source other than its own. Then every agent of the run must have answered, every source be at 5,000 with requests 1 to 500 each handled once, and every tally be exactly events 1 to 5,000. Without a cluster, tests check these checks on reports made up for them.

## The scenarios

Each starts from three silos, or five for the scale-in, and disrupts them ten seconds into the load.

| Scenario | The disruption |
|---|---|
| Nothing disrupted | None: the control. |
| Rolling update | `kubectl rollout restart`: the silos are replaced one at a time, each draining as it stops. The rollout must end before the sources' last events. |
| Scale-in | From five silos to two: three drain at once. They must have left before the sources' last events. |
| Killed silo process | SIGKILL, from its node, to the silo of the run's first source: nothing of its shutdown runs. The kubelet restarts the container. |
| Frozen node | `docker pause` of the node of the first source's silo, which then neither answers nor closes its connections, until membership declares it dead. Once every tally is exact, the node thaws, and the tallies are read again once the cluster has three active silos: the thawed silo's journal writes fail, since each append is conditional on what its writer last read. |
| Frozen node, tuned failure detection | The same, with `ProbeTimeout` at 2 s and `MaxProbeTimeout` at 4 s, through `Orleans__Membership__…` variables. |

## The cluster

`deploy/` has spike S4's cluster without KEDA and the monitoring: a control-plane node, a node for Redis and three for silos. Membership, the journals, which are snapshotted at 1 MB, and the Durable Jobs shards live in Redis. Each silo takes its identity from the downward API. A rollout keeps every silo until its successor is active, and a pod's grace period is longer than its silo's shutdown timeout. Network policies let only silos reach the silos' ports and Redis. The API is on NodePort 30180, which spike S4's cluster doesn't use, so both can run.

## Running it

It needs Docker, kind and kubectl.

```bash
tests/Oagents.Chaos/scripts/up.sh      # creates the cluster, builds and loads the silo's image, and deploys
OAGENTS_CHAOS=1 OAGENTS_CHAOS_OUT=results.md dotnet test --project tests/Oagents.Chaos/Tests
tests/Oagents.Chaos/scripts/down.sh    # deletes the cluster
```

`up.sh` takes the commands to use from `KIND` and `DOTNET`, a NuGet.config from `NUGET_CONFIG`, and `REBUILD=0` to deploy without building the image again; it keeps its kubeconfig in `tests/Oagents.Chaos/.kubeconfig`, so it never changes kubectl's context. Without `OAGENTS_CHAOS=1` the scenarios are skipped, as in the solution's test run. `--filter-method "*Rolling*"` runs one scenario. All of them take about 11 minutes on a laptop.

## In CI

[`vnext-chaos.yml`](../../.github/workflows/vnext-chaos.yml) creates the cluster with kind v0.33.0, runs the scenarios, adds their results to the run's summary, and on a failure prints the cluster's events and the silos' logs. It runs each night, on vNext. GitHub schedules only the default branch's workflows, so `vnext-chaos-nightly.yml` there calls this one. It also runs on pull requests that change the chaos test, and on demand.

## Results

Two runs of all six scenarios on a laptop (macOS on Apple Silicon, kind on Docker Desktop with 10 CPUs), the same machine as spike S4's. A delivery is late if it took more than 1 s from its source's turn to its receiver's; a source's stall is the longest it went without progress, failed calls included. Each cell shows run 1, then run 2.

| Scenario | Slowest delivery | Late deliveries | Failed calls | Longest stall | What the cluster did |
|---|--:|--:|--:|--:|---|
| Nothing disrupted | 0.5 s, 0.3 s | 0, 0 | 0, 0 | 0.5 s, 0.4 s | Numbered the events in 62.9 s and 62.8 s |
| Rolling update | 0.4 s, 0.3 s | 0, 0 | 0, 0 | 1.2 s, 1.2 s | Replaced three silos, one at a time, in 16.9 s and 16.0 s |
| Scale-in from 5 silos to 2 | 3.3 s, 3.3 s | 539, 686 | 0, 13 | 0.3 s, 3.5 s | Drained three silos at once, in 9.3 s and 10.4 s |
| Silo process killed | 1.8 s, 1.1 s | 420, 420 | 0, 0 | 3.1 s, 1.2 s | Declared it dead after 1.9 s and 1.2 s; the restarted silo was active after 1.9 s and 1.5 s |
| Node frozen | 66.8 s, 65.5 s | 63,107, 44,261 | 2, 2 | 65.9 s, 65.5 s | Declared it dead after 65.0 s and 65.5 s; three silos active again 5.0 s and 7.0 s after the thaw |
| Node frozen, tuned failure detection | 32.5 s, 3.2 s | 116, 4,227 | 1, 2 | 45.4 s, 45.4 s | Declared it dead after 13.5 s and 13.6 s; three silos active again 4.8 s and 5.8 s after the thaw |

- **Every delivery took effect exactly once.** In every scenario of both runs, each of the 165,000 deliveries was applied once, every source handled each of its 500 requests once, no agent kept a dead letter, and after a thaw every tally was still exact. So did earlier runs of the same load, before the sources tallied their requests: one with Orleans' default placement, two with random placement, and ten more scale-ins.
- **The product behaves much as the spike did.** The slowest deliveries, the late ones and the times to detect a failure are close to those that spike S4 measured with durable messaging alone ([baseline](performance-baseline.md#9-disruptions-on-the-product-p1-15)), and a frozen node's stall spreads to healthy silos as it did there: in run 1, 40,115 of the late deliveries went to the seven sinks on them.
- **30 s tails remain.** With tuned failure detection, the slowest delivery took about 30 s in four runs of five, as in spike S4: 32.5 s in run 1, against 3.2 s in run 2. One scale-in of fifteen had such a tail too, in an earlier run: deliveries took up to 29.9 s, and the drain 35.7 s, where the other fourteen took at most 4.1 s and drained in 7.0–10.6 s. P5-09 traces both.
- **Drains fail deliveries.** While a silo drains, deliveries to its agents fail, since its Durable Jobs have stopped, and their senders retry them until the agents are active elsewhere: in ten scale-ins, the senders logged 5,915 failed attempts at 4,909 deliveries (upstream issue 1).
- **No source's number went down** in these runs, though the driver looks for it.
- **In CI**, on a GitHub runner with 4 CPUs, the first run, on the pull request that added the test, was exact in every scenario too, in 11.5 minutes with the cluster's creation. Its scale-in's slowest delivery took 16.3 s, and its rolling update, 21.0 s long, left 3,656 deliveries late, so a runner's tails are longer than a laptop's.
- **Placement decides what a disruption hits.** Orleans' default placement activates an agent beside its caller: in the earlier run with it, all ten sinks were on the killed silo, beside the first source, and no delivery was late. With random placement, the killed or frozen silo had one to seven of them.

## Upstream

P1-15 found an issue for Orleans.Durable, which P0-10 files with the spikes' issues:

1. **A draining silo's inboxes accept deliveries that they can't persist.** A silo that stops gracefully stops its Durable Jobs manager while its activations are still deactivating. Their inboxes go on accepting deliveries, but each persists them with a wakeup that it schedules with the local manager, which refuses it ("The durable job manager is stopping"), so the delivery fails back to its sender's outbox, which retries it until the agent is active elsewhere. The activations' own journal writes fail the same way, and their changes stay staged, for the next activation to redo. Nothing is lost or applied twice, but the agents of a draining silo stop making progress as soon as it starts to stop, and every failed attempt is logged: 5,915 attempts at 4,909 deliveries in ten scale-ins here. Stopping Durable Jobs after the activations, or turning deliveries away once a silo is stopping, as a full inbox does, would let agents move without the failures.

## What's next

P5-09 runs the scenarios against the Helm chart (P5-01), with runbooks for rollouts, drains and storage failover, chooses failure-detection defaults on AKS, and traces the 30 s tail.
