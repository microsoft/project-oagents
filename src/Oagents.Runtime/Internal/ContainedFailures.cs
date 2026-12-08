using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Options;
using Orleans.Durable.Messaging;
using Orleans.Durable.Messaging.Configuration;

namespace Oagents.Runtime;

/// <summary>A handler's failure, which ends its event's attempt.</summary>
/// <param name="Reason">What failed: the exception's type and message.</param>
/// <param name="Permanent">Whether no retry can succeed, so the event is dead-lettered at once.</param>
/// <param name="ErrorType">The exception's type, by its full name, which the span of the event's handling reports.</param>
internal sealed record HandlerFailure(string Reason, bool Permanent, string ErrorType)
{
    // A denial meets the same policies and interceptors again: only a redrive, once they allow it, gets past it.
    public static HandlerFailure Of(Exception exception, bool permanent = false) =>
        new(
            $"{exception.GetType().Name}: {exception.Message}",
            permanent
                || exception is PermanentFailureException or StagingException or OperationDeniedException
                || exception is AgentRequestException { Failure: AgentRequestFailure.Denied },
            exception.GetType().FullName ?? exception.GetType().Name);
}

/// <summary>
/// The failures that a silo's agents couldn't contain where they happened, because the handler had changed state, or the turn
/// had begun to commit. Those fail the activation, which discards the change, and the inbox runs the event's delivery again
/// after its recovery: then the dispatcher finds the failure here and contains it, without handling the event again.
/// </summary>
/// <remarks>
/// <para>
/// A failure is found by its delivery: the agent, the message's id, and the time it was sent, which every redelivery of one
/// send keeps. It stays while the delivery can run again, since its containment commits only with the inbox's next journal
/// write: another failure in the same batch discards it, and the next recovery runs the delivery again. Once the containment
/// commits, the inbox never runs that send again.
/// </para>
/// <para>
/// The inbox runs the delivery again within seconds, usually on the same silo. If the agent comes back on another silo, the
/// handler runs again there: a failure that repeats is contained once it meets its record.
/// </para>
/// </remarks>
internal sealed class ContainedFailures(AgentRuntime runtime, IOptions<DurableMessagingOptions> messaging)
{
    private const int MostKept = 100_000;
    private static readonly TimeSpan SweepEvery = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<(GrainId Agent, MessageId Id, DateTimeOffset SentAt), (HandlerFailure Failure, DateTimeOffset At)> _failures = new();
    private long _nextSweep;

    // The inbox runs a delivery whose activation failed again for as long as it retries it, and then dead-letters it.
    private TimeSpan KeepFor => messaging.Value.InboxRetryTimeout + TimeSpan.FromHours(1);

    public void Add(GrainId agent, InboxMessage delivery, HandlerFailure failure)
    {
        var now = runtime.Time.GetUtcNow();
        Sweep(now);
        _failures[(agent, delivery.Envelope.MessageId, delivery.SentAt)] = (failure, now);
    }

    public bool TryGet(GrainId agent, InboxMessage delivery, [NotNullWhen(true)] out HandlerFailure? failure)
    {
        if (_failures.TryGetValue((agent, delivery.Envelope.MessageId, delivery.SentAt), out var kept) && runtime.Time.GetUtcNow() - kept.At <= KeepFor)
        {
            failure = kept.Failure;
            return true;
        }

        failure = null;
        return false;
    }

    private void Sweep(DateTimeOffset now)
    {
        var next = Interlocked.Read(ref _nextSweep);
        if (now.UtcTicks < next && _failures.Count < MostKept)
        {
            return;
        }

        Interlocked.Exchange(ref _nextSweep, (now + SweepEvery).UtcTicks);
        foreach (var (key, value) in _failures)
        {
            if (now - value.At > KeepFor)
            {
                _failures.TryRemove(key, out _);
            }
        }

        // A flood of failures that change state, which each restart an agent, keeps the newest: the others run again.
        if (_failures.Count >= MostKept)
        {
            foreach (var (key, _) in _failures.OrderBy(entry => entry.Value.At).Take(MostKept / 10))
            {
                _failures.TryRemove(key, out _);
            }
        }
    }
}

/// <summary>A refusal where a handler stages an event, which retrying can't change: if the handler lets it escape, its event is dead-lettered.</summary>
internal sealed class StagingException(string message) : InvalidOperationException(message);
