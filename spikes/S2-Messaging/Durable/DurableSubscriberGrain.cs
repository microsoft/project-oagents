using System.Buffers.Binary;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Durable.Journaling;
using Orleans.Durable.Messaging;

namespace Spikes.Messaging.Durable;

/// <summary>
/// Handles topic events from its durable inbox. The effect (the applied-event dictionary) commits with the inbox's
/// completion record in one journal write, so a redelivered or recovered message applies at most once.
/// </summary>
public sealed class DurableSubscriberGrain : DurableGrain, IDurableSubscriber
{
    private readonly IOutbox _outbox;
    private readonly IMessagingDiagnostics _diagnostics;
    private readonly DeliveryProbe _probe;
    private readonly SpikeSettings _settings;
    private readonly IDurableDictionary<string, int> _applied;
    private readonly ReorderBuffer _reorder;
    private readonly string _key;

    public DurableSubscriberGrain(
        IInbox inbox,
        IOutbox outbox,
        IMessagingDiagnostics diagnostics,
        DeliveryProbe probe,
        SpikeSettings settings,
        [FromKeyedServices(Subjects.TopicEvent)] MessageType<TopicEvent> eventType,
        [FromKeyedServices("applied")] IDurableDictionary<string, int> applied,
        [FromKeyedServices("reorder-released")] IDurableDictionary<string, long> released,
        [FromKeyedServices("reorder-held")] IDurableDictionary<string, TopicEvent> held)
    {
        _outbox = outbox;
        _diagnostics = diagnostics;
        _probe = probe;
        _settings = settings;
        _applied = applied;
        _reorder = new ReorderBuffer(released, held);
        _key = this.GetPrimaryKeyString();

        // Registered during construction, so messages recovered from the journal find the handler.
        inbox.Register(eventType, this, static (evt, grain, context, cancellationToken) => grain.HandleAsync(evt, context, cancellationToken));
    }

    public override Task OnActivateAsync(CancellationToken cancellationToken)
    {
        _probe.Activated(_key);
        return base.OnActivateAsync(cancellationToken);
    }

    public Task<SubscriberSnapshot> GetSnapshotAsync() => Task.FromResult(new SubscriberSnapshot(
        RuntimeIdentity,
        new Dictionary<string, int>(_applied),
        [.. _diagnostics.InboxDeadLetters.Select(letter => new DeadLetter(letter.Message.Envelope.MessageId.ToString(), letter.Reason, letter.AttemptCount))],
        _reorder.Held));

    private async ValueTask HandleAsync(TopicEvent evt, IInboxHandlerContext context, CancellationToken cancellationToken)
    {
        _probe.Attempted(_key, evt);
        if (evt.Behavior == EventBehavior.Reject)
        {
            context.Fail($"{_key} rejects {evt.Id}.");
            return;
        }

        // Fallible, asynchronous work first, staging nothing; then stage the effects and complete with no await in between.
        try
        {
            await _settings.HandlersMayStart.WaitAsync(cancellationToken);
            if (evt.Behavior == EventBehavior.Throw)
            {
                // Escaping to the inbox, this fails the activation to discard what the attempt staged; recovery charges an
                // attempt to every due message and retries them together.
                throw new InvalidOperationException($"{_key} can't handle {evt.Id}.");
            }

            if (_settings.DelayFor(_key) is { Ticks: > 0 } delay)
            {
                await Task.Delay(delay, cancellationToken);
            }
        }
        catch (InvalidOperationException exception) when (_settings.ContainHandlerFailures)
        {
            RetryLater(context, exception);
            return;
        }

        var ready = Subjects.SequenceOf(context.Message) is { } sequence ? _reorder.Accept(sequence, evt) : [evt];
        foreach (var next in ready)
        {
            _applied[next.Id] = _applied.TryGetValue(next.Id, out var count) ? count + 1 : 1;
            _probe.Applied(_key, next);
        }

        context.Complete();
    }

    /// <summary>
    /// Contains a failed attempt, as an Oagents dispatcher would. Nothing is staged yet, so completing the delivery commits
    /// only a copy of it which this grain sends itself for later, in one journal write: the activation stays up, the other
    /// messages flow, and only this event reaches the dead letters once its attempts run out.
    /// </summary>
    private void RetryLater(IInboxHandlerContext context, Exception exception)
    {
        var attempt = Subjects.AttemptOf(context.Message);
        if (attempt >= _settings.MaxAttempts)
        {
            context.Fail($"{_key} gave up after {attempt} attempts: {exception.Message}");
            return;
        }

        var envelope = context.Message.Envelope;
        var headers = envelope.Headers is null ? [] : new Dictionary<string, byte[]>(envelope.Headers);
        headers[Subjects.AttemptHeader] = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(headers[Subjects.AttemptHeader], attempt + 1);
        _outbox.Send(new OutboxMessage
        {
            Envelope = envelope with
            {
                MessageId = new MessageId(envelope.MessageId.Key.CreateChildKey($"attempt-{attempt + 1}")),
                Headers = headers,
                DeliverAt = DateTimeOffset.UtcNow + _settings.RetryDelay * attempt,
            },
            ReceiverId = this.GetGrainId(),
        });
        context.Complete();
    }
}
