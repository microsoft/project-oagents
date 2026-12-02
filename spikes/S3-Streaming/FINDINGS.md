# Spike S3: streaming replies through durable log drafts to SSE and AG-UI, with resume

- **Item:** P0-05 (#129). **Informs:** design plan §5.1 (Streaming); P2-10, P2-11 and P6-02.
- **Built on:** Orleans `10.0.0-nightly.20261130.2`; `Microsoft.Orleans.Durable` `…alpha.1` (dotnet/orleans `8ff8c03`); ASP.NET Core 11 server-sent events; AG-UI 1.0.
- **Verdict:**
  - **Drafts work as the streaming substrate.**
    - A reply's fragments reach readers as they're written and never touch the journal. The reply commits as one entry, in the same write as the step's result.
    - A turn costs three journal writes, whether it has 20 fragments, 200 or 2,000. Journaling each fragment instead costs 201 writes for 200 fragments.
    - Compared with streaming the model straight to SSE, drafts add about 1 ms at p50 and up to 10 ms at p99, with 100 concurrent streams.
  - **Resuming works on the native SSE endpoint.** A client resumes from `epoch:sequence[:draftId:position]` in `Last-Event-ID`. Across 11 reconnects, a client received each fragment once and in order, and the reply once.
  - **Fragments are provisional; the committed message is authoritative.** Closing a draft discards the items its readers haven't read yet. So readers usually miss a reply's last fragment, and miss most of a reply written without pauses. Clients replace a draft's fragments with the committed message.
  - **AG-UI 1.0 has no resumption.** A broken AG-UI stream starts a new run, so the design's resume token serves native clients only.
    - An AG-UI run attaches to its turn: the user message's ID is the turn's ID.
    - Each run restates the conversation with a `MESSAGES_SNAPSHOT`.
    - 184 events of 8 types validate against the published AG-UI 1.0 schema.
  - **Abandoned drafts are reported**, with a reason and a message. On the native endpoint that's a `draft-abandoned` event. Over AG-UI it's the message's end, a snapshot without the message, and a `CUSTOM` event.
  - **A silo crash stays inside the client's connection or run**, provided the gateway can tell a dead read from a quiet one. An Orleans enumeration whose silo died hangs until the 30 s response timeout, so each read carries keep-alives, and the gateway reads again after 3 s of silence.
  - **Three upstream issues** are [drafted](UPSTREAM.md).

## What was built

| Folder | Contents |
|---|---|
| [`Conversation/`](Conversation/) | The conversation grain, which is a log of entries:<br>• `SubmitAsync` appends a user message and starts its turn, in one journal write.<br>• `RunTurnAsync` is a durable task. Its `reply` step streams the model's fragments into a draft, then commits the reply and the turn's end together with the step's result.<br>• `ReadAsync` returns the log's read plus keep-alives |
| [`Gateway/`](Gateway/) | An ASP.NET Core gateway that is an Orleans client of the cluster:<br>• a native SSE endpoint that resumes from `Last-Event-ID`;<br>• an AG-UI 1.0 endpoint;<br>• a `/direct` baseline that streams the model without a grain;<br>• the resilient [`ConversationReader`](Gateway/ConversationReader.cs) and the [`AgUiRunMapper`](Gateway/AgUiRunMapper.cs) |
| [`Client/`](Client/) | Test clients:<br>• a native client that reconnects as a browser's `EventSource` does;<br>• an AG-UI client whose [consumer](Client/AgUiConsumer.cs) applies the 1.0 rules and rejects protocol violations |
| [`Hosting/`](Hosting/) | Two in-process silos that share one journal store, optionally with added write latency. A scripted streaming model that can hold, fail or pace each attempt. A probe and a journal meter |
| [`Tests/`](Tests/) | Behavior tests for both endpoints, which run in CI, and the opt-in benchmark matrix |

## Results

| Acceptance criterion | Result | Evidence |
|---|---|---|
| Disconnecting mid-stream and reconnecting loses and duplicates nothing | ✅ | **Native:** 11 connections that each dropped after 7 events, wherever they fell. The client received 59 of 60 fragments, each once and in order, then the commit and the reply, once.<br>**AG-UI:** a truncated run, run again, continues the open message (or finishes at once if the reply committed) and never starts a second turn |
| Abandoned drafts are reported to readers | ✅ | Model failure, cancellation and silo crashes, on both endpoints (the scenarios below) |
| Streaming overhead measured | ✅ | The measurements below; `Tests/Benchmarks.cs` reproduces them |

## Measurements

Latency runs from the model producing a fragment to the client receiving it. Each row measures every conversation's second turn, because the first one warms the conversation up.
- **Streamed** is the share of fragments that arrived on their own; the rest arrived inside the committed message. AG-UI counts a one-fragment tail, which it sends with the commit, as streamed.
- **Journal columns** count every write in the cluster during the turn, per turn.

Setup: two in-process silos that share an in-memory journal store, with the gateway on loopback, all in one process; macOS, Apple Silicon, 10 cores, .NET 11.

**A paced reply:** 200 fragments, one every 20 ms (a model producing 50 tokens/s). Turns took 4.33–4.40 s on every route.

| Route | Streams | Streamed | p50 ms | p95 ms | p99 ms | max ms | Journal appends/turn | Journal KB/turn |
|---|--:|--:|--:|--:|--:|--:|--:|--:|
| Direct (no grain) | 1 | 100 % | 0.7 | 1.2 | 1.7 | 1.9 | — | — |
| Direct (no grain) | 10 | 100 % | 1.3 | 2.2 | 3.0 | 13.8 | — | — |
| Direct (no grain) | 100 | 100 % | 0.9 | 5.3 | 8.4 | 14.0 | — | — |
| Native SSE | 1 | 99.5 % | 1.1 | 2.2 | 11.3 | 14.1 | 3 | 4.7 |
| Native SSE | 10 | 99.5 % | 1.4 | 3.6 | 7.0 | 21.6 | 3 | 4.7 |
| Native SSE | 100 | 99.5 % | 2.0 | 12.2 | 15.0 | 20.3 | 3 | 4.7 |
| AG-UI | 1 | 100 % | 0.9 | 1.6 | 2.7 | 5.7 | 3 | 4.7 |
| AG-UI | 10 | 100 % | 1.4 | 3.3 | 5.3 | 10.4 | 3 | 4.7 |
| AG-UI | 100 | 100 % | 1.7 | 11.6 | 16.2 | 18.9 | 3 | 4.7 |

**An unpaced reply:** 2,000 fragments, as fast as the model writes them, on one stream. Each turn took 10 ms.

| Route | Streamed | p50 ms | max ms | Journal appends/turn | Journal KB/turn |
|---|--:|--:|--:|--:|--:|
| Direct (no grain) | 100 % | 0.1 | 7.1 | — | — |
| Native SSE | 32.6 % | 5.2 | 5.5 | 3 | 14.5 |
| AG-UI | 20.1 % | 2.5 | 4.5 | 3 | 14.5 |

**Drafting vs journaling each fragment:** native SSE, 10 streams, 200 fragments every 20 ms, with an in-memory journal or one that takes 5 ms per write.

| Fragments | Journal write | p50 ms | p99 ms | max ms | Turn s | Journal appends/turn | Journal KB/turn |
|---|--:|--:|--:|--:|--:|--:|--:|
| Drafted | 0 ms | 1.4 | 7.0 | 21.6 | 4.33 | 3 | 4.7 |
| Drafted | 5 ms | 1.8 | 10.9 | 19.8 | 4.34 | 3 | 4.7 |
| Journaled | 0 ms | 1.9 | 10.1 | 11.0 | 4.36 | 201 | 26.7 |
| Journaled | 5 ms | 6.8 | 18.0 | 53.7 | 5.64 | 201 | 26.7 |

**What the journal columns show:**
- **A turn costs three writes, whatever its length:** the submission (the user message with the turn's invocation), the reply step's result with the committed reply, and the turn's result.
- **A turn that runs longer than the wake-up delay adds a write for each one.** While a turn runs code, Durable Tasks keeps a Durable Jobs wake-up and re-arms it every `RunnableExecutionWakeupDelay` (30 s by default). An earlier run of this matrix with a 1 s delay cost 6–7 writes per 4.3 s turn. The spike keeps the default, because a read of the conversation recovers a crashed turn at once (see "How it works").
- **Journaling each fragment costs one write per fragment and almost six times the bytes.** With 5 ms writes, it delays every fragment by the write and makes the turn 30 % longer, because the model's stream waits for each write. Drafts are unaffected.

**From the behavior tests:**

| Scenario | Native SSE | AG-UI |
|---|---|---|
| The client disconnects every 7 events | 11 connections; 59 of 60 fragments, each once and in order; the commit and the reply once; every grain-side read closed | No resumption. A truncated run, run again, gets `RUN_STARTED` and a snapshot, then continues the open message, or finishes at once if the reply committed meanwhile. Either way there's one turn and one model call |
| The client is away while its draft commits | On return: `draft-committed`, then the reply; no fragment repeated | — |
| The model fails before fragment 8 | `draft-abandoned` (`Abandoned`, "The model failed: …"), then the turn's end (`Failed`) | `TEXT_MESSAGE_END`, a snapshot without the message, `CUSTOM io.oagents.draft.abandoned`, then `RUN_ERROR` (`turn_failed`) |
| The turn is cancelled | `draft-abandoned` ("Cancelled: stopped by the user"), then the turn's end (`Cancelled`) | The same three events, then `RUN_FINISHED` with outcome `cancelled` |
| The silo dies mid-reply, with the client connected | The client learned the draft was lost within 0.1 s of the kill, from the dying activation (see the limits). Over repeated runs, the gateway read again at once when the call failed (`Silo stopping`, `SiloUnavailableException`, `EnumerationAbortedException`), or after 3.0 s of silence (about half of the AG-UI test's runs). The replacement streamed on the same connection | The same, inside the same run: `TEXT_MESSAGE_END`, a snapshot, `CUSTOM`, then the replacement's `TEXT_MESSAGE_START` |
| The silo dies while the client is away | On return: `draft-abandoned` (`PreviousActivation`), then the replacement | — |

## How it works

- **Submitting.**
  - The user message's ID is the turn's ID. `SubmitAsync` appends the message and posts the turn to the grain itself (`RunTurnAsync(message).WithId(message.Id).Post()`), in one journal write.
  - A message that the log already holds starts nothing, so a client can submit it again to attach to its turn.
  - The log deduplicates submissions, not the task ID. Durable Tasks forgets a finished task's result after `ResultRetentionPeriod`, after which the same ID would run the turn again.
- **Running a turn.**
  - The turn's `reply` step opens a draft and writes each fragment to it. In its final synchronous code, it commits the reply and the turn's end, so they are journaled in the same write as the step's result.
  - If a crash interrupts the step, it runs again in the next activation, with a new draft.
  - On a model failure or cancellation, the step abandons the draft with a message, then the turn records its end in a second step. That step is shielded when the turn was cancelled.
- **Reading.**
  - `ReadAsync(epoch, sequence, includeDrafts, resumeDraftId, keepAlive)` returns the log's read, plus a keep-alive whenever the log has had nothing new for `keepAlive`.
  - The gateway sends `epoch:sequence[:draftId:position]` as each event's SSE ID.
  - When a client resumes inside an open draft, the log repeats the draft's items from the start, and the gateway drops the ones the client already has.
  - A draft that committed meanwhile reports `DraftCommitted`, then its entries. A draft whose activation died reports `PreviousActivation`.
- **Re-reading** ([`ConversationReader`](Gateway/ConversationReader.cs)).
  - The gateway reads again from its position when a read fails, ends without `Sealed` (because the activation stopped), or stays silent for 3 s. It leaves the abandoned read to finish in the background.
  - A read activates the grain, which recovers the turn at once rather than after the 30 s wake-up delay. In the crash tests, the replacement reply had committed within 0.5 s of the kill when the gateway's call failed at once, and within 3.5 s when the gateway waited out its silence limit.
- **AG-UI** ([`AgUiRunMapper`](Gateway/AgUiRunMapper.cs)): a run submits the input's last user message, reads the log from the start, and follows one turn.

  | Log event | AG-UI events |
  |---|---|
  | The run starts | `RUN_STARTED`, with `protocolVersion` 1.0 |
  | Entries before `CaughtUp` | `MESSAGES_SNAPSHOT` at `CaughtUp`: the whole conversation, which also drops a partial message left by a broken run |
  | A draft's items | `TEXT_MESSAGE_START`, then a `TEXT_MESSAGE_CONTENT` for each item. The message ID is the draft ID, which is also the committed message's ID |
  | The draft commits, then its message arrives | The tail the reader missed, as one more `TEXT_MESSAGE_CONTENT`, then `TEXT_MESSAGE_END`. If the committed text doesn't extend what was streamed, a snapshot follows. A message that wasn't streamed at all arrives as a complete triad |
  | The draft is abandoned | `TEXT_MESSAGE_END`, then a snapshot without the message, then `CUSTOM io.oagents.draft.abandoned` with `{messageId, reason, message}` |
  | The turn ends | `RUN_FINISHED` (outcome `success` or `cancelled`), or `RUN_ERROR` (`turn_failed`) |
  | The history is reset, or the read fails | `RUN_ERROR` (`history_reset` or `stream_failed`) |

## Problems found, and how they're handled

| # | Problem | Handling | Status |
|---|---|---|---|
| 1 | Closing a draft discards the items its readers haven't read. Readers miss the last fragment of a paced reply, and 67–80 % of an unpaced one | The committed message is authoritative. Native clients replace a draft's fragments with it, and the AG-UI mapper sends the missing tail before `TEXT_MESSAGE_END` | **Handled;** upstream issue 1 |
| 2 | A read whose silo died hangs until `ResponseTimeout` (30 s). Cancelling it then waits for a call to the dead silo. If anything else reactivates the conversation meanwhile, the replacement reply can stream and commit unseen | Each read carries keep-alives (1 s here). The gateway reads again after 3 s of silence, and leaves the dead read to finish in the background | **Mitigated in the prototype;** P2-10 productizes it. Upstream issue 2 |
| 3 | AG-UI over HTTP + SSE has no resumption | AG-UI runs attach instead of resuming. Submitting is idempotent per message ID, and every run restates the conversation with a snapshot. Only native clients resume by position | **Design:** §5.1 and P6-02 |
| 4 | Draft item and abandonment events carry no epoch | The resume token keeps the last epoch seen | **Worked around;** upstream issue 3 |
| 5 | The reason for an abandonment is kept in memory only (for the last 16 drafts). A reader that returns after a crash learns only `PreviousActivation`, without a message | The turn's journaled end, or its replacement reply, is the record | **By design** |
| 6 | Durable Tasks forgets a finished task's result after `ResultRetentionPeriod`, so the same submission would then run the turn again | `SubmitAsync` checks the log for the message ID before it starts a turn | **Design:** P2-10 |
| 7 | Journaling each fragment costs one write per fragment and almost six times the bytes, and slows the turn when writes take time | Fragments go to drafts. Only the committed message is journaled | **Confirmed** (the measurements) |

## Recommendations

- **Design plan §5.1 (Streaming)** should say:
  - Fragments stream through a draft on the conversation log, and the reply commits as one entry together with the turn step's result.
  - Fragments are provisional, and the committed message is authoritative.
  - Native clients resume from `epoch:sequence[:draftId:position]`.
  - AG-UI clients don't resume; they run again and attach to their turn, which is restated by a snapshot.
  - Abandonments are reported with a reason.
  - Reads carry keep-alives, so the gateway notices a dead silo within seconds.
- **P2-10** (streaming drafts to clients) productizes:
  - the conversation read with keep-alives, and the resume token;
  - the resilient reader, which reads again on a failure, an unsealed end or silence, and abandons dead reads in the background;
  - idempotent submission, guarded by the log;
  - the draft-streaming step;
  - the "commit is authoritative" rule for clients.
  
  It also adds metrics: fragments streamed vs delivered with the commit, re-reads by reason, and time to detect a dead read. The keep-alive interval and silence limit become settings: here they are 1 s and 3 s, and each idle read costs one small message per interval.
- **P2-11** (gateway v1):
  - Send SSE comment lines as keep-alives to clients, so proxies and ingresses don't time out idle streams. ASP.NET Core's SSE formatter can't write comments, and AG-UI allows no other event.
  - A gateway co-hosted in a silo also learns of dead silos from membership (upstream issue 2). A gateway that runs as a client relies on the silence limit.
- **P6-02** (AG-UI endpoint):
  - Adopt the mapping above.
  - Check every event against the published schema in CI.
  - Add `interrupt` outcomes for approvals, and tool-call and reasoning events.
  - Bound the restating snapshot: skip it when the run's input already matches the log, or window it by history retention, because today a run restates the whole conversation.
- **P0-06** (Kubernetes): measure failover with a real pod kill, which runs no shutdown: how long until the silence limit or membership notices it. Check ingress idle timeouts with SSE keep-alives.
- **P0-10:** file the three upstream issues, and add these rows to the baseline.

**Limits of this spike:**
- One machine runs an in-process cluster, with an in-memory journal or a latency model of a remote one, and HTTP over loopback. The model is scripted.
- A crash is an in-process silo kill, which still runs part of the silo's shutdown. The dying activation abandons its own draft ("The activation stopped."), and the gateway's call often fails at once with "Silo stopping". After a real crash, readers depend on the keep-alive (or on membership), and the draft is reported as `PreviousActivation`. The tests accept both outcomes.
- AG-UI is covered for text messages and the run lifecycle only: no tool calls, reasoning, state or interrupts. The consumer is the spike's own implementation of the 1.0 rules, not a CopilotKit client.
- Each turn has one reply, and a conversation streams one draft at a time.

## Running it

```bash
dotnet test --project spikes/S3-Streaming --output Detailed    # the schema test downloads the AG-UI schema, and skips if it can't
OAGENTS_S3_BENCH=1 OAGENTS_S3_BENCH_OUT=results.md dotnet test --project spikes/S3-Streaming --filter-class Spikes.Streaming.Tests.Benchmarks
```
