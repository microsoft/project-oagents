using Orleans.Concurrency;
using Orleans.Durable.Journaling;
using Orleans.Durable.Messaging;

namespace Oagents.Runtime;

/// <summary>An agent's dead letters, through the grain extension that every agent installs.</summary>
[Alias("oagents.dead-letters")]
internal interface IDeadLettersExtension : IGrainExtension
{
    /// <summary>Gets the agent's dead letters, which only reads.</summary>
    [Alias("get"), AlwaysInterleave]
    Task<DeadLetterRecord[]> GetAsync();

    [Alias("redrive")]
    Task<bool> RedriveAsync(string id);

    [Alias("discard")]
    Task<bool> DiscardAsync(string id);
}

/// <summary>A dead letter on the wire: its event as the CloudEvents protobuf bytes, which only clients decode.</summary>
[GenerateSerializer, Immutable, Alias("oagents.dead-letter.v1")]
internal sealed record DeadLetterRecord(
    [property: Id(0)] string Id,
    [property: Id(1)] DeadLetterKind Kind,
    [property: Id(2)] string? Receiver,
    [property: Id(3)] byte[]? Payload,
    [property: Id(4)] string Reason,
    [property: Id(5)] int Attempts,
    [property: Id(6)] DateTimeOffset DeadLetteredAt,
    [property: Id(7)] string? Sender = null);

/// <summary>
/// The dead letters of one activation of an agent, which redrives and discards them with a journal write of its own. A write
/// can interleave with a handler that awaits, as a delivery's can, so it commits nothing a handler staged: the turn holds
/// its events until the handler returns.
/// </summary>
internal sealed class DeadLettersExtension(
    AgentContext agent,
    GrainId grain,
    IMessagingDiagnostics diagnostics,
    IOutbox outbox,
    SentEvents sent,
    OrderedStreams ordering,
    IDurableStateManager state) : IDeadLettersExtension
{
    public Task<DeadLetterRecord[]> GetAsync()
    {
        var unhandled = diagnostics.InboxDeadLetters
            .OrderBy(letter => letter.DeadLetteredAt)
            .Select(letter => new DeadLetterRecord(
                letter.Message.Envelope.MessageId.ToString(),
                DeadLetterKind.Unhandled,
                Receiver: null,
                EventPayload(letter.Message.Envelope),
                letter.Reason,

                // The event's attempts, which its retry copies count: the inbox counts a message's, recoveries included.
                EventEnvelopes.AttemptOf(letter.Message.Envelope),
                letter.DeadLetteredAt));
        var undelivered = diagnostics.OutboxDeadLetters
            .OrderBy(letter => letter.DeadLetteredAt)
            .Select(letter => new DeadLetterRecord(
                letter.Message.Envelope.MessageId.ToString(),
                DeadLetterKind.Undelivered,
                agent.Runtime.Resolver.TryGetAgentId(letter.Message.ReceiverId, out var receiver) ? receiver.ToString() : null,
                EventPayload(letter.Message.Envelope),
                letter.Reason,
                letter.AttemptCount,
                letter.DeadLetteredAt));
        var missing = ordering.Missed.Select(entry => new DeadLetterRecord(
            entry.Id,
            DeadLetterKind.Missing,
            Receiver: null,
            Payload: null,
            entry.Missed.First == entry.Missed.Last
                ? $"Event {entry.Missed.First} of the ordered events that '{entry.Missed.Sender}' sends agent '{agent.Id}' never arrived: the agent gave up waiting for it, and went on with the later ones."
                : $"Events {entry.Missed.First} to {entry.Missed.Last} of the ordered events that '{entry.Missed.Sender}' sends agent '{agent.Id}' never arrived: the agent gave up waiting for them, and went on with the later ones.",
            Attempts: 0,
            entry.Missed.MissedAt,
            entry.Missed.Sender));
        return Task.FromResult<DeadLetterRecord[]>([.. unhandled, .. undelivered, .. missing]);
    }

    public async Task<bool> RedriveAsync(string id)
    {
        if (ordering.Missed.Any(entry => entry.Id == id))
        {
            throw new InvalidOperationException(
                $"Dead letter '{id}' of agent '{agent.Id}' is of events that never reached it, so it can't be redriven: their sender's undelivered dead letters can have them.");
        }

        if (!TryParse(id, out var messageId))
        {
            return false;
        }

        if (diagnostics.InboxDeadLetters.FirstOrDefault(letter => letter.Message.Envelope.MessageId == messageId) is { } unhandled)
        {
            outbox.Send(EventEnvelopes.RedriveOf(unhandled.Message, grain, agent.Time.GetUtcNow()));
            diagnostics.RemoveInboxDeadLetter(messageId);
        }
        else if (diagnostics.OutboxDeadLetters.FirstOrDefault(letter => letter.Message.Envelope.MessageId == messageId) is { Message.ReceiverId.IsDefault: false } undelivered
            && agent.Runtime.Resolver.TryGetAgentId(undelivered.Message.ReceiverId, out var receiver))
        {
            // The same message again: the receiver's inbox recognizes it, if an attempt that the outbox gave up on reached it.
            sent.Redrive(outbox, undelivered.Message, receiver);
            diagnostics.RemoveOutboxDeadLetter(messageId);
        }
        else
        {
            return false;
        }

        await state.WriteStateAsync();
        agent.Runtime.Instruments.DeadLetterOperation(agent.Id.Type, "redrive");
        return true;
    }

    public async Task<bool> DiscardAsync(string id)
    {
        if (!ordering.RemoveMissed(id)
            && (!TryParse(id, out var messageId) || !(diagnostics.RemoveInboxDeadLetter(messageId) || diagnostics.RemoveOutboxDeadLetter(messageId))))
        {
            return false;
        }

        await state.WriteStateAsync();
        agent.Runtime.Instruments.DeadLetterOperation(agent.Id.Type, "discard");
        return true;
    }

    private static byte[]? EventPayload(Envelope envelope) =>
        string.Equals(envelope.Subject, EventEnvelopes.Subject, StringComparison.Ordinal) ? envelope.Payload : null;

    private static bool TryParse(string id, out MessageId messageId)
    {
        try
        {
            messageId = MessageId.Parse(id);
            return !messageId.IsDefault;
        }
        catch (FormatException)
        {
            messageId = default;
            return false;
        }
    }
}

/// <summary>Finds, redrives and discards agents' dead letters, from silos and clients alike.</summary>
internal sealed class DeadLetters(IGrainFactory grains, AgentRuntime runtime) : IDeadLetters
{
    public async ValueTask<IReadOnlyList<DeadLetter>> GetAsync(AgentId agent, CancellationToken cancellationToken = default)
    {
        var records = await Extension(agent).GetAsync().WaitAsync(cancellationToken);
        return [.. records.Select(record => new DeadLetter
        {
            Id = record.Id,
            Kind = record.Kind,
            Agent = agent,
            Receiver = AgentId.TryParse(record.Receiver, out var receiver) ? receiver : null,
            Sender = AgentId.TryParse(record.Sender, out var sender) ? sender : null,
            Event = Decode(record.Payload),
            Reason = record.Reason,
            Attempts = record.Attempts,
            DeadLetteredAt = record.DeadLetteredAt,
        })];
    }

    public async ValueTask<bool> RedriveAsync(AgentId agent, string id, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        return await Extension(agent).RedriveAsync(id).WaitAsync(cancellationToken);
    }

    public async ValueTask<bool> DiscardAsync(AgentId agent, string id, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        return await Extension(agent).DiscardAsync(id).WaitAsync(cancellationToken);
    }

    private static AgentEvent? Decode(byte[]? payload)
    {
        if (payload is null)
        {
            return null;
        }

        try
        {
            return AgentEventProtobufFormat.Deserialize(payload);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private IDeadLettersExtension Extension(AgentId agent) => grains.GetGrain<IDeadLettersExtension>(runtime.Resolver.GetGrainId(agent));
}
