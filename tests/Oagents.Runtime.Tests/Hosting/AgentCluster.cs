using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Oagents.Hosting;
using Oagents.Runtime.Tests.Agents;
using Oagents.Testing;
using Orleans.Durable.Journaling.Json;
using Orleans.Durable.Messaging.Configuration;
using Orleans.TestingHost;

namespace Oagents.Runtime.Tests.Hosting;

/// <summary>
/// The runtime's tests' cluster: Oagents.Testing's, with the test agents' journal contracts, hooks, and filters that count the
/// subscription registry's calls.
/// </summary>
public sealed class AgentCluster : IAsyncDisposable
{
    public const string ClusterName = "test";

    private AgentCluster(OagentsTestCluster test, TestHooks hooks)
    {
        Test = test;
        Hooks = hooks;
    }

    public OagentsTestCluster Test { get; }

    public InProcessTestCluster Cluster => Test.Cluster;

    public RecordedJournals Journals => Test.Journals;

    public DeliveryLog Deliveries => Test.Deliveries;

    public TestHooks Hooks { get; }

    public IClusterClient Client => Test.Client;

    public IAgentClient Agents => Test.Agents;

    public IAgentIdResolver Resolver => Client.ServiceProvider.GetRequiredService<IAgentIdResolver>();

    /// <param name="messaging">Configures durable messaging after Oagents does, as an application would.</param>
    /// <param name="oagents">Configures Oagents in the silos and the client, after the tests' own configuration.</param>
    /// <param name="configureSilo">Configures each silo, after the tests' own configuration.</param>
    /// <param name="test">Configures the test cluster, such as to run on a fake clock or recover journals.</param>
    public static async Task<AgentCluster> StartAsync(
        CancellationToken cancellationToken,
        IDeclarativeAgentTypes? declarativeTypes = null,
        short silos = 1,
        Action<DurableMessagingOptions>? messaging = null,
        Action<OagentsOptions>? oagents = null,
        Action<ISiloBuilder>? configureSilo = null,
        Action<OagentsTestClusterBuilder>? test = null)
    {
        var hooks = new TestHooks();
        var builder = new OagentsTestClusterBuilder()
            .WithSilos(silos)
            .ConfigureOagents(Configure)
            .ConfigureSilo(silo =>
            {
                if (messaging is not null)
                {
                    silo.Services.Configure(messaging);
                }

                silo.AddIncomingGrainCallFilter(async context =>
                {
                    if (context.InterfaceMethod?.DeclaringType != typeof(ISubscriptionRegistry))
                    {
                        await context.Invoke();
                        return;
                    }

                    hooks.RegistryCalls.AddOrUpdate(context.InterfaceMethod.Name, 1, static (_, count) => count + 1);
                    if (context.InterfaceMethod.Name != nameof(ISubscriptionRegistry.WaitForChangeAsync))
                    {
                        await context.Invoke();
                        return;
                    }

                    var version = (long)context.Request.GetArgument(1)!;
                    var started = Stopwatch.GetTimestamp();
                    hooks.RegistryWaitsRunning.AddOrUpdate(version, 1, static (_, count) => count + 1);
                    try
                    {
                        await context.Invoke();
                    }
                    finally
                    {
                        hooks.RegistryWaitsRunning.AddOrUpdate(version, 0, static (_, count) => count - 1);
                    }

                    hooks.RegistryWaits.Enqueue(((TimeSpan)context.Request.GetArgument(2)!, Stopwatch.GetElapsedTime(started)));
                });
                silo.UseJsonJournalFormat(TestJsonContext.Default);
                silo.Services.AddSingleton(hooks);
            });
        if (oagents is not null)
        {
            builder.ConfigureOagents(oagents);
        }

        if (configureSilo is not null)
        {
            builder.ConfigureSilo(configureSilo);
        }

        if (declarativeTypes is not null)
        {
            builder.ConfigureClient(client => client.Services.AddSingleton(declarativeTypes));
        }

        test?.Invoke(builder);
        return new AgentCluster(await builder.StartAsync(cancellationToken), hooks);
    }

    // The test agents' event types and subscriptions are declared with attributes: every process adds them, since it finds
    // the agents.
    public static void Configure(OagentsOptions options)
    {
        options.ClusterName = ClusterName;
        options
            .AddOrderedTopic(EventTypes.StepTaken)
            .SetRetryPolicy("flaky", new RetryPolicy { MaxAttempts = 3, MaxDelay = TimeSpan.FromSeconds(1) })
            .SetRetryPolicy("flaky", EventTypes.Audited, RetryPolicy.None)
            .SetRetryPolicy("conflicting", new RetryPolicy { MaxAttempts = 2 })
            .SetRetryPolicy("patient", RetryPolicy.None)
            .SetRetryPolicy("cashier", PaymentTypes.TakenV3, RetryPolicy.None);
    }

    /// <summary>
    /// Waits until no journal has been written for a second, or <paramref name="quiet"/>: what agents set off, such as
    /// deliveries, is done.
    /// </summary>
    public async Task SettleAsync(CancellationToken cancellationToken, TimeSpan? quiet = null)
    {
        var wait = quiet ?? TimeSpan.FromSeconds(1);
        var started = DateTime.UtcNow;
        var operations = Operations();
        var since = DateTime.UtcNow;
        while (DateTime.UtcNow - since < wait)
        {
            Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(30), "The cluster's journals were still being written after 30 seconds.");
            await Task.Delay(100, cancellationToken);
            if (Operations() is var current && current != operations)
            {
                (operations, since) = (current, DateTime.UtcNow);
            }
        }

        int Operations() => Journals.All.Sum(journal => journal.Writes.Count + journal.Snapshots.Count);
    }

    /// <summary>The routing tables of every process: each silo's, then the client's.</summary>
    internal IReadOnlyList<RoutingTables> RoutingTables =>
        [.. Cluster.Silos.Select(silo => silo.ServiceProvider.GetRequiredService<RoutingTables>()), Client.ServiceProvider.GetRequiredService<RoutingTables>()];

    public ValueTask DisposeAsync() => Test.DisposeAsync();
}

/// <summary>What the tests tell the agents to do, and what the agents report back outside their state.</summary>
public sealed class TestHooks
{
    private readonly ConcurrentDictionary<string, int> _attempts = new(StringComparer.Ordinal);
    private int _counted;

    /// <summary>Orders whose first billing attempt changes state, stages events, and then throws.</summary>
    public ConcurrentDictionary<string, bool> FailFirstAttempt { get; } = new(StringComparer.Ordinal);

    /// <summary>Holds the gated agent's activation, so that the events sent to it stay in their senders' outboxes.</summary>
    public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Set when the starter agent's first attempt has staged an event and awaits.</summary>
    public TaskCompletionSource StarterWaiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The calls each method of the subscription registry received, on every silo.</summary>
    public ConcurrentDictionary<string, int> RegistryCalls { get; } = new(StringComparer.Ordinal);

    /// <summary>The waits for a change running at the subscription registry, by the version that each waits to pass.</summary>
    public ConcurrentDictionary<long, int> RegistryWaitsRunning { get; } = new();

    /// <summary>The waits for a change that the subscription registry ended: the longest each asked for, and how long it took.</summary>
    public ConcurrentQueue<(TimeSpan MaxWait, TimeSpan Took)> RegistryWaits { get; } = new();

    /// <summary>Set when a recorder handles tick 0, which waits until <see cref="Unjammed"/>.</summary>
    public TaskCompletionSource RecorderJammed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The steps that the recorder fails, by its key and the step's number: how many attempts fail.</summary>
    public ConcurrentDictionary<string, int> FailingSteps { get; } = new(StringComparer.Ordinal);

    /// <summary>Each attempt the flaky agent makes at a note: the attempt's number, and when it started.</summary>
    public ConcurrentQueue<(string Note, int Attempt, DateTimeOffset At)> FlakyAttempts { get; } = new();

    /// <summary>Notes that the flaky agent handles from now on, whatever they ask it to do.</summary>
    public ConcurrentDictionary<string, bool> Healed { get; } = new(StringComparer.Ordinal);

    /// <summary>Set when the patient agent's first run waits.</summary>
    public TaskCompletionSource PatientWaiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Lets the jammed agent's handlers go on.</summary>
    public TaskCompletionSource Unjammed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Gets how many events the counting agent has handled.</summary>
    public int Counted => Volatile.Read(ref _counted);

    public void Count() => Interlocked.Increment(ref _counted);

    /// <summary>When the slow agent's handlers start and end.</summary>
    public ConcurrentQueue<string> Timeline { get; } = new();

    /// <summary>The tally agent's holds, by name: its handler waits for the test to release one.</summary>
    public ConcurrentDictionary<string, TaskCompletionSource> Holds { get; } = new(StringComparer.Ordinal);

    /// <summary>Set when the tally agent's handler waits for a hold, by the hold's name.</summary>
    public ConcurrentDictionary<string, TaskCompletionSource> Holdings { get; } = new(StringComparer.Ordinal);

    public TaskCompletionSource HoldOf(string hold) => Holds.GetOrAdd(hold, static _ => new(TaskCreationOptions.RunContinuationsAsynchronously));

    public TaskCompletionSource HoldingOf(string hold) => Holdings.GetOrAdd(hold, static _ => new(TaskCreationOptions.RunContinuationsAsynchronously));

    /// <summary>The schedules whose occurrences the planner fails, by name: how many attempts fail, or -1 for every one, permanently.</summary>
    public ConcurrentDictionary<string, int> FailingSchedules { get; } = new(StringComparer.Ordinal);

    /// <summary>The schedules whose occurrence's first attempt the planner fails after it changed its state.</summary>
    public ConcurrentDictionary<string, bool> FailingSchedulesAfterChanges { get; } = new(StringComparer.Ordinal);

    /// <summary>The schedules whose occurrences the planner's handler never returns from, by name: how many times it started on one.</summary>
    public ConcurrentDictionary<string, int> HangingSchedules { get; } = new(StringComparer.Ordinal);

    /// <summary>The events that hops handled, with each hop's key, in the order that they did.</summary>
    public ConcurrentQueue<(string Hop, AgentEvent Event)> Hops { get; } = new();

    /// <summary>Counts an attempt to handle an event, and returns its number.</summary>
    public int Attempt(string agent, string eventId) => _attempts.AddOrUpdate($"{agent} {eventId}", 1, static (_, count) => count + 1);

    public int AttemptsOf(string agent, string eventId) => _attempts.TryGetValue($"{agent} {eventId}", out var count) ? count : 0;
}
