# Upstream issues for dotnet/orleans

Problems that spike S3 found in Orleans `10.0.0-nightly.20261130.2` and `Microsoft.Orleans.Durable` `…alpha.1` (dotnet/orleans `8ff8c03`). Each is drafted below, ready to file in P0-10 with S1's two ([S1 UPSTREAM.md](../S1-DurableTurn/UPSTREAM.md)) and S2's seven ([S2 UPSTREAM.md](../S2-Messaging/UPSTREAM.md)). Each one names the test that reproduces it; [FINDINGS.md](FINDINGS.md) says how Oagents works around it until it's fixed.

---

## 1. Durable log drafts: closing a draft discards the items its followers haven't read

**Repro:** `NativeStreamingTests.AReplyStreamsFragmentByFragmentAndCommitsAsOneJournalEntry`, and the unpaced rows of `Benchmarks`. A durable task step streams a model's reply into a draft and commits it in its final synchronous code, as the Durable Tasks README recommends:

```csharp
var draft = log.BeginDraft();
await foreach (var update in chatClient.GetStreamingResponseAsync(history, options, cancellationToken))
{
    draft.Write(ConversationEntry.Delta(turnId, update.Text));
}

draft.Commit(ConversationEntry.Assistant(messageId, turnId, text), ConversationEntry.TurnEnded(turnId, TurnStatus.Completed));
```

A grain method returns `log.ReadAsync(fromSequence, epoch, includeDrafts: true, resumeDraftId)` to a client as an `IAsyncEnumerable`.

**Result:** the reader receives `DraftCommitted` without the items written just before the commit. When the model pauses 20 ms between fragments, 199 of 200 arrive. When it writes 2,000 fragments without pausing, 20–33 % arrive. `Commit` and `Abandon` close the draft and release its items, and `TryGetDraftItemEvent` serves items only from open drafts, so whatever a follower hasn't read yet is gone.

A reader that treats the committed entries as authoritative loses nothing. But a UI shows the reply's last words late, in one jump, and a fast producer streams almost nothing.

**Expected:** a follower receives every item of a draft it follows before the draft's outcome. For example, a closed draft could keep its items until the followers it had when it closed have read them (within a size or time limit), or the outcome event could carry the follower's unread items. Otherwise, document that a follower can miss a draft's last items and that the outcome is authoritative.

---

## 2. `IAsyncEnumerable` grain calls: a caller learns that the enumeration's silo died only after the response timeout

**Repro:** `NativeStreamingTests.ASiloCrashMidStreamIsReportedAndTheReplyStreamsAgainOnTheSameConnection`, without the keep-alive that the spike adds to each read. An `IClusterClient` enumerates a grain method that returns `IAsyncEnumerable<T>`, and the silo that hosts the grain dies while the enumeration waits for its next item.

**Result:** the pending `MoveNextAsync` completes only when the client's `ResponseTimeout` (30 s by default) expires: with `TimeoutException`, or with `OrleansMessageRejectionException` ("Silo stopping") after as long if the silo is shutting down. Meanwhile the grain recovered on another silo within a second, so the caller could have read it again. The enumeration's target long-polls and answers with a heartbeat every `ResponseTimeout / 2`, so the protocol already tells a live idle target from a dead one, but the caller doesn't use it.

Two things make it worse:
- **Cancelling doesn't release the caller.** Cancelling the enumeration completes the pending call at once, but `AsyncEnumeratorProxy.MoveNextAsync` then awaits `DisposeAsync` on the target before it rethrows. For a target that is gone, that takes up to another `ResponseTimeout`.
- **A client never breaks its requests to a dead silo.** `OutsideRuntimeClient.BreakOutstandingMessagesToSilo` has no caller, and a request routed through a gateway doesn't know its target silo. A caller inside a silo does break them: `SiloConnectionMaintainer` does so when membership declares the silo dead.

So a gateway that is an Orleans client and streams grain enumerations to its users can't detect a dead silo faster than `ResponseTimeout` unless each enumeration carries keep-alives of its own.

**Expected:**
- A liveness limit per enumeration, using the existing heartbeats: fail a `MoveNext` that has received neither an item nor a heartbeat within a multiple of the long-poll period. Make it configurable per request, as `WithBatchSize` is.
- Don't wait for the remote dispose when an enumeration fails or is cancelled: send it and move on, or bound the wait.

---

## 3. Durable log: draft item and abandonment events carry no epoch

**Repro:** any read with `includeDrafts: true`, such as `NativeStreamingTests.ReconnectingWithLastEventIdLosesAndDuplicatesNothing`.

**Result:** `LogEvent<T>.Epoch` is documented as "the epoch of the history which the event belongs to. Pass it with a sequence number to resume reading." Entries and `DraftCommitted` carry it, but `DraftItem` and `DraftAbandoned` events leave it 0 (`DurableLog.TryGetDraftItemEvent` and the abandonment branch of the followed-draft outcomes). A reader that resumes with the epoch of the last event it received passes 0, which means "the current history", so it doesn't notice if the history it was reading was replaced.

**Expected:** every event carries its history's epoch, or the documentation says which events do.
