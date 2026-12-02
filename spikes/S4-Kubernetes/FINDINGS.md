# Spike S4: Orleans on Kubernetes, with KEDA autoscaling

- **Item:** P0-06 (#131). **Informs:** design plan §9 (Kubernetes), §10 (Observability) and §16 (Risks); ADR-0004 and ADR-0011; P1-06, P1-15, P2-11, P5-01, P5-03, P5-04, P5-08, P5-09, PM-06 and P0-10.
- **Built on:** Orleans `10.0.0-nightly.20261130.2` and `Microsoft.Orleans.Durable` `…alpha.1` (dotnet/orleans `8ff8c03`), with `Microsoft.Orleans.Clustering.Redis` and `Microsoft.Orleans.Durable.Redis`; .NET 11; kind v0.33.0 (Kubernetes v1.37.0); Redis 8; KEDA 2.21.1; Prometheus v3.16.0; OpenTelemetry Collector (`opentelemetry-collector-k8s`) 0.166.0.
- **Verdict:**
  - **The deployment model holds.**
    - Silos take their names and addresses from the downward API, and keep membership, journals and Durable Jobs in one Redis. They have no service-account token and no access to the Kubernetes API.
    - Under a load of 150,000 deliveries each, a rolling update, a scale-in that drained three silos at once, a silo process killed with SIGKILL, and a frozen node lost and repeated nothing, in two full runs.
  - **A planned change costs about a second, and a crashed process a few.**
    - A rolling update replaced three silos in 18–19 s, and no delivery took more than 0.9 s.
    - A scale-in from five silos to two drained three of them in 11–13 s. The slowest delivery took 1.3–3.2 s.
    - Draining silos fail the calls in flight with `SiloUnavailableException`, so callers retry idempotent calls.
    - A killed process restarts in its pod, with the same IP, and its new silo declares the old one dead as it joins, 1.1–1.4 s after the kill. The slowest delivery took 1.9–2.2 s. If the kubelet delays the restart, after an earlier crash, membership's probes take 6–7 s.
  - **A frozen node costs a minute.**
    - Membership declares a silo dead only after about 60 s when its node stops answering but keeps its connections open ([upstream issue 2](UPSTREAM.md#2-membership-a-silo-that-freezes-is-declared-dead-only-after-the-connection-liveness-window-a-minute-by-default)).
    - Meanwhile, senders' outboxes stall for receivers on healthy silos too ([upstream issue 1](UPSTREAM.md#1-durable-messaging-a-receiver-silo-that-stops-answering-stalls-the-senders-deliveries-to-every-other-receiver)).
    - Tighter probe settings brought detection down to 12 s, though some deliveries still took about 30 s, for a reason the spike didn't trace.
    - Kubernetes kept routing requests to the frozen pod until the node was marked NotReady, 41–46 s after the freeze. Those requests hung until the client's timeout.
  - **KEDA scales, but inbox depth is the wrong signal for it.**
    - A burst built an inbox backlog of about 57,000 messages. KEDA started adding silos 15 s into it, had six ready at 41 s, and scaled back to two, one pod a minute, once the backlog had drained. Every one of 183,000 deliveries was applied exactly once.
    - The silos it added took none of the backlog. Activations stay on their silos, and the default placement had put all 20 of the burst's subscribers on one silo. Each inbox runs its handlers one at a time, so the backlog drained at the subscribers' own pace.
    - Pools should scale on saturation, with inbox depth and age as alerts.
  - **Streaming survives a killed pod, and keep-alives survive proxies.**
    - A client connected to another pod received the replacement reply 6.5–7.3 s after the conversation's silo was killed, on the same connection.
    - Comment keep-alives every 4 s held a stream open through a proxy that closes responses idle for 10 s; without them it was cut at 10 s.
  - **Network policies and the metrics pipeline work as designed.** Pods other than silos reach the silos' HTTP port, but not the silo ports or Redis. Metrics reach Prometheus over OTLP, labeled by pod, and nothing scrapes the pods.
  - **Redis needs a compaction threshold and a memory limit.** It holds every journal in memory. With the provider's default threshold of 128 MB per journal, the journals of repeated runs got Redis OOM-killed, in a loop. Compacting at 1 MB fixed it.
  - **On Redis, durable fan-out writes the same bytes per event as spike S2 measured in memory,** about 16 KB per event for ten deliveries. Each event published is a journal write, so Redis paces bursts to about 27,000–31,000 deliveries/s on three silos, where S2's in-memory bursts reached 48,000 but queued for hundreds of milliseconds. At 100 events/s per publisher, p99 latency was 3–4 ms.
  - **An inbox keeps a record of every message it processed for 7 to 14 days by default,** and every snapshot rewrites them all, so a busy agent's state grows with its traffic. The deduplication window has to be set deliberately.
  - **Four upstream issues** are [drafted](UPSTREAM.md).

## What was built

| Folder | Contents |
|---|---|
| [`Silo/`](Silo/) | One image: a silo that also serves the HTTP API the tests drive.<br>• [`Program.cs`](Silo/Program.cs) configures it from environment variables that the downward API sets, with membership, journals and Durable Jobs in Redis, health endpoints, and metrics over OTLP.<br>• [`Workload/`](Silo/Workload/) is a fan-out: publishers send events through their durable outboxes to subscribers' durable inboxes. Each subscriber keeps a journaled tally per publisher: the events applied, the sum of their sequence numbers, and their latencies. Exactly once means each count is n and each sum n(n+1)/2.<br>• [`Conversation/`](Silo/Conversation/) links in spike S3's conversation grain and resilient reader, with a scripted model, behind an SSE endpoint that writes comment keep-alives |
| [`deploy/`](deploy/) | Kustomize manifests:<br>• [`kind.yaml`](deploy/kind.yaml): a control plane, a node for infrastructure and three for silos;<br>• [`base/`](deploy/base/): the silo Deployment, Service and PDB, Redis, and network policies;<br>• [`monitoring/`](deploy/monitoring/): the OpenTelemetry Collector and Prometheus;<br>• [`keda/`](deploy/keda/): the `ScaledObject`, which the autoscaling scenario applies;<br>• [`test/`](deploy/test/): an nginx proxy that closes responses idle for 10 s |
| [`scripts/`](scripts/) | [`up.sh`](scripts/up.sh) creates the cluster, installs KEDA, builds the image with the .NET SDK's container support, loads it into kind and applies the manifests; run again, it updates them. [`down.sh`](scripts/down.sh) deletes the cluster |
| [`Tests/`](Tests/) | The scenarios, which drive the cluster through its HTTP API, `kubectl` and `docker`, and the opt-in benchmarks.<br>• [`KindCluster`](Tests/Infrastructure/KindCluster.cs) freezes a node with `docker pause`, and kills a silo's process with `kill -9` on its node, so no shutdown code runs.<br>• [`FanOutRun`](Tests/Infrastructure/FanOutRun.cs) drives a fan-out, retries failed publish calls, and checks every tally |
| [`vnext-kind.yml`](../../.github/workflows/vnext-kind.yml) | A CI workflow that brings the cluster up and runs the scenarios, on pull requests into `vNext` that change this spike |

## Results

| Acceptance criterion | Result | Evidence |
|---|---|---|
| Rolling update and scale-in drain lose no messages | ✅ | In two runs, each under a load of 150,000 deliveries, every delivery was applied exactly once. The slowest took 0.9 s in a rolling update and 3.2 s in a scale-in that drained three silos at once |
| KEDA scales out under load and back in one pod at a time | ✅ | From 2 silos to 6, ready 41 s into a burst, then back to 2, one pod a minute. Every one of 183,000 deliveries was applied exactly once, in both runs. But the added silos took none of the backlog ([below](#autoscaling)) |
| Manifests captured for Phase 5 | ✅ | [`deploy/`](deploy/), [`scripts/`](scripts/) and the [CI workflow](../../.github/workflows/vnext-kind.yml) |
| *Scope:* spike S2's durable fan-out rows on a real journal store | ✅ | [Benchmarks on Redis](#benchmarks-on-redis) |
| *Scope:* a pod killed mid-reply, and SSE keep-alives against a proxy's idle timeout | ✅ | [Streaming](#streaming) |

## Measurements

Setup: kind on Docker Desktop, on macOS on Apple Silicon with 10 cores. The cluster has a control plane, a node for Redis, Prometheus and the Collector, and three nodes for silos. Two full runs of every scenario: run 1 compacted journals at the provider's default (128 MB), run 2 at 1 MB.

### Disruptions

Each scenario: three publishers each publish 5,000 events of 256 bytes, one every 10 ms, to the same ten subscribers, whose handlers take no time. That's 150,000 deliveries over about a minute, on three silos. The driver publishes in batches of 200 through the silos' Service, as an external client would. It retries a failed call after 250 ms, and gives up on a call after 45 s. The disruption starts 10 s into the load. A killed or frozen silo is always the one that hosts the first publisher.

A delivery is late if it took more than 1 s from publish to apply. A publisher's stall is the longest time it went without progress, retries included. Each cell shows run 1, then run 2.

| Scenario | Slowest delivery | Late deliveries | Publish retries | Longest stall | What the cluster did |
|---|--:|--:|--:|--:|---|
| Rolling update | 0.9 s, 0.4 s | 0, 0 | 3, 2 | 3.3 s, 2.7 s | Replaced three silos, one at a time, in 18.2 s and 18.8 s |
| Scale-in from 5 silos to 2 | 1.3 s, 3.2 s | 375, 793 | 1, 0 | 2.6 s, 2.6 s | Drained three silos at once, in 10.7 s and 12.7 s |
| Silo process killed | 2.2 s, 1.9 s | 266, 172 | 3, 2 | 4.0 s, 3.5 s | Declared it dead after 1.4 s and 1.1 s; the restarted silo was active after 1.7 s and 1.3 s |
| Node frozen | 66.6 s, 66.7 s | 33,712, 82,086 | 3, 1 | 67.2 s, 67.2 s | Declared it dead after 64.7 s and 64.8 s; three silos active again 6.1 s after the thaw, both times |
| Node frozen, tuned failure detection | 30.3 s, 30.7 s | 9,074, 58,286 | 3, 1 | 47.0 s, 32.7 s | Declared it dead after 12.1 s and 12.4 s; three silos active again 4.8 s and 6.0 s after the thaw |

- **Draining silos fail calls in flight.** In the rolling update and the scale-in, the retried calls failed with `SiloUnavailableException`: a grain call was in flight to a silo that was leaving. Retrying an idempotent call is enough.
- **A killed process restarts fast.** The kubelet restarts the container in the same pod, with the same IP. The new silo finds its "older clone" in the membership table and declares it dead as it joins, before the probes would have. Few deliveries were late: in run 2, all 172 went to the subscribers on the killed silo; in run 1, 117 did, and 149 went to the other seven.
  - A pod killed again soon after waits for the kubelet's back-off (10 s, doubling) before it restarts. Then membership's probes declare the silo dead, which took 6–7 s in the streaming scenario. A crashed process closes its connections, so the connection-liveness check doesn't delay the probes.
- **A frozen node stalls deliveries everywhere.** The default settings declared the silo dead after about 65 s. Of the late deliveries, 13,526 and 32,874 went to the four subscribers on the frozen silo, and **20,186 and 49,212 to the six on the healthy ones**. Publishers on the healthy silos had their delivery attempts to the frozen silo hang, which filled their outbox slots, so they delivered to nobody ([upstream issue 1](UPSTREAM.md)). In run 2, two of them built up 23 MB of pending messages each.
  - A third run of the two frozen-node scenarios, with the silos' logs, confirmed it. With the default settings, no subscriber happened to be on the frozen silo, only a publisher, and no delivery was late. With tuned settings, each publisher on a healthy silo logged exactly 32 deliveries, `OutboxBatchSize`, failing with `SiloUnavailableException` the moment the silo was declared dead.
  - With `ProbeTimeout` at 2 s and `MaxProbeTimeout` at 4 s, set through `Orleans__Membership__…` variables, detection took 12.1 s, 12.4 s and 12.2 s. The stall still reached healthy silos: in run 2, 52,347 of the 58,286 late deliveries went to the nine subscribers on them. In run 1, the default placement had put all ten subscribers on the frozen silo.
  - **A 30 s tail remains.** In all three tuned runs, the slowest delivery took about 30 s: 30.3 s, 30.7 s and 30.3 s. In the third, about 210 events from each publisher on a healthy silo reached every subscriber alike up to 30.3 s late, while the frozen publisher's events were at most 3 s late. The spike didn't trace the cause. 30 s is the default of both Orleans' response timeout and Durable Tasks' `RunnableExecutionWakeupDelay`.
  - The survivors logged why they didn't vote sooner: "connection received a message 00:00:20.17 ago, within the 00:01:00 monitoring window" ([upstream issue 2](UPSTREAM.md)).
  - The longest publisher stalls depend on where the calls went. With the default settings, the frozen publisher published nothing until its silo was declared dead and it was activated elsewhere: 67 s. With tuned settings, calls that the Service had sent to the frozen pod hung until the driver gave up after 45 s: 47 s with the retry in run 1, and 90 s in the third run, where it happened twice in a row.
  - In two separate trials, the frozen pod stayed a ready endpoint of the Service until the node controller marked the node NotReady, 41.4 s and 46.4 s after the freeze. Membership declared the silo dead after 60.1 s and 63.8 s.
  - When the node thawed, its silo found it had been declared dead and stopped itself with `Environment.FailFast`, and its container restarted as a new silo. Every tally was still exact: a journal append is conditional on the ETag its writer last saw, so the old activation couldn't apply anything again.

### Streaming

- **The conversation's silo killed mid-reply.** A 1,500-fragment reply, a fragment every 20 ms, with the client reading through another pod's co-hosted SSE endpoint. The conversation's silo was killed after 100 fragments.

  | | Run 1 | Run 2 |
  |---|--:|--:|
  | Membership declared the silo dead | 6.0 s | 7.1 s |
  | The client learned the draft was lost (`PreviousActivation`) | 6.4 s | 7.2 s |
  | The replacement reply's first fragment reached the client | 6.5 s | 7.3 s |

  The client kept its connection throughout. The time is membership's: the conversation could only be activated again once its silo had been declared dead, and the replacement's first fragment followed within half a second. In run 2, the kill hit a pod that the previous scenario had killed, so its restart waited for the kubelet's back-off, and the probes declared it dead.
- **Keep-alives through a proxy.** Through nginx with `proxy_read_timeout 10s`, an idle stream with a comment keep-alive every 4 s stayed open for the test's 30 s (7 keep-alives). With one every 60 s, it was cut at 10.0 s. Same in both runs.

### Autoscaling

The `ScaledObject` scales the silos between 2 and 6 on the inbox backlog, at 2,000 messages per silo. Its HPA adds up to 2 pods per 15 s, and removes 1 pod per minute after a 60 s stabilization window.

The load: a burst of three publishers sending 1,500 events each, one every 20 ms, to 20 subscribers whose handlers take 20 ms. Each subscriber receives 150 events/s and applies about 50. Meanwhile, a trickle of 10 events/s from each of three other publishers to 10 other subscribers runs until the silos are back to two, so that they scale in under load.

Run 2's timeline; run 1's matched it within a few seconds and a few thousand messages:

| Time | Desired silos | Ready | Inbox backlog |
|--:|--:|--:|--:|
| 0 s | 2 | 2 | 0 |
| 15 s | 4 | 2 | 21,520 |
| 20 s | 4 | 3 | 30,680 |
| 25 s | 4 | 4 | 39,797 |
| 31 s | 6 | 4 | 48,717 |
| 36 s | 6 | 5 | 57,891 |
| 41 s | 6 | 6 | 55,591 |
| 137 s | 5 | 5 | 0 |
| 199 s | 4 | 4 | 0 |
| 255 s | 3 | 3 | 0 |
| 316 s | 2 | 2 | 0 |

- **Scale-out was mechanical and quick.** The HPA asked for 4 silos at 15 s and 6 at 31 s; they were ready 5–10 s later.
- **The added silos did nothing for the backlog.** With five silos ready, the burst's 20 subscribers were all active on one of them, in both runs. The default placement (`ResourceOptimizedPlacement`) prefers the caller's silo unless another scores more than 5 % better, so the subscribers had been activated with their publishers. Activations don't move when silos join, and `Inbox` runs a batch's handlers one after another. The backlog drained at about 20 subscribers × 50 events/s, 928 and 876 messages/s, whatever the number of silos, and was gone 68.6 s after the burst ended, both times.
- **Scale-in went one pod a minute,** and the trickle's 93,000 deliveries, like the burst's 90,000, were each applied exactly once.
- **Inbox depth is a per-silo gauge,** pushed over OTLP. A dead pod's last value stays in Prometheus for its 5-minute lookback, so the query takes `last_over_time` over 15 s (three export intervals); summing the raw gauge had kept the backlog above zero after a scale-in.

### Benchmarks on Redis

Spike S2's durable fan-out rows, on three silos with journals in Redis (run 2), against S2's in-memory journals on three in-process silos. Latency runs from publish to apply. Journal columns count appends and their bytes across the cluster, per event published; snapshots aren't counted.

| Scenario | Deliveries | Deliveries/s | p50 / p95 / p99 / max ms | Appends/event | KB/event | Spike S2, in memory |
|---|--:|--:|---|--:|--:|---|
| 100 events/s per publisher, 10 subscribers | 9,000 | 2,551 | 1.5 / 2.5 / 3.0 / 12.1 | 17.51 | 15.81 | 2,545/s; 0.7 / 5.0 / 9.9 / 62 ms; 26.73 appends, 16.17 KB |
| Burst, 1 subscriber | 3,000 | 3,491 | 2.1 / 3.9 / 7.0 / 12.7 | 2.54 | 1.59 | 2,797/s; 41 / 1,038 / 1,043 / 1,043 ms; 1.39 appends, 1.64 KB |
| Burst, 10 subscribers | 30,000 | 27,212 | 2.7 / 10.0 / 343.4 / 752.0 | 8.53 | 15.72 | 48,044/s; 310 / 406 / 418 / 426 ms; 12.68 appends, 16.15 KB |

- **The bytes per event match S2's:** about 16 KB per event for ten deliveries, and 1.6 KB for one. Appends per event differ with how many writes share an append.
- **Redis paces bursts.** Each published event is one journal write, as in S2. On Redis that's a round trip of about a millisecond, so a publisher publishes about 1,000 events/s rather than all at once, and its outbox keeps up. S2's in-memory bursts were faster but queued for hundreds of milliseconds; its row with 5 ms journal writes (2,410 deliveries/s, p50 33 ms) shows the same pacing.
- **S2's single-subscriber burst was backpressured** at the inbox's default `MaxCapacity` of 1,000. S4's silos set it to 5,000.
- **Run 1**, compacting at 128 MB, measured 2,497, 5,055 and 30,961 deliveries/s, with p99s of 3.9, 2.5 and 247.8 ms.

### Redis

With the provider's default compaction threshold, a journal is compacted only once 128 MB has been appended to it, and Redis holds every journal in memory. After repeated runs, Redis passed its 2 GiB memory limit and was OOM-killed. Each restart reloaded its append-only file in under a second, and was killed again within a second of accepting connections. The scenarios stalled, as every grain that wrote waited on Redis.

With journals compacted at 1 MB, and Redis's `maxmemory` at 1.5 GiB with `noeviction`, Redis peaked at 327 MB during run 2 and never restarted. The rewrites cost more than the appends, though. Over run 2, the silos appended 1.6 GB in 1.45 million appends, and wrote 2.1 GB more in 1,801 snapshots of 1.15 MB on average. A publisher whose outbox held 23 MB of pending messages rewrote all of it after each 1 MB appended ([upstream issue 3](UPSTREAM.md)). The chart's threshold trades Redis's memory against these rewrites (P5-01).

**Most of a subscriber's state is deduplication records.** Its inbox keeps a record of every message it processed, with the message's ID and send time: about 100 bytes each in the JSON journal, 1.5 MB for a scenario's 15,000 messages. A record goes only once its send time falls below the inbox's floor, one to two `DeduplicationWindow`s later: 7 to 14 days by default. At one message per second, that's 60 to 120 MB per agent, rewritten by every snapshot ([upstream issue 4](UPSTREAM.md)). Oagents sets the window just above `OutboxRetryTimeout`, which it must exceed (P1-06).

## How it works

- **Configuration.** The Deployment passes the pod's name, IP and namespace through the downward API. The silo names itself after the pod, advertises the pod IP on 11111 (silo) and 30000 (gateway), and listens on all addresses. The cluster and service ids use the variable names that `Microsoft.Orleans.Hosting.Kubernetes` reads, without the package. Membership options bind from configuration, so `Orleans__Membership__ProbeTimeout` tunes them.
- **One Redis** holds the membership table (`UseRedisClustering`), every grain's journal (`AddRedisJournalStorage`, compacting at 1 MB) and the Durable Jobs shards (`UseJournaledDurableJobs`). A journal append is a Lua script, conditional on the content ETag its writer last saw. When membership declares a silo dead, the Durable Jobs shards it owned are adopted at once.
- **Probes.** Startup and liveness ask `/healthz/live`, which answers while the process runs. Readiness asks `/healthz/ready`, which answers while the silo is active and not stopping, so a draining silo leaves the Service at once.
- **Rollouts and drains.** `maxUnavailable: 0` with a surge of 1, and a PDB that allows one silo down at a time. `preStop` sleeps 5 s, so the Service stops sending requests before the silo stops. The host's shutdown timeout (120 s) is below the pod's grace period (150 s). Silos have a memory limit but no CPU limit, and topology spread puts one silo on each silo node.
- **Security.** Pods run as a non-root user, with a read-only root filesystem, no capabilities, the runtime's default seccomp profile, and no service-account token. Network policies let only silos reach the silo ports and Redis; anyone in the cluster reaches the HTTP port, 8080.
- **Metrics.** Silos export the `Microsoft.Orleans` and `System.Runtime` meters over OTLP every 5 s, with the pod's name and namespace as resource attributes. The Collector forwards them to Prometheus's OTLP receiver, which promotes those attributes to labels. The names arrive as `orleans_messaging_inbox_depth`, `orleans_journaling_storage_operations_total` and so on.
- **Streaming.** S3's conversation grain and `ConversationReader` run in the silos, and the SSE endpoint is co-hosted: a client reads through whichever silo the Service picks, and the conversation lives where Orleans placed it. The endpoint writes `: keep-alive` comments every 15 s, or as often as the request asks.
- **Between scenarios,** the tests thaw any frozen node, delete the `ScaledObject` and wait for its HPA to go, scale to the scenario's silo count, and wait until only that many silos are active.

## Problems found, and how they're handled

| # | Problem | Handling | Status |
|---|---|---|---|
| 1 | A silo whose node freezes, or is cut off, is declared dead only after about a minute. The connection-liveness check suppresses votes for `MaxProbeTimeout` × `NumMissedProbesLimit` after the last message received | `ProbeTimeout` 2 s and `MaxProbeTimeout` 4 s cut it to 12 s. The chart exposes the settings, and P5-09 chooses them under load | **Mitigated;** upstream issue 2 |
| 2 | Meanwhile, senders' outboxes stall for every receiver: hung attempts to the frozen silo fill all 32 of a sender's slots | Faster detection shortens the stall. Alerts on outbox depth and delivery age (P5-08) | **Open;** upstream issue 1 |
| 3 | Even with detection at 12 s, some deliveries took about 30 s, the default of both the response timeout and Durable Tasks' wake-up delay | Not traced; P5-09 traces it before choosing the defaults | **Open** |
| 4 | Kubernetes keeps routing requests to a frozen node's pods until the node is marked NotReady, 41–46 s here | Clients and the gateway set timeouts and retry idempotent calls | **Design:** §9.1, P2-11 |
| 5 | Silos that KEDA adds take none of an existing backlog: activations stay put, the default placement put a burst's 20 subscribers on one silo, and each inbox runs one handler at a time | Scale on saturation signals, with inbox depth and age as alerts. P5-03 measures the rebalancer and placement on AKS | **Design:** §9.2, P5-03 |
| 6 | Draining silos fail calls in flight with `SiloUnavailableException` | Callers retry idempotent calls | **Design:** P2-11 |
| 7 | A dead pod's last pushed gauge value stays in Prometheus for its 5-minute lookback | Queries take `last_over_time` over three export intervals | **Handled;** P5-03 |
| 8 | Redis holds every journal in memory. With the default compaction threshold (128 MB per journal), it was OOM-killed, and killed again after each restart | Compaction at 1 MB; `maxmemory` with `noeviction` | **Handled;** P5-01, ADR-0011, upstream issue 3 |
| 9 | A low compaction threshold rewrites large states often: in run 2, snapshots wrote 2.1 GB against 1.6 GB of appends, and a 23 MB outbox was rewritten after every 1 MB appended | Accepted for the spike; the chart's threshold balances memory against rewrites (P5-01) | **Open;** upstream issue 3 |
| 10 | An inbox keeps a record of every message it processed for one to two deduplication windows (7 to 14 days by default), so a busy agent's state grows with its traffic | A deliberate window, just above `OutboxRetryTimeout` (P1-06) | **Design;** upstream issue 4 |
| 11 | `kind load docker-image` fails for multi-architecture images ("content digest not found") | Pods pull public images; only the silo image, built locally for one architecture, is loaded | **Worked around** |
| 12 | `kubectl rollout status` returns once the new pods are ready, while old ones may still be draining | The tests wait until only the new silos remain | **Worked around;** runbooks (P5-09) |

## Recommendations

The design plan (v0.10) and the backlog (v0.7) take these up.

- **Design plan §9:** failure detection and its trade-off, scaling on saturation rather than backlog, the OTLP metrics pipeline, and Redis's memory. **§16** adds the risks, including the inboxes' deduplication records.
- **P5-01** (images and chart): start from [`deploy/`](deploy/). Add values for failure detection, the journal compaction threshold, and Redis's `maxmemory`.
- **P5-03** (KEDA): trigger on saturation signals (CPU, memory or activations per silo, turns in flight, model-call queue wait) and broker lag. Make inbox depth and age alerts. Measure the activation rebalancer and placement strategies on AKS, so that added silos take load. Use `last_over_time` for pushed gauges.
- **P5-04** (network policies and mTLS): start from the spike's policies and their probe test; add Orleans TLS.
- **P5-08** (observability): metrics over OTLP to Prometheus's OTLP receiver, with the pod and namespace promoted to labels. Alerts on outbox depth, delivery age and membership changes.
- **P5-09** (operations): turn the scenarios and the kind workflow into chaos tests. Trace the 30 s tail, then choose the failure-detection defaults under load on AKS, and write a runbook for nodes that stop answering.
- **P1-06** (durable transport): set the deduplication window deliberately, and measure a busy agent's state. Export inbox depth and message age for alerts rather than scaling.
- **P1-15** (chaos and load test): reuse the scenarios and their exactly-once tallies.
- **P2-11** (gateway): retry idempotent calls that fail with `SiloUnavailableException`, set timeouts, and keep the comment keep-alives.
- **PM-06** (the marketing sample on kind): start from [`kind.yaml`](deploy/kind.yaml), [`up.sh`](scripts/up.sh) and the workflow.
- **P0-10:** file the four upstream issues, and add the Redis rows to the baseline.

**Limits of this spike:**
- One machine runs every node: absolute latencies and throughput aren't what AKS will show.
- One Redis, not replicated, with AOF and fsync every second. The spike didn't fail Redis.
- No TLS between silos, no ingress controller (an nginx proxy stands in for one), and no service mesh.
- A frozen kind node stands in for a hung or cut-off node: its kernel still acknowledges TCP traffic. A node that loses power or its network wouldn't, but its connections would also stay open until TCP gives up, so detection should take as long. Not verified.
- The workload is synthetic: 256-byte events, handlers that take no time or 20 ms, no model calls.
- The KEDA scenario runs up to six silos on three nodes, and its results depend on the HPA settings above.

## Running it

```bash
cd spikes/S4-Kubernetes
./scripts/up.sh                  # Docker, kind, kubectl and the .NET 11 SDK; about 5 minutes the first time
OAGENTS_S4_KIND=1 dotnet test --project Tests --output Detailed      # about 20 minutes
OAGENTS_S4_KIND=1 OAGENTS_S4_BENCH=1 OAGENTS_S4_OUT=results.md dotnet test --project Tests --filter-class Spikes.Kubernetes.Tests.Benchmarks
./scripts/down.sh
```

The cluster uses its own kubeconfig, `.kubeconfig` in this folder, and leaves the current `kubectl` context alone. `up.sh` reads `DOTNET`, `KIND` and `NUGET_CONFIG` to use other commands or feeds, and `REBUILD=0` skips building the image. Without `OAGENTS_S4_KIND`, the scenarios skip, so the solution's tests run without a cluster. Prometheus is at http://localhost:30090.
