using System.Text;

namespace Oagents.Testing;

/// <summary>An event that an agent's inbox accepted: the agent, and the event.</summary>
/// <param name="Receiver">The agent whose inbox accepted the event.</param>
/// <param name="Event">The event.</param>
public sealed record Delivery(AgentId Receiver, AgentEvent Event);

/// <summary>
/// The events that the agents' inboxes accept, in the order they accept them, and the deliveries that the test withholds.
/// </summary>
/// <remarks>
/// <para>
/// Each silo records the events that clients and agents deliver to its agents: a delivery that the receiver's inbox accepts,
/// once, however many times its sender delivers it. An event that the inbox turns away, as when it's full, isn't recorded until
/// a later delivery of it is accepted.
/// </para>
/// <para>
/// An event that an agent sends itself, such as a retry of an event that its handler failed, or an event it schedules for
/// itself, goes straight to its inbox, so it's neither recorded nor withheld.
/// </para>
/// </remarks>
public sealed class DeliveryLog
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);

    private readonly Lock _lock = new();
    private readonly List<Delivery> _deliveries = [];
    private readonly List<Waiter> _waiters = [];
    private readonly List<Func<Delivery, bool>> _withheld = [];

    internal DeliveryLog()
    {
    }

    /// <summary>Gets the deliveries so far, in the order the inboxes accepted them.</summary>
    public IReadOnlyList<Delivery> All
    {
        get
        {
            lock (_lock)
            {
                return [.. _deliveries];
            }
        }
    }

    /// <summary>Waits for a delivery: the first that matches, whether it's already recorded or not.</summary>
    /// <param name="match">Whether a delivery is the one to wait for.</param>
    /// <param name="timeout">How long to wait: 15 seconds, unless set.</param>
    /// <param name="cancellationToken">Stops the wait.</param>
    /// <returns>The delivery.</returns>
    /// <exception cref="TimeoutException">No delivery matched in time.</exception>
    public async Task<Delivery> WaitForAsync(Func<Delivery, bool> match, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(match);
        var waiter = new Waiter(match);
        lock (_lock)
        {
            foreach (var delivery in _deliveries)
            {
                if (match(delivery))
                {
                    return delivery;
                }
            }

            _waiters.Add(waiter);
        }

        try
        {
            return await waiter.Found.Task.WaitAsync(timeout ?? DefaultTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException exception)
        {
            throw new TimeoutException($"No delivery matched within {timeout ?? DefaultTimeout}. {Describe()}", exception);
        }
        finally
        {
            lock (_lock)
            {
                _waiters.Remove(waiter);
            }
        }
    }

    /// <summary>
    /// Withholds the deliveries that match, until the returned handle is disposed: each fails before it reaches its receiver's
    /// inbox, as if the receiver were unreachable, so its sender delivers it again later.
    /// </summary>
    /// <param name="withhold">Whether to withhold a delivery.</param>
    /// <returns>A handle, which stops withholding them when it's disposed.</returns>
    /// <remarks>
    /// An agent's outbox delivers an event again after
    /// <see cref="Orleans.Durable.Messaging.Configuration.DurableMessagingOptions.RetryInitialInterval"/>, a second unless
    /// set, and waits longer after each attempt. The client delivers its own event again after a second, waiting twice as
    /// long each time, and fails the call that sends it after five retries.
    /// </remarks>
    public IDisposable Withhold(Func<Delivery, bool> withhold)
    {
        ArgumentNullException.ThrowIfNull(withhold);
        lock (_lock)
        {
            _withheld.Add(withhold);
        }

        return new Withholding(this, withhold);
    }

    internal bool IsWithheld(Delivery delivery)
    {
        Func<Delivery, bool>[] withheld;
        lock (_lock)
        {
            if (_withheld.Count == 0)
            {
                return false;
            }

            withheld = [.. _withheld];
        }

        return withheld.Any(withhold => withhold(delivery));
    }

    internal void Add(Delivery delivery)
    {
        List<(Waiter Waiter, Exception? Failure)> found = [];
        lock (_lock)
        {
            _deliveries.Add(delivery);
            foreach (var waiter in _waiters)
            {
                try
                {
                    if (waiter.Match(delivery))
                    {
                        found.Add((waiter, null));
                    }
                }
                catch (Exception exception)
                {
                    found.Add((waiter, exception));
                }
            }

            foreach (var (waiter, _) in found)
            {
                _waiters.Remove(waiter);
            }
        }

        foreach (var (waiter, failure) in found)
        {
            if (failure is null)
            {
                waiter.Found.TrySetResult(delivery);
            }
            else
            {
                waiter.Found.TrySetException(failure);
            }
        }
    }

    private string Describe()
    {
        Delivery[] deliveries;
        lock (_lock)
        {
            deliveries = [.. _deliveries];
        }

        if (deliveries.Length == 0)
        {
            return "No inbox has accepted an event.";
        }

        var description = new StringBuilder($"{deliveries.Length} deliveries, the last: ");
        foreach (var delivery in deliveries.TakeLast(10))
        {
            description.AppendLine().Append($"  {delivery.Event.Type} '{delivery.Event.Id}' from {delivery.Event.Source} to {delivery.Receiver}");
        }

        return description.ToString();
    }

    private sealed class Waiter(Func<Delivery, bool> match)
    {
        public Func<Delivery, bool> Match { get; } = match;

        public TaskCompletionSource<Delivery> Found { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Withholding(DeliveryLog log, Func<Delivery, bool> withhold) : IDisposable
    {
        public void Dispose()
        {
            lock (log._lock)
            {
                log._withheld.Remove(withhold);
            }
        }
    }
}
