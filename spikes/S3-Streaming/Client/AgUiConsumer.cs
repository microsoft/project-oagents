using System.Text;
using Spikes.Streaming.Gateway;

namespace Spikes.Streaming.Client;

public sealed class AgUiProtocolException(string message) : Exception(message);

/// <summary>
/// An AG-UI 1.0 consumer: it applies a stream's events to the messages it holds, by the specification's rules, and rejects
/// a stream which breaks them.
/// </summary>
/// <remarks>
/// Re-streaming a message the consumer already holds appends to it, a snapshot replaces the messages it names and drops
/// those it leaves out, and a truncated run keeps what it delivered. A mapping which duplicates or loses text therefore
/// shows in <see cref="Messages"/>.
/// </remarks>
public sealed class AgUiConsumer
{
    private readonly List<HeldMessage> _messages = [];
    private readonly HashSet<string> _open = [];

    public string? ActiveRun { get; private set; }

    /// <summary>How each run ended: <c>success</c>, <c>cancelled</c>, <c>error: …</c> or <c>truncated</c>.</summary>
    public List<string> Outcomes { get; } = [];

    public List<Custom> CustomEvents { get; } = [];

    public IReadOnlyList<AgUiMessage> Messages => [.. _messages.Select(message => new AgUiMessage(message.Id, message.Role, message.Content.ToString()))];

    /// <summary>Adds a message the user typed, which the next run's input carries.</summary>
    public void AddUserMessage(string id, string text) => _messages.Add(new(id, "user", new StringBuilder(text)));

    public void Apply(AgUiEvent agUiEvent)
    {
        if (ActiveRun is null && agUiEvent is not (RunStarted or RunError))
        {
            throw new AgUiProtocolException($"{agUiEvent.GetType().Name} arrived outside a run.");
        }

        switch (agUiEvent)
        {
            case RunStarted started:
                if (ActiveRun is not null)
                {
                    throw new AgUiProtocolException($"RUN_STARTED {started.RunId} while run {ActiveRun} is active.");
                }

                ActiveRun = started.RunId;
                break;
            case TextMessageStart start:
                if (!_open.Add(start.MessageId))
                {
                    throw new AgUiProtocolException($"TEXT_MESSAGE_START for {start.MessageId}, which is already open.");
                }

                // Re-streaming a message the consumer already holds appends to it.
                if (Find(start.MessageId) is null)
                {
                    _messages.Add(new(start.MessageId, start.Role, new StringBuilder()));
                }

                break;
            case TextMessageContent content:
                if (!_open.Contains(content.MessageId))
                {
                    throw new AgUiProtocolException($"TEXT_MESSAGE_CONTENT for {content.MessageId}, which is not open.");
                }

                Find(content.MessageId)!.Content.Append(content.Delta);
                break;
            case TextMessageEnd end:
                if (!_open.Remove(end.MessageId))
                {
                    throw new AgUiProtocolException($"TEXT_MESSAGE_END for {end.MessageId}, which is not open.");
                }

                break;
            case MessagesSnapshot snapshot:
                Reconcile(snapshot);
                break;
            case Custom custom:
                CustomEvents.Add(custom);
                break;
            case RunFinished finished:
                if (_open.Count > 0)
                {
                    throw new AgUiProtocolException($"RUN_FINISHED with open messages: {string.Join(", ", _open)}.");
                }

                Outcomes.Add(finished.Outcome?.Type ?? "success");
                ActiveRun = null;
                break;
            case RunError error:
                Outcomes.Add($"error: {error.Message}");
                _open.Clear();
                ActiveRun = null;
                break;
        }
    }

    /// <summary>The stream broke without a terminal event: the run has no outcome, and what it delivered stays delivered.</summary>
    public void Truncate()
    {
        Outcomes.Add("truncated");
        _open.Clear();
        ActiveRun = null;
    }

    private void Reconcile(MessagesSnapshot snapshot)
    {
        var ids = snapshot.Messages.Select(message => message.Id).ToHashSet();
        if (_open.FirstOrDefault(id => !ids.Contains(id)) is { } dropped)
        {
            throw new AgUiProtocolException($"MESSAGES_SNAPSHOT dropped {dropped}, which is still open.");
        }

        _messages.RemoveAll(message => !ids.Contains(message.Id));
        foreach (var message in snapshot.Messages)
        {
            if (Find(message.Id) is { } held)
            {
                held.Content.Clear().Append(message.Content);
            }
            else
            {
                _messages.Add(new(message.Id, message.Role, new StringBuilder(message.Content)));
            }
        }
    }

    private HeldMessage? Find(string id) => _messages.Find(message => message.Id == id);

    private sealed record HeldMessage(string Id, string Role, StringBuilder Content);
}
