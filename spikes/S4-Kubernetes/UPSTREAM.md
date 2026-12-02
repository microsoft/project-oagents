# Upstream issues for dotnet/orleans

Problems that spike S4 found in Orleans `10.0.0-nightly.20261130.2` and `Microsoft.Orleans.Durable` `…alpha.1` (dotnet/orleans `8ff8c03`), running three silos on kind with Redis membership and journals. Each is drafted below, ready to file in P0-10 with those of S1 ([UPSTREAM.md](../S1-DurableTurn/UPSTREAM.md)), S2 ([UPSTREAM.md](../S2-Messaging/UPSTREAM.md)) and S3 ([UPSTREAM.md](../S3-Streaming/UPSTREAM.md)). Each one names the scenario that reproduces it; [FINDINGS.md](FINDINGS.md) says how Oagents works around it until it's fixed.

---

## 1. Durable messaging: a receiver silo that stops answering stalls the sender's deliveries to every other receiver

**Repro:** `DisruptionTests.ASiloWhoseNodeFreezesLosesAndRepeatsNothingEvenAfterItThaws(tunedFailureDetection: false)`.
- Three publishers each fan events out through their outbox to ten subscribers spread over three silos, at about 80 events/s per publisher.
- The node of one silo is frozen with `docker pause`. Its processes stop, but its kernel keeps accepting TCP data, so calls to it neither fail nor return.

**Result:**
- Every delivery was applied once in the end, but 33,712 of 150,000 arrived more than 1 s late, the slowest after 67 s.
- **20,186 of the late deliveries went to the six subscribers on the two healthy silos.** In a second run, 49,212 of 82,086 did, and two publishers on healthy silos built up outboxes of 23 MB each.

A third run, with the silos' logs, confirmed it from both sides:
- With the default settings, no subscriber happened to be on the frozen silo, only a publisher, and no delivery was late.
- With `ProbeTimeout` at 2 s and `MaxProbeTimeout` at 4 s, the silo was declared dead after 12.2 s. At that moment each publisher on a healthy silo logged exactly 32 deliveries to the frozen silo's subscribers failing with `SiloUnavailableException`.

`DurableMessagingOptions.OutboxBatchSize` (32) bounds the attempts in flight per grain. Its documentation says that "a slow receiver holds one slot without delaying messages to other receivers". That holds while the stuck attempts are fewer than the slots, but a fan-out sends every event to several receivers on the frozen silo. Their attempts hang until the response timeout (30 s), and they fill all 32 slots within a fraction of a second. From then on, the sender delivers to nobody, until membership declares the silo dead (64.7 s here; see issue 2) or the stuck attempts time out and are retried, only to hang again.

The same would happen with a silo that is alive but stalled, such as by a long GC pause or thread-pool starvation, or with a network partition that drops packets instead of refusing connections.

Even with detection at 12 s, a tail of deliveries arrived about 30 s late, in all three tuned runs: 30.3 s, 30.7 s and 30.3 s. In the third, about 210 events from each publisher on a healthy silo reached every subscriber alike up to 30.3 s late, while the frozen publisher's were at most 3 s late. The spike didn't trace the cause. 30 s is the default of both the response timeout and Durable Tasks' `RunnableExecutionWakeupDelay`.

**Expected:** a receiver that doesn't answer delays only the messages addressed to it. For example:
- limit the attempts in flight per receiver, or per target silo, as well as per grain;
- give delivery attempts a timeout shorter than the response timeout, and back off a receiver whose attempts time out;
- or skip entries for a receiver that already has an attempt in flight when selecting the next batch.

---

## 2. Membership: a silo that freezes is declared dead only after the connection-liveness window, a minute by default

**Repro:** the same scenario. Membership declared the frozen silo dead 60–65 s after its node froze, every time: 64.7 s, 64.8 s and 64.1 s under load, and 60.1 s and 63.8 s with the cluster idle. The surviving silos logged, while their probes kept failing:

```text
Suppressing vote to suspect silo S10.244.4.7:11111:155234556: connection received a message 00:00:20.1680000 ago,
within the 00:01:00 monitoring window. The silo is demonstrably alive.
```

**Result:** with `EnableConnectionLivenessCheck` (on by default), `ClusterHealthMonitor` doesn't vote against a silo while any open connection to it received a message within `GetFailureDetectionTimeout()`. That window is `MaxProbeTimeout` (4 × `ProbeTimeout`) × `NumMissedProbesLimit`: 20 s × 3 = 60 s by default.

A process that crashes closes its connections, so the check doesn't apply. But a silo that freezes, or loses its network, keeps its connections open, and sent its last message just before. So votes against it are suppressed for the whole window, measured from that last message, although nothing has arrived since its probes started failing. Lowering `ProbeTimeout` to 2 s and `MaxProbeTimeout` to 4 s (a 12 s window) brought detection down to 12.1–12.4 s in three runs.

The check is meant to stop GC pauses or thread-pool starvation on the probing side from killing a healthy silo. But a message received *before* the probes started failing doesn't show that the silo is alive *now*.

**Expected:** suppress a vote only if the connection received a message after the first failed probe in the current run of failures. Otherwise, document that the window delays detection of a silo that freezes or is partitioned, so that Kubernetes deployments, where a node can stop answering without closing connections, can tune `MaxProbeTimeout`.

---

## 3. Redis journals: compaction by an absolute size grows Redis's memory with every grain, or rewrites large states often

**Repro:** run the S4 scenarios several times against one Redis, with `RedisJournalStorageOptions.CompactionThresholdBytes` at its default.

**Result:** Redis holds each journal as one string, in memory. A journal is compacted only when the bytes appended since its last snapshot reach `CompactionThresholdBytes`, 128 MB by default. So Redis's memory is the sum of every grain's journal, each up to 128 MB.
- In S4, the journals of repeated runs passed the Redis pod's 2 GiB memory limit. Redis was OOM-killed, then killed again within a second of each restart, as soon as the silos reconnected, and every grain that wrote stalled.
- With the threshold at 1 MB, Redis stayed small. But a publisher whose outbox backed up while a receiver's node was frozen held 23 MB of state, and rewrote all of it after every 1 MB appended.

`JournaledStateManager` already notes this trade-off in a TODO: decide between a snapshot and an append by comparing the journal's length with the size of recent snapshots.

**Expected:**
- Compaction relative to the state's size, as that TODO suggests. For example, snapshot when the bytes appended since the last snapshot exceed the snapshot's size, which bounds both the space and the rewrites to about twice the state, with an absolute floor.
- Documentation that Redis needs memory for every grain's journal, and a recommended `maxmemory` with `noeviction`, so that a full Redis fails writes instead of being killed.

---

## 4. Durable messaging: an inbox's deduplication records make a busy receiver's state grow with its traffic

**Repro:** any S4 scenario; then read a subscriber's journal in Redis after a compaction.

**Result:** the snapshot's `orleans.messaging.inbox` state holds a `Processed` record, with its message ID and `SentAt`, for every message the inbox processed: 15,000 records, about 1.5 MB in the JSON format, for a subscriber that received 15,000 messages in a minute. A record is removed only once its `SentAt` falls below the durable floor, so it lives one to two `DeduplicationWindow`s: 7 to 14 days by default. The window must exceed `OutboxRetryTimeout` (6 h by default).

So a receiver's state grows with its traffic, and every snapshot rewrites all of it. At one message per second, the default window holds 600,000 to 1.2 million records, roughly 60 to 120 MB, in every snapshot. In S4, with compaction at 1 MB, the snapshots averaged 1.15 MB and wrote more bytes than the appends.

**Expected:**
- A compact representation for senders whose message IDs carry an increasing sequence, such as a floor per sender plus the exceptions above it.
- Or snapshots that don't rewrite records that haven't changed.
- Documentation of the state a receiver keeps per message, and how to size `DeduplicationWindow` against it.
