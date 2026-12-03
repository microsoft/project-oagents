# Upstream issues for dotnet/orleans

Problems that spike S2 found in `Microsoft.Orleans.Durable` and `Microsoft.Orleans.Streaming.NATS` `10.0.0-nightly.20261130.2.alpha.1` (dotnet/orleans `8ff8c03`). Each is drafted below, ready to file in P0-10 with S1's two ([S1 UPSTREAM.md](../S1-DurableTurn/UPSTREAM.md)). Each one names the test that reproduces it; [FINDINGS.md](FINDINGS.md) says how Oagents works around it until it's fixed.

---

## 1. Durable messaging: a handler exception dead-letters every message that was due with it

**Repro:** `DurableFanOutTests.AnEscapingHandlerExceptionDeadLettersEveryMessageDueWithIt`. Ten messages reach one grain's inbox, `InboxRetryTimeout` is 3 s, and the handler throws for the third:

```csharp
inbox.Register(eventType, this, static (evt, grain, context, cancellationToken) =>
{
    if (evt.Sequence == 3) throw new InvalidOperationException("poison");
    grain.Apply(evt);
    context.Complete();
    return ValueTask.CompletedTask;
});
```

**Result:** all ten messages are dead-lettered after about 3 s, with the reason "The activation stopped without recording the outcome of an attempt". Seven of them never reached the handler. Along the way:

- Each failed attempt fails the activation: the poison ran 6 times and the grain activated 7 times.
- Each recovery charges an attempt to every due message, so all ten share the poison's retry schedule. The batch aborts at the poison every time, so the messages after it never run, and the effects staged before it are discarded.
- A grain call that reaches the activation while it fails gets the handler's exception (`InvalidOperationException: The inbox handler for message '…' ended without an outcome…`).

With the default `InboxRetryTimeout` of 6 hours, one poison message stops the grain from processing anything for 6 hours, then dead-letters everything that was due with it.

**Expected:** only the message whose handler threw is charged, backed off and eventually dead-lettered; the others are processed. For example, after a failed attempt, recovery could process the due messages one per write until the failing one is identified.

**Also asked:** expose the attempt count (and the time of the first failure) on `IInboxHandlerContext`, so a handler can `Fail` a message after N attempts instead of waiting for `InboxRetryTimeout`.

---

## 2. Durable messaging: retries can't be faster than about a second, and backpressure retries ignore the receiver's capacity

**Repro:** `OrderedTopicTests` (fault injection) and the overload rows of `Benchmarks.FanOut`.

**Result:**

- `MessagingPump.RecheckDelay`, an internal constant of 1 s, bounds every wake-up for work that's due later: a delivery retry, a backpressured delivery, a handler retry and a `DeliverAt` message. With `RetryInitialInterval` at 50 ms, a delivery that fails once still arrives about 1 s late.
- A backpressured delivery backs off exponentially per message, up to 64 × `RetryInitialInterval` (64 s by default), and nothing tells the sender when the receiver has room again. A receiver at `MaxCapacity` therefore sits idle between retry waves. With a 5 ms handler, 600 messages and `MaxCapacity` 100, throughput fell to 19 deliveries/s (171/s with room for all of them) and p99 latency rose to 32 s (3.5 s), with 1,420 backpressure retries.

**Asked:** make `RecheckDelay` configurable, or time live activations' retries with a timer. Retry a backpressured delivery when the receiver has capacity: a receiver-driven wake-up, a retry-after hint in the `Backpressured` answer, or a short, capped backoff for backpressure alone.

---

## 3. NATS streams: a publish that JetStream rejects completes successfully, and the event is lost

**Repro:** `StreamFanOutTests.APublishWhichJetStreamRejectsSucceedsAndTheEventIsLost` lowers the stream's maximum message size below the event's, then publishes.

**Result:** `IAsyncStream.OnNextAsync` completes without an exception and the event never arrives. `NatsConnectionManager.EnqueueMessage` calls `TryPublishAsync` and only logs a failed acknowledgement.

**Expected:** `OnNextAsync` faults when JetStream doesn't acknowledge the message, for example with `ack.EnsureSuccess()`, so the producer can retry.

---

## 4. NATS streams: throughput stalls at one batch per 10 s once a batch is unacknowledged

*Already reported as dotnet/orleans#11572, with the same analysis; P0-10 adds these measurements there as a comment.*

**Repro:** the stream rows of `Benchmarks.FanOut`: default `BatchSize` against `BatchSize` 1,000.

**Result:** under a burst, a partition delivers about 100 messages every 10 s, about 10 events/s. The provider sets the consumer's `MaxAckPending` to `BatchSize` (100) and acknowledges messages only when `SimpleQueueCache` purges a bucket, a tenth of the cache (409 messages by default), after every subscription has moved past it. With 100 messages unacknowledged, the next `FetchNoWaitAsync(Expires = 10 s)` waits out its full expiry, and the pulling agent purges, and so acknowledges, only after it returns. With one topic and ten subscribers, a burst of 900 events was delivered at 111 deliveries/s, with p99 latency of 81 s; raising `BatchSize` to 1,000 removes the stall (42,331 deliveries/s, p99 112 ms).

**Asked:** acknowledge independently of the fetch, after delivery; set `MaxAckPending` above the cache's bucket size, or separately from `BatchSize`; or fetch with a short expiry while messages await acknowledgement.

---

## 5. NATS streams: recovery from a silo crash waits for JetStream's AckWait, and every delivered event is redelivered

**Repro:** `StreamFanOutTests.ASiloCrashLosesNoEventButRedeliversAfterTheAckWait` kills the silo that runs the topic's pulling agent.

**Result:** no event is lost, but delivery resumes about 50 s after the kill, and each subscriber receives again every event delivered before it (all 456–468 of them, over four runs). The new pulling agent reuses the durable consumer, so JetStream redelivers its pending messages only when their `AckWait` (30 s, the consumer default) expires; the provider doesn't expose `AckWait`. And nothing delivered before the crash had been acknowledged: see issue 4.

**Asked:** expose `AckWait` and `MaxAckPending` in `NatsOptions`, and acknowledge promptly once every subscription has the message.

---

## 6. NATS streams: a failing handler blocks its subscription, then the event is dropped without a dead letter

**Repro:** `StreamFanOutTests.AFailingHandlerBlocksItsSubscriptionUntilTheEventIsSkippedWithoutADeadLetter`, with `MaxEventDeliveryTime` 2 s.

**Result:** the subscription retries the event until `MaxEventDeliveryTime` (one minute by default), holding back every later event (the next one waited 2.4–4.5 s with `MaxEventDeliveryTime` at 2 s), then `NoOpStreamDeliveryFailureHandler` skips it. Nothing records the event. `NatsAdapterFactory.StreamFailureHandlerFactory` is protected, so an application can't supply a failure handler without subclassing the factory.

**Asked:** a configurator method for the delivery failure handler, and optionally a built-in handler that republishes failed events to a JetStream dead-letter subject.

---

## 7. NATS streams: WorkQueue retention allows no replay and no other consumers

**Repro:** `NatsConnectionManager.BuildStreamConfig` creates the stream with `Retention = Workqueue`, and `NatsAdapter.IsRewindable` is `false` ("We will make it rewindable later"). Creating a second consumer on the provider's stream fails: JetStream returns error 10100, "filtered consumer not unique on workqueue stream", for any filter that overlaps a partition's.

**Result:** a subscription can't rewind, a new subscriber can't read history, and nothing outside Orleans, such as an analytics job or a consumer in another language, can read the provider's stream.

**Asked:** a retention option (Limits or Interest) and rewindable subscriptions.
