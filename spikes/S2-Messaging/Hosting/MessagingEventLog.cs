using System.Collections.Concurrent;
using Orleans.Durable.Messaging;
using Orleans.Durable.Messaging.Diagnostics;

namespace Spikes.Messaging.Hosting;

/// <summary>Observes Orleans messaging transitions on every silo of the process, and injects delivery faults.</summary>
public sealed class MessagingEventLog : IObserver<MessagingEvents.MessagingEvent>, IDisposable
{
    private readonly IDisposable _subscription;
    private readonly ConcurrentDictionary<GrainId, int> _received = new();
    private int _backpressureRetries;
    private int _otherRetries;

    public MessagingEventLog() => _subscription = MessagingEvents.AllEvents.Subscribe(this);

    /// <summary>Fails a delivery attempt when this returns true, as a transport fault would; the sender retries it.</summary>
    public Func<InboxMessage, bool>? FailDelivery { get; set; }

    /// <summary>Deliveries rescheduled because the receiver's inbox was full.</summary>
    public int BackpressureRetries => Volatile.Read(ref _backpressureRetries);

    /// <summary>Deliveries rescheduled for any other reason, such as a failed call.</summary>
    public int OtherRetries => Volatile.Read(ref _otherRetries);

    /// <summary>How many deliveries <paramref name="receiver"/>'s inbox received, accepted or not.</summary>
    public int ReceivedBy(GrainId receiver) => _received.GetValueOrDefault(receiver);

    public void Reset()
    {
        _received.Clear();
        Volatile.Write(ref _backpressureRetries, 0);
        Volatile.Write(ref _otherRetries, 0);
    }

    public void OnNext(MessagingEvents.MessagingEvent value)
    {
        switch (value)
        {
            case MessagingEvents.OutboxRetryScheduled retry when retry.Error.Contains("backpressured", StringComparison.OrdinalIgnoreCase):
                Interlocked.Increment(ref _backpressureRetries);
                break;
            case MessagingEvents.OutboxRetryScheduled:
                Interlocked.Increment(ref _otherRetries);
                break;
            case MessagingEvents.InboxMessageReceiving receiving:
                _received.AddOrUpdate(receiving.GrainContext.GrainId, 1, static (_, count) => count + 1);
                if (FailDelivery?.Invoke(receiving.Message) is true)
                {
                    throw new InvalidOperationException($"Injected delivery fault for {receiving.Message.Envelope.MessageId}.");
                }

                break;
        }
    }

    public void OnError(Exception error)
    {
    }

    public void OnCompleted()
    {
    }

    public void Dispose() => _subscription.Dispose();
}
