using System.Text;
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

/// <summary>
/// Asks a sensor to publish readings, from one, so many: failing its first attempt after publishing them, if it says so,
/// scheduling a reminder for itself, if it says when, and setting a schedule that checks it, if it says when.
/// </summary>
[EventType("com.contoso.streams.sampled.v1")]
public sealed record Sampled(int From, int Count, bool FailFirst = false, TimeSpan? RemindIn = null, TimeSpan? CheckIn = null);

/// <summary>A reminder that a sensor scheduled for itself.</summary>
[EventType("com.contoso.streams.reminded.v1")]
public sealed record Reminded(int From);

/// <summary>
/// Asks an emitter to publish an event of a type, whose data is JSON nested so deep, or, given a size, binary data that long.
/// </summary>
[EventType("com.contoso.streams.emit-requested.v1")]
public sealed record EmitRequested(string Type, int Depth = 1, int BinarySize = 0);

/// <summary>A subscriber's answer to an event that it handled: the event's id, and how many times it has handled the event.</summary>
[EventType("com.contoso.streams.tallied.v1")]
public sealed record Tallied(string EventId, int Count);

/// <summary>A run's progress, which its runner's key is the subject of: an ephemeral topic's event.</summary>
[EventType("com.contoso.streams.progressed.v1")]
public sealed record Progressed(int Step, int Attempt);

/// <summary>Asks a runner to report so many steps of progress, failing its first attempt after reporting them, if it says so.</summary>
[EventType("com.contoso.streams.progress-requested.v1")]
public sealed record ProgressRequested(int Steps, bool FailFirst = false);

[JsonSerializable(typeof(EmitRequested))]
[JsonSerializable(typeof(Progressed))]
[JsonSerializable(typeof(ProgressRequested))]
[JsonSerializable(typeof(Measured))]
[JsonSerializable(typeof(Noted))]
[JsonSerializable(typeof(Reminded))]
[JsonSerializable(typeof(Sampled))]
[JsonSerializable(typeof(Tallied))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(int))]
public sealed partial class StreamsJsonContext : JsonSerializerContext;

/// <summary>Publishes the readings that it's asked to, with its own key as their subject.</summary>
[Agent("sensor")]
public sealed class SensorAgent(AgentContext context) : Agent(context), IHandle<Sampled>, IHandle<Reminded>, IHandle<ScheduleTriggered>
{
    public ValueTask HandleAsync(Sampled sample, EventContext context)
    {
        for (var reading = sample.From; reading < sample.From + sample.Count; reading++)
        {
            context.Publish(new Measured(reading), Context.Id.Key);
        }

        if (sample.RemindIn is { } later)
        {
            Context.Schedule(new Reminded(sample.From), Context.Time.GetUtcNow() + later);
        }

        if (sample.CheckIn is { } check)
        {
            Context.Schedules.Set("check", Context.Time.GetUtcNow() + check);
        }

        if (sample.FailFirst && context.Attempt == 1)
        {
            throw new InvalidOperationException("The sensor's first attempt fails after it published its readings.");
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask HandleAsync(Reminded reminder, EventContext context) => ValueTask.CompletedTask;

    public ValueTask HandleAsync(ScheduleTriggered triggered, EventContext context) => ValueTask.CompletedTask;
}

/// <summary>Publishes the events that it's asked to, which no one subscribes to.</summary>
[Agent("emitter")]
public sealed class EmitterAgent(AgentContext context) : Agent(context), IHandle<EmitRequested>
{
    public ValueTask HandleAsync(EmitRequested request, EventContext context)
    {
        var data = request.BinarySize > 0
            ? new byte[request.BinarySize]
            : Encoding.UTF8.GetBytes(new string('[', request.Depth) + new string(']', request.Depth));
        context.Publish(new AgentEvent
        {
            Id = Guid.NewGuid().ToString("N"),
            Source = Context.Source,
            Type = request.Type,
            Subject = Context.Id.Key,
            DataContentType = request.BinarySize > 0 ? "application/octet-stream" : AgentEvent.JsonContentType,
            Data = data,
        });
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

/// <summary>
/// Reports the progress that it's asked to, with its own key as the subject, and tells its sink of each request that it
/// handled, durably: so a test sees that its turn committed, whatever became of the progress.
/// </summary>
[Agent("runner")]
public sealed class RunnerAgent(AgentContext context) : Agent(context), IHandle<ProgressRequested>
{
    public ValueTask HandleAsync(ProgressRequested request, EventContext context)
    {
        for (var step = 0; step < request.Steps; step++)
        {
            context.Publish(new Progressed(step, context.Attempt), Context.Id.Key);
        }

        if (request.FailFirst && context.Attempt == 1)
        {
            throw new InvalidOperationException("The runner's first attempt fails after it reported its progress.");
        }

        context.Send(new AgentId("sink", $"runner-{Context.Id.Key}"), new Tallied(context.Event.Id, context.Attempt));
        return ValueTask.CompletedTask;
    }
}

/// <summary>Counts the progress of the runner of its key, by the events' ids, and tells its sink: an ephemeral topic's subscriber.</summary>
[Agent("progress")]
public sealed class ProgressAgent(AgentContext context) : Agent(context), IHandle<Progressed>
{
    private readonly IDurableDictionary<string, int> _counts = context.State.GetOrAddDictionary<string, int>("counts");

    [Subscribe]
    public ValueTask HandleAsync(Progressed progress, EventContext context) => Kit.Count(_counts, Context.Id, context);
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

    /// <summary>
    /// How much earlier than a stopwatch measures it a timeout can come: .NET's timers count the system's ticks, a millisecond
    /// on Linux and macOS, and about 16 on Windows.
    /// </summary>
    public static readonly TimeSpan TimerSlack = TimeSpan.FromMilliseconds(20);

    public const string NotedType = "com.contoso.streams.noted.v1";

    public const string ProgressedType = "com.contoso.streams.progressed.v1";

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

    /// <summary>
    /// A cluster of the tests' agents with a journal tap: its readings are a durable topic, unless they're a stream topic too.
    /// </summary>
    public static OagentsTestClusterBuilder TapCluster(TestStreams streams, bool streamReadings = false, Action<NatsStreamOptions>? configure = null)
    {
        void Nats(NatsStreamOptions options)
        {
            Configure(options);
            configure?.Invoke(options);
        }

        return new OagentsTestClusterBuilder()
            .ConfigureOagents(options =>
            {
                options.ClusterName = streams.ClusterName;
                if (streamReadings)
                {
                    options.AddStreamTopic(MeasuredType);
                }
            })
            .ConfigureSilo(silo =>
            {
                silo.UseJsonJournalFormat(StreamsJsonContext.Default);
                silo.AddNatsJournalTap(Nats);
                if (streamReadings)
                {
                    silo.AddNatsStreams(Nats);
                }
            })
            .ConfigureClient(client =>
            {
                if (streamReadings)
                {
                    client.AddNatsStreams(Nats);
                }
            });
    }

    /// <summary>A cluster of the tests' agents whose progress is an ephemeral topic, on core NATS.</summary>
    public static OagentsTestClusterBuilder EphemeralCluster(TestStreams streams, Action<NatsStreamOptions>? configure = null)
    {
        void Nats(NatsStreamOptions options)
        {
            Configure(options);
            configure?.Invoke(options);
        }

        return new OagentsTestClusterBuilder()
            .ConfigureOagents(options =>
            {
                options.ClusterName = streams.ClusterName;
                options.AddEphemeralTopic(ProgressedType);
            })
            .ConfigureSilo(silo =>
            {
                silo.UseJsonJournalFormat(StreamsJsonContext.Default);
                silo.AddNatsEphemeralTopics(Nats);
            })
            .ConfigureClient(client => client.AddNatsEphemeralTopics(Nats));
    }

    /// <summary>A run's progress from outside the cluster, with an id of its own.</summary>
    public static AgentEvent Progress(string run, int step) =>
        AgentEvent.Create(Guid.NewGuid().ToString("N"), ProgressedType, "urn:contoso:runs", new Progressed(step, 0), StreamsJsonContext.Default.Progressed) with { Subject = run };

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
