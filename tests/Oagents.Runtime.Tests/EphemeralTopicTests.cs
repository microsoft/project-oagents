using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Oagents.Hosting;
using Oagents.Runtime.Tests.Agents;
using Oagents.Testing;
using Orleans.Durable.Journaling;
using Orleans.Durable.Journaling.Json;

namespace Oagents.Runtime.Tests;

/// <summary>
/// An agent's events of ephemeral topics aren't journaled: they go out once the journal write of the turn that published them
/// is durable, through the silo's publisher, which never holds a turn up, and drops what doesn't fit.
/// </summary>
public sealed class EphemeralTopicTests
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AnAgentsEphemeralEventsGoOutOnceItsTurnCommitsAndArentJournaled()
    {
        var transport = new MemoryEphemeralTransport();
        await using var cluster = await StartAsync(transport);
        var announcer = new AgentId("announcer", "a-1");

        // A turn that only publishes ephemeral events still commits a journal write, its delivery's completion, which releases them.
        await cluster.Agents.SendAsync(announcer, new AnnouncementRequested("only", Count: 3), CancellationToken);

        var published = await PublishedAsync(transport, "only", 3);
        Assert.Equal([0, 1, 2], published.Select(announced => announced.Index));
        Assert.All(published, announced => Assert.Equal(1, announced.Run));

        // The journal's directory lists the state that held them, under which the journal has nothing.
        var journal = cluster.Journals.Of(announcer).Writes.SelectMany(write => write.Split('\n', StringSplitOptions.RemoveEmptyEntries)).ToList();
        var directory = Assert.Single(journal, line => line.Contains($"\"{EphemeralOutbox.StateName}\"", StringComparison.Ordinal));
        var id = directory[(directory.LastIndexOf(',') + 1)..].TrimEnd(']');
        Assert.DoesNotContain(journal, line => line.StartsWith($"[{id},", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATurnThatFailsPublishesNothing(bool changeState)
    {
        var transport = new MemoryEphemeralTransport();
        await using var cluster = await StartAsync(transport);

        // The first attempt publishes, then throws: having changed state or not, it's retried, and only the retry's go out.
        await cluster.Agents.SendAsync(new AgentId("announcer", "a-2"), new AnnouncementRequested("failing", ChangeState: changeState, Fail: true), CancellationToken);

        var published = await PublishedAsync(transport, "failing", 1);
        await Task.Delay(TimeSpan.FromMilliseconds(500), CancellationToken);
        Assert.Equal(2, Assert.Single(transport.Of("failing")).Run);
        Assert.Equal(2, published[0].Run);
    }

    [Fact]
    public async Task ATurnWhoseWriteFailsPublishesNothing()
    {
        var transport = new MemoryEphemeralTransport();
        var hooks = new AnnouncerHooks();
        await using var cluster = await StartAsync(transport, hooks);
        var announcer = new AgentId("announcer", "a-3");

        // The turn's journal write fails, once the handler has published: the agent recovers, and handles the event again.
        await cluster.Agents.SendAsync(announcer, new AnnouncementRequested("unwritten", ChangeState: true, Gate: true), CancellationToken);
        await hooks.Running.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken);
        cluster.Journals.Of(announcer).FailNextWrite();
        hooks.Release.TrySetResult();

        var published = await PublishedAsync(transport, "unwritten", 1);
        await Task.Delay(TimeSpan.FromMilliseconds(500), CancellationToken);
        Assert.Equal(2, Assert.Single(transport.Of("unwritten")).Run);
        Assert.Equal(2, published[0].Run);
    }

    [Fact]
    public async Task AnEphemeralEventCantBeScheduled()
    {
        var transport = new MemoryEphemeralTransport();
        var hooks = new AnnouncerHooks();
        await using var cluster = await StartAsync(transport, hooks);

        await cluster.Agents.SendAsync(new AgentId("announcer", "a-4"), new AnnouncementRequested("scheduled", Schedule: true), CancellationToken);

        await PublishedAsync(transport, "scheduled", 1);
        Assert.Contains("can't have a delivery time", Assert.Single(hooks.Refusals), StringComparison.Ordinal);
        var at = DateTimeOffset.UtcNow.AddMinutes(1);
        var scheduled = await Assert.ThrowsAsync<ArgumentException>(
            () => cluster.Agents.PublishAsync(Announcement("scheduled", 0) with { DeliverAt = at }, CancellationToken).AsTask());
        Assert.Contains("can't have a delivery time", scheduled.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ClientsPublishAndWatchEphemeralTopics()
    {
        var transport = new MemoryEphemeralTransport();
        await using var cluster = await StartAsync(transport);
        using var metrics = new MetricRecorder(cluster);

        // A watch is either an ephemeral topic's, or a prefix's.
        await using var exact = await cluster.Agents.WatchAsync(EphemeralEventTypes.Announced, CancellationToken);
        await using var prefix = await cluster.Agents.WatchAsync("com.contoso.ephemeral.", CancellationToken);
        await Assert.ThrowsAsync<ArgumentException>(() => cluster.Agents.WatchAsync(EphemeralEventTypes.Requested, CancellationToken).AsTask());
#pragma warning disable OAG0008 // Neither an event type nor a prefix, as the runtime refuses.
        await Assert.ThrowsAsync<ArgumentException>(() => cluster.Agents.WatchAsync("com.contoso.ephemeral", CancellationToken).AsTask());
#pragma warning restore OAG0008

        var announcement = Announcement("client", 0);
        await cluster.Agents.PublishAsync(announcement, CancellationToken);

        Assert.Equal(announcement, await FirstAsync(exact));
        Assert.Equal(announcement, await FirstAsync(prefix));
        Assert.Single(metrics.Of("oagents.ephemeral.published", (OagentsInstruments.EventTypeTag, EphemeralEventTypes.Announced)));

        // A watch has one reader.
        Assert.Throws<InvalidOperationException>(() => exact.GetAsyncEnumerator(CancellationToken));
    }

    [Fact]
    public async Task WithoutAnEphemeralTransportNothingPublishesOrWatchesEphemeralTopics()
    {
        await using var cluster = await StartAsync(transport: null);
        var announcer = new AgentId("announcer", "a-5");

        await Assert.ThrowsAsync<InvalidOperationException>(() => cluster.Agents.PublishAsync(Announcement("client", 0), CancellationToken).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => cluster.Agents.WatchAsync(EphemeralEventTypes.Announced, CancellationToken).AsTask());

        // An agent's publish fails where it's staged, which retrying can't change.
        await cluster.Agents.SendAsync(announcer, new AnnouncementRequested("nowhere"), CancellationToken);
        var deadLetters = await Eventually.ReadAsync(() => cluster.DeadLetters.GetAsync(announcer, CancellationToken).AsTask(), found => found.Count > 0, cancellationToken: CancellationToken);
        Assert.Contains("no ephemeral transport", Assert.Single(deadLetters).Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheSilosPublisherHoldsNoTurnUpAndDropsWhatDoesntFit()
    {
        var transport = new MemoryEphemeralTransport { Open = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var hooks = new AnnouncerHooks();
        await using var cluster = await StartAsync(transport, hooks);
        using var metrics = new MetricRecorder(cluster);
        var publisher = cluster.Cluster.Silos[0].ServiceProvider.GetRequiredService<EphemeralPublisher>();
        publisher.MaxCount = 5;

        // The transport takes nothing, yet the turns go on, each changing state: 30 events, of which the queue holds 5, and the
        // publisher may have one in hand.
        var announcer = new AgentId("announcer", "a-6");
        for (var turn = 0; turn < 3; turn++)
        {
            await cluster.Agents.SendAsync(announcer, new AnnouncementRequested($"stalled-{turn}", Count: 10, ChangeState: true), CancellationToken);
        }

        await Eventually.ReadAsync(() => Task.FromResult(hooks.Handled.Count), count => count == 3, TimeSpan.FromSeconds(10), CancellationToken);
        var dropped = await Eventually.ReadAsync(
            () => Task.FromResult(metrics.Of("oagents.ephemeral.dropped", (OagentsInstruments.StageTag, OagentsInstruments.PublishStage), (OagentsInstruments.DropReasonTag, "overflow")).Length),
            count => count >= 24,
            TimeSpan.FromSeconds(10),
            CancellationToken);
        Assert.InRange(dropped, 24, 25);

        // Once the transport takes events again, it gets what the queue held, in order.
        transport.Open.TrySetResult();
        var published = await Eventually.ReadAsync(() => Task.FromResult(transport.Published.Count), count => count == 30 - dropped, TimeSpan.FromSeconds(10), CancellationToken);
        Assert.Equal(30 - dropped, published);
        var order = transport.Published.Select(announced => (announced.Note, announced.Index)).ToList();
        Assert.Equal(order.Order(), order);
    }

    [Fact]
    public async Task ATransportThatThrowsDoesntStopTheSilosPublisher()
    {
        var transport = new MemoryEphemeralTransport();
        transport.Throwing.TryAdd("broken", true);
        await using var cluster = await StartAsync(transport);
        using var metrics = new MetricRecorder(cluster);
        var announcer = new AgentId("announcer", "a-7");

        await cluster.Agents.SendAsync(announcer, new AnnouncementRequested("broken"), CancellationToken);
        await cluster.Agents.SendAsync(announcer, new AnnouncementRequested("fine"), CancellationToken);

        await PublishedAsync(transport, "fine", 1);
        Assert.Empty(transport.Of("broken"));
        Assert.Single(metrics.Of("oagents.ephemeral.dropped", (OagentsInstruments.StageTag, OagentsInstruments.PublishStage), (OagentsInstruments.DropReasonTag, "failed")));
    }

    [Fact]
    public void ATopicIsEphemeralOrOrderedOrAStreamTopic()
    {
        const string Topic = EphemeralEventTypes.Announced;
        Assert.Throws<InvalidOperationException>(() => new OagentsOptions().AddOrderedTopic(Topic).AddEphemeralTopic(Topic));
        Assert.Throws<InvalidOperationException>(() => new OagentsOptions().AddStreamTopic(Topic).AddEphemeralTopic(Topic));
        Assert.Throws<InvalidOperationException>(() => new OagentsOptions().AddEphemeralTopic(Topic).AddOrderedTopic(Topic));
        Assert.Throws<InvalidOperationException>(() => new OagentsOptions().AddEphemeralTopic(Topic).AddStreamTopic(Topic));
#pragma warning disable OAG0008 // Not an event type, as the runtime refuses.
        Assert.Throws<ArgumentException>(() => new OagentsOptions().AddEphemeralTopic("announced"));
#pragma warning restore OAG0008
        Assert.True(new OagentsOptions().AddEphemeralTopic(Topic).IsEphemeral(Topic));
    }

    private static AgentEvent Announcement(string note, int index) =>
        AgentEvent.Create(Guid.NewGuid().ToString("N"), EphemeralEventTypes.Announced, "urn:contoso:test", new Announced(note, 1, index), EphemeralJsonContext.Default.Announced) with { Subject = note };

    private static async Task<OagentsTestCluster> StartAsync(MemoryEphemeralTransport? transport, AnnouncerHooks? hooks = null)
    {
        hooks ??= new AnnouncerHooks();
        return await new OagentsTestClusterBuilder()
            .ConfigureOagents(options => options.AddEphemeralTopic(EphemeralEventTypes.Announced))
            .ConfigureSilo(silo =>
            {
                silo.UseJsonJournalFormat(TestJsonContext.Default);
                silo.Services.AddSingleton(hooks);
                if (transport is not null)
                {
                    silo.Services.AddSingleton<IEphemeralTransport>(transport);
                }
            })
            .ConfigureClient(client =>
            {
                if (transport is not null)
                {
                    client.Services.AddSingleton<IEphemeralTransport>(transport);
                }
            })
            .StartAsync(CancellationToken);
    }

    private static async Task<IReadOnlyList<Announced>> PublishedAsync(MemoryEphemeralTransport transport, string note, int count) =>
        await Eventually.ReadAsync(() => Task.FromResult(transport.Of(note)), found => found.Count >= count, TimeSpan.FromSeconds(30), CancellationToken);

    private static async Task<AgentEvent> FirstAsync(IEventWatch watch)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        await using var reader = watch.GetAsyncEnumerator(timeout.Token);
        Assert.True(await reader.MoveNextAsync());
        return reader.Current;
    }
}

public static class EphemeralEventTypes
{
    /// <summary>An ephemeral topic's events.</summary>
    public const string Announced = "com.contoso.ephemeral.status-announced.v1";

    /// <summary>What the announcer is asked to do, durably.</summary>
    public const string Requested = "com.contoso.ephemeral.announcement-requested.v1";
}

[EventType(EphemeralEventTypes.Announced)]
public sealed record Announced(string Note, int Run, int Index);

[EventType(EphemeralEventTypes.Requested)]
public sealed record AnnouncementRequested(string Note, int Count = 1, bool ChangeState = false, bool Fail = false, bool Gate = false, bool Schedule = false);

[JsonSerializable(typeof(Announced))]
[JsonSerializable(typeof(AnnouncementRequested))]
public sealed partial class EphemeralJsonContext : JsonSerializerContext;

/// <summary>What the tests tell the announcer to do, and what it reports back outside its state.</summary>
public sealed class AnnouncerHooks
{
    /// <summary>The attempts at each note, by the note.</summary>
    public ConcurrentDictionary<string, int> Runs { get; } = new(StringComparer.Ordinal);

    /// <summary>The notes whose handling returned.</summary>
    public ConcurrentQueue<string> Handled { get; } = new();

    /// <summary>Why publishing a scheduled ephemeral event failed.</summary>
    public ConcurrentQueue<string> Refusals { get; } = new();

    /// <summary>Set when a gated attempt is running, which waits until <see cref="Release"/>.</summary>
    public TaskCompletionSource Running { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>Publishes ephemeral events as it's asked: their number, and what else its turn does.</summary>
[Agent("announcer")]
public sealed class AnnouncerAgent(AgentContext context, AnnouncerHooks hooks) : Agent(context), IHandle<AnnouncementRequested>
{
    private readonly IDurableValue<string> _last = context.State.GetOrAddValue<string>("last");

    public async ValueTask HandleAsync(AnnouncementRequested request, EventContext context)
    {
        var run = hooks.Runs.AddOrUpdate(request.Note, 1, static (_, runs) => runs + 1);
        if (request.Gate && run == 1)
        {
            hooks.Running.TrySetResult();
            await hooks.Release.Task;
        }

        if (request.Schedule)
        {
            try
            {
                var scheduled = AgentEvent.Create(Guid.NewGuid().ToString("N"), EphemeralEventTypes.Announced, "urn:contoso:test", new Announced(request.Note, run, -1), EphemeralJsonContext.Default.Announced);
                context.Publish(scheduled with { DeliverAt = DateTimeOffset.UtcNow.AddMinutes(1) });
            }
            catch (InvalidOperationException exception)
            {
                hooks.Refusals.Enqueue(exception.Message);
            }
        }

        for (var index = 0; index < request.Count; index++)
        {
            context.Publish(new Announced(request.Note, run, index));
        }

        if (request.ChangeState)
        {
            _last.Value = $"{request.Note}/{run}";
        }

        if (request.Fail && run == 1)
        {
            throw new InvalidOperationException($"The first attempt at '{request.Note}' fails.");
        }

        hooks.Handled.Enqueue(request.Note);
    }
}

/// <summary>An ephemeral transport in memory, which a test can stall, and which records what it carries.</summary>
internal sealed class MemoryEphemeralTransport : IEphemeralTransport
{
    private readonly ConcurrentBag<Channel<AgentEvent>> _watches = [];

    public ConcurrentQueue<Announced> Published { get; } = new();

    /// <summary>The notes whose announcements the transport throws for, rather than say why it didn't take them.</summary>
    public ConcurrentDictionary<string, bool> Throwing { get; } = new(StringComparer.Ordinal);

    /// <summary>Gets or sets what publishing waits for: nothing unless a test stalls the transport.</summary>
    public TaskCompletionSource Open { get; init; } = Opened();

    public IReadOnlyList<Announced> Of(string note) => [.. Published.Where(announced => announced.Note == note)];

    public EphemeralMessage Write(AgentEvent @event) => new(@event.Type, AgentEventProtobufFormat.Serialize(@event), AgentEventProtobufFormat.MediaType);

    public async ValueTask PublishAsync(EphemeralMessage message, CancellationToken cancellationToken)
    {
        await Open.Task.WaitAsync(cancellationToken);
        var @event = AgentEventProtobufFormat.Deserialize(message.Payload.Span);
        Published.Enqueue(@event.Data is { } data ? System.Text.Json.JsonSerializer.Deserialize(data.Span, EphemeralJsonContext.Default.Announced)! : new Announced("?", 0, 0));
        foreach (var watch in _watches)
        {
            watch.Writer.TryWrite(@event);
        }
    }

    public async ValueTask<string?> TryPublishAsync(EphemeralMessage message, CancellationToken cancellationToken)
    {
        var note = AgentEventProtobufFormat.Deserialize(message.Payload.Span).GetData(EphemeralJsonContext.Default.Announced)!.Note;
        if (Throwing.ContainsKey(note))
        {
            throw new InvalidOperationException($"The transport fails for '{note}'.");
        }

        await PublishAsync(message, cancellationToken);
        return null;
    }

    public ValueTask<IEventWatch> WatchAsync(string eventType, CancellationToken cancellationToken)
    {
        var channel = Channel.CreateUnbounded<AgentEvent>();
        _watches.Add(channel);
        return ValueTask.FromResult<IEventWatch>(new Watch(channel));
    }

    private static TaskCompletionSource Opened()
    {
        var open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        open.SetResult();
        return open;
    }

    private sealed class Watch(Channel<AgentEvent> channel) : IEventWatch
    {
        private int _reading;

        public IAsyncEnumerator<AgentEvent> GetAsyncEnumerator(CancellationToken cancellationToken = default) =>
            Interlocked.Exchange(ref _reading, 1) == 0
                ? channel.Reader.ReadAllAsync(cancellationToken).GetAsyncEnumerator(cancellationToken)
                : throw new InvalidOperationException("One reader.");

        public ValueTask DisposeAsync()
        {
            channel.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }
}
