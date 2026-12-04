using System.Text.Json.Serialization;
using Orleans.Durable.Journaling;
using Orleans.Durable.Journaling.Json;

namespace Oagents.Testing.Tests;

/// <summary>
/// Asks a ponger to answer its sink: at once, or later, after failing its first attempt if it says so, having counted the ping
/// first if it says that too.
/// </summary>
[EventType("com.contoso.kit.pinged.v1")]
public sealed record Pinged(string Note, TimeSpan? Later = null, bool FailFirst = false, bool CountFirst = false);

/// <summary>A ponger's answer: the ping's note, how many pings the ponger has counted, and the attempt that answered.</summary>
[EventType("com.contoso.kit.ponged.v1")]
public sealed record Ponged(string Note, int Pings, int Attempt);

/// <summary>A ping that a ponger scheduled for itself, to answer later.</summary>
[EventType("com.contoso.kit.reminded.v1")]
public sealed record Reminded(string Note);

[JsonSerializable(typeof(Pinged))]
[JsonSerializable(typeof(Ponged))]
[JsonSerializable(typeof(Reminded))]
[JsonSerializable(typeof(int))]
public sealed partial class KitJsonContext : JsonSerializerContext;

/// <summary>Counts the pings it gets, and answers each with a pong to the sink of its own key.</summary>
[Agent("ponger")]
public sealed class PongerAgent(AgentContext context) : Agent(context), IHandle<Pinged>, IHandle<Reminded>
{
    private readonly IDurableValue<int> _pings = context.State.GetOrAddValue<int>("pings");

    private AgentId Sink => new("sink", Context.Id.Key);

    public ValueTask HandleAsync(Pinged ping, EventContext context)
    {
        if (ping.FailFirst && context.Attempt == 1)
        {
            if (ping.CountFirst)
            {
                _pings.Value++;
            }

            throw new InvalidOperationException($"The first attempt at ping '{ping.Note}' fails.");
        }

        _pings.Value++;
        if (ping.Later is { } later)
        {
            Context.Schedule(new Reminded(ping.Note), Context.Time.GetUtcNow() + later);
        }
        else
        {
            context.Send(Sink, new Ponged(ping.Note, _pings.Value, context.Attempt));
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask HandleAsync(Reminded reminder, EventContext context)
    {
        context.Send(Sink, new Ponged(reminder.Note, _pings.Value, context.Attempt));
        return ValueTask.CompletedTask;
    }
}

/// <summary>Takes pongs, which the tests find among the deliveries.</summary>
[Agent("sink")]
public sealed class SinkAgent(AgentContext context) : Agent(context), IHandle<Ponged>
{
    public ValueTask HandleAsync(Ponged pong, EventContext context) => ValueTask.CompletedTask;
}

internal static class Kit
{
    /// <summary>A cluster of the tests' agents, whose state the JSON journal writes with the tests' contracts.</summary>
    public static OagentsTestClusterBuilder Cluster() =>
        new OagentsTestClusterBuilder().ConfigureSilo(silo => silo.UseJsonJournalFormat(KitJsonContext.Default));

    /// <summary>Whether a delivery is a pong to a sink.</summary>
    public static bool IsPong(Delivery delivery) => delivery.Receiver.Type == "sink";

    public static Ponged PongOf(Delivery delivery) => delivery.Event.GetData(KitJsonContext.Default.Ponged)!;
}
