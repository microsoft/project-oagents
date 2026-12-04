using System.Text.Json.Serialization;
using Oagents.Hosting;
using Oagents.Testing;
using Orleans.Durable.Journaling;
using Orleans.Durable.Journaling.Json;

namespace Oagents.Streams.Nats.Tests;

/// <summary>A sensor's reading, which its sensor's key is the subject of: a stream topic's event.</summary>
[EventType("com.contoso.streams.measured.v1")]
public sealed record Measured(int Reading);

/// <summary>A note about a sensor: a topic that isn't a stream's.</summary>
[EventType("com.contoso.streams.noted.v1")]
public sealed record Noted(string Note);

/// <summary>Asks a sensor to publish readings, from one, so many.</summary>
[EventType("com.contoso.streams.sampled.v1")]
public sealed record Sampled(int From, int Count);

/// <summary>A subscriber's answer to an event that it handled: the event's id, and how many times it has handled the event.</summary>
[EventType("com.contoso.streams.tallied.v1")]
public sealed record Tallied(string EventId, int Count);

[JsonSerializable(typeof(Measured))]
[JsonSerializable(typeof(Noted))]
[JsonSerializable(typeof(Sampled))]
[JsonSerializable(typeof(Tallied))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(int))]
public sealed partial class StreamsJsonContext : JsonSerializerContext;

/// <summary>Publishes the readings that it's asked to, with its own key as their subject.</summary>
[Agent("sensor")]
public sealed class SensorAgent(AgentContext context) : Agent(context), IHandle<Sampled>
{
    public ValueTask HandleAsync(Sampled sample, EventContext context)
    {
        for (var reading = sample.From; reading < sample.From + sample.Count; reading++)
        {
            context.Publish(new Measured(reading), Context.Id.Key);
        }

        return ValueTask.CompletedTask;
    }
}

/// <summary>Counts the readings and notes of the sensor of its key, by their ids, and tells its sink.</summary>
[Agent("tally")]
public sealed class TallyAgent(AgentContext context) : Agent(context), IHandle<Measured>, IHandle<Noted>
{
    private readonly IDurableDictionary<string, int> _counts = context.State.GetOrAddDictionary<string, int>("counts");

    [Subscribe]
    public ValueTask HandleAsync(Measured reading, EventContext context) => Kit.Count(_counts, Context.Id, context);

    [Subscribe]
    public ValueTask HandleAsync(Noted note, EventContext context) => Kit.Count(_counts, Context.Id, context);
}

/// <summary>Counts the readings of the sensor of its key too, so that each reading has two subscribers.</summary>
[Agent("audit")]
public sealed class AuditAgent(AgentContext context) : Agent(context), IHandle<Measured>
{
    private readonly IDurableDictionary<string, int> _counts = context.State.GetOrAddDictionary<string, int>("counts");

    [Subscribe]
    public ValueTask HandleAsync(Measured reading, EventContext context) => Kit.Count(_counts, Context.Id, context);
}

/// <summary>Takes tallies, which the tests find among the deliveries.</summary>
[Agent("sink")]
public sealed class SinkAgent(AgentContext context) : Agent(context), IHandle<Tallied>
{
    public ValueTask HandleAsync(Tallied tally, EventContext context) => ValueTask.CompletedTask;
}

internal static class Kit
{
    public const string MeasuredType = "com.contoso.streams.measured.v1";

    public const string NotedType = "com.contoso.streams.noted.v1";

    /// <summary>
    /// A cluster of the tests' agents, named for the test's streams, whose readings are a stream topic: a stream redelivers an
    /// event that a silo didn't hand over after 5 seconds.
    /// </summary>
    public static OagentsTestClusterBuilder Cluster(TestStreams streams, Action<OagentsOptions>? configure = null) =>
        new OagentsTestClusterBuilder()
            .ConfigureOagents(options =>
            {
                options.ClusterName = streams.ClusterName;
                options.AddStreamTopic(MeasuredType);
                configure?.Invoke(options);
            })
            .ConfigureSilo(silo =>
            {
                silo.UseJsonJournalFormat(StreamsJsonContext.Default);
                silo.AddNatsStreams(Configure);
            })
            .ConfigureClient(client => client.AddNatsStreams(Configure));

    /// <summary>Bytes that no CloudEvent has: protobuf groups, which the reader refuses.</summary>
    public static byte[] Garbled(int length) => Enumerable.Repeat((byte)0x0b, length).ToArray();

    /// <summary>A reading from outside the cluster, with an id of its own.</summary>
    public static AgentEvent Reading(string sensor, int reading) =>
        AgentEvent.Create(Guid.NewGuid().ToString("N"), MeasuredType, "urn:contoso:sensors", new Measured(reading), StreamsJsonContext.Default.Measured) with { Subject = sensor };

    /// <summary>The tallies that a subscriber's sink has, by the ids of the events they count.</summary>
    public static IReadOnlyList<Tallied> TalliesOf(OagentsTestCluster cluster, string subscriber, string key) =>
        [.. cluster.Deliveries.All
            .Where(delivery => delivery.Receiver == SinkOf(subscriber, key))
            .Select(delivery => delivery.Event.GetData(StreamsJsonContext.Default.Tallied)!)];

    /// <summary>Waits for a subscriber's tally of an event.</summary>
    public static async Task<Tallied> WaitForTallyAsync(OagentsTestCluster cluster, string subscriber, string key, string eventId, CancellationToken cancellationToken)
    {
        var delivery = await cluster.Deliveries.WaitForAsync(
            delivery => delivery.Receiver == SinkOf(subscriber, key) && delivery.Event.GetData(StreamsJsonContext.Default.Tallied)!.EventId == eventId,
            TimeSpan.FromSeconds(30),
            cancellationToken);
        return delivery.Event.GetData(StreamsJsonContext.Default.Tallied)!;
    }

    public static ValueTask Count(IDurableDictionary<string, int> counts, AgentId subscriber, EventContext context)
    {
        var count = counts.TryGetValue(context.Event.Id, out var counted) ? counted + 1 : 1;
        counts[context.Event.Id] = count;
        context.Send(SinkOf(subscriber.Type, subscriber.Key), new Tallied(context.Event.Id, count));
        return ValueTask.CompletedTask;
    }

    private static AgentId SinkOf(string subscriber, string key) => new("sink", $"{subscriber}-{key}");

    private static void Configure(NatsStreamOptions options)
    {
        options.Url = NatsServer.Url;
        options.AckWait = TimeSpan.FromSeconds(5);
    }
}
