using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Oagents.Runtime;

/// <summary>Publishes the events of stream topics to the stream that delivers them, such as NATS JetStream's.</summary>
internal interface IStreamTransport
{
    /// <summary>Publishes an event, and returns once the stream has it.</summary>
    /// <param name="event">The event.</param>
    /// <param name="cancellationToken">Stops waiting for the stream.</param>
    /// <returns>A task that completes once the stream has the event, and fails if the stream refuses it.</returns>
    ValueTask PublishAsync(AgentEvent @event, CancellationToken cancellationToken);
}

/// <summary>
/// Keeps a journal tap, which has every event that an agent's turn commits: each turn hands its events to the tap's
/// publishers through its outbox, with the rest of the turn.
/// </summary>
internal interface IJournalTap;

/// <summary>
/// The agents that carry stream topics' events between the cluster and the stream, and the journal tap's publishers, a few of
/// each, chosen by the event's identity: so an event has one, and the load spreads across silos.
/// </summary>
internal static class StreamAgents
{
    /// <summary>The stream transport's grain, to which an agent's outbox hands each event of a stream topic that it publishes.</summary>
    public const string PublisherType = "oagents.streams.publisher";

    /// <summary>The runtime's agent, to which the stream's consumer hands each event, to send to its subscribers.</summary>
    public const string DispatcherType = "oagents.streams.dispatcher";

    /// <summary>The journal tap's grain, to which an agent's outbox hands each event that the agent's turns commit.</summary>
    public const string TapType = "oagents.streams.tap";

    private const int Partitions = 32;

    /// <summary>Whether an agent type is one of the runtime's own, which carry stream topics' events: interceptors and policies don't see them.</summary>
    public static bool IsOwn(string agentType) => agentType is PublisherType or DispatcherType or TapType;

    public static AgentId PublisherOf(AgentEvent @event) => new(PublisherType, PartitionOf(@event));

    public static AgentId DispatcherOf(AgentEvent @event) => new(DispatcherType, PartitionOf(@event));

    public static AgentId TapOf(AgentEvent @event) => new(TapType, PartitionOf(@event));

    // An event's source and id identify it; CloudEvents strings have no NUL, which keeps the two apart.
    private static string PartitionOf(AgentEvent @event)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes($"{@event.Source}\0{@event.Id}"));
        return $"p{BinaryPrimitives.ReadUInt32LittleEndian(digest) % Partitions}";
    }
}

/// <summary>
/// Sends the events of stream topics that the stream delivers to their subscribers: the stream's consumer hands each event to
/// one of these agents, whose turn finds the topic's subscribers, as the silo's routing table has them then, and sends the
/// event to each through its outbox. So each subscriber gets it once, from the turn that committed its subscribers.
/// </summary>
[Agent(StreamAgents.DispatcherType)]
internal sealed class StreamDispatcherAgent(AgentContext context, RoutingTables routing) : Agent(context), IHandle<AgentEvent>
{
    public async ValueTask HandleAsync(AgentEvent @event, EventContext context)
    {
        // Until the silo has the registry's table, it routes with the subscriptions declared in code only. The event waits for
        // it, however long the registry takes to answer, rather than fail, which a retry policy could give up on.
        await routing.Loaded.WaitAsync(context.CancellationToken);

        // The event as it is, so that it keeps its identity, by which each subscriber's inbox recognizes a repeat.
        foreach (var subscriber in routing.Current.Resolve(@event.Type, @event.Subject, @event.TenantId))
        {
            context.Send(subscriber, @event);
        }
    }
}
