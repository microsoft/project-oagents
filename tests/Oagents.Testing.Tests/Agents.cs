using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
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

/// <summary>Asks a writer for a draft of a brief.</summary>
[EventType("com.contoso.kit.briefed.v1")]
public sealed record Briefed(string Brief);

/// <summary>A writer's draft, which the model wrote.</summary>
[EventType("com.contoso.kit.drafted.v1")]
public sealed record Drafted(string Draft);

[JsonSerializable(typeof(Briefed))]
[JsonSerializable(typeof(Drafted))]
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

/// <summary>Has the model draft each brief, and sends the draft to the sink of its own key.</summary>
[Agent("writer")]
public sealed class WriterAgent(AgentContext context, IChatClient model) : Agent(context), IHandle<Briefed>
{
    public async ValueTask HandleAsync(Briefed brief, EventContext context)
    {
        ChatMessage[] conversation = [new(ChatRole.System, "You write drafts of marketing briefs."), new(ChatRole.User, brief.Brief)];
        var draft = await model.GetResponseAsync(conversation, cancellationToken: context.CancellationToken);
        context.Send(new AgentId("sink", Context.Id.Key), new Drafted(draft.Text));
    }
}

/// <summary>Takes pongs and drafts, which the tests find among the deliveries.</summary>
[Agent("sink")]
public sealed class SinkAgent(AgentContext context) : Agent(context), IHandle<Ponged>, IHandle<Drafted>
{
    public ValueTask HandleAsync(Ponged pong, EventContext context) => ValueTask.CompletedTask;

    public ValueTask HandleAsync(Drafted draft, EventContext context) => ValueTask.CompletedTask;
}

internal static class Kit
{
    /// <summary>A cluster of the tests' agents, whose state the JSON journal writes with the tests' contracts.</summary>
    public static OagentsTestClusterBuilder Cluster() =>
        new OagentsTestClusterBuilder().ConfigureSilo(silo => silo.UseJsonJournalFormat(KitJsonContext.Default));

    /// <summary>Whether a delivery is a pong to a sink.</summary>
    public static bool IsPong(Delivery delivery) => delivery.Receiver.Type == "sink" && delivery.Event.Type == "com.contoso.kit.ponged.v1";

    public static Ponged PongOf(Delivery delivery) => delivery.Event.GetData(KitJsonContext.Default.Ponged)!;
}
