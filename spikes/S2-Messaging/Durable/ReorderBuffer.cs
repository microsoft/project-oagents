using Orleans.Durable.Journaling;

namespace Spikes.Messaging.Durable;

/// <summary>
/// Releases each publisher's messages to one subscriber in sequence order: the ordered-topic design of ADR-0015.
/// </summary>
/// <remarks>
/// The buffer is journaled state, so its changes commit with the inbox's completion in one write. The inbox therefore
/// counts a held message as processed, and a crash loses nothing that was held. A sequence number which never arrives
/// (its delivery dead-lettered at the sender) blocks the publisher's later messages; a real implementation needs a gap
/// timeout and a dead letter for the gap.
/// </remarks>
public sealed class ReorderBuffer(IDurableDictionary<string, long> released, IDurableDictionary<string, TopicEvent> held)
{
    public int Held => held.Count;

    /// <summary>Accepts a message and returns what is now in order: nothing, or the message followed by held successors.</summary>
    public List<TopicEvent> Accept(long sequence, TopicEvent evt)
    {
        var last = released.TryGetValue(evt.Publisher, out var value) ? value : 0;
        if (sequence <= last)
        {
            return [];
        }

        if (sequence > last + 1)
        {
            held.TryAdd(Key(evt.Publisher, sequence), evt);
            return [];
        }

        List<TopicEvent> ready = [evt];
        last = sequence;
        while (held.TryGetValue(Key(evt.Publisher, last + 1), out var successor))
        {
            held.Remove(Key(evt.Publisher, last + 1));
            ready.Add(successor);
            last++;
        }

        released[evt.Publisher] = last;
        return ready;
    }

    private static string Key(string publisher, long sequence) => $"{publisher}#{sequence}";
}
