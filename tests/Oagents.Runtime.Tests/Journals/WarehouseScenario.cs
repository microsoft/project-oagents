using Microsoft.Extensions.DependencyInjection;
using Oagents.Hosting;
using Oagents.Runtime.Tests.Hosting;
using Oagents.Testing;
using Orleans.Durable.Journaling;
using Orleans.Durable.Journaling.Json;

namespace Oagents.Runtime.Tests.Journals;

/// <summary>
/// The warehouse's scenario, which leaves work pending in every piece of state that Oagents journals, in both of Orleans'
/// journal formats, and with its journals snapshotted after each write, or not: and the work that a cluster that recovers
/// its journals does to finish it, and what it checks.
/// </summary>
internal static class WarehouseScenario
{
    /// <summary>How long the inventory waits for a missing count, on the fake clock.</summary>
    public static readonly TimeSpan GapTimeout = TimeSpan.FromMinutes(1);

    private static readonly AgentId Warehouse = new("warehouse", "w-1");
    private static readonly AgentId Inventory = new("inventory", "i-1");
    private static readonly AgentId Picker = new("picker", "k-1");
    private static readonly AgentId[] Dispatchers = [new("dispatcher", "d-1"), new("dispatcher", "d-2")];

    /// <summary>Starts the warehouse's cluster, on a fake clock, recovering a set of journals if given.</summary>
    public static Task<AgentCluster> StartAsync(string format, bool snapshots, JournalSet? recover, CancellationToken cancellationToken) =>
        AgentCluster.StartAsync(
            cancellationToken,
            oagents: options =>
            {
                options.Ordering = new OrderingPolicy { GapTimeout = GapTimeout };
                options
                    .AddOrderedTopic(WarehouseTypes.ShelfCounted)
                    .SetRetryPolicy("picker", new RetryPolicy { MaxAttempts = 3, MaxDelay = TimeSpan.FromSeconds(2) })
                    .Subscribe(Subscription.ForAgent(WarehouseTypes.OrderPicked, new AgentId("packer", "p-1")))
                    .Subscribe(Subscription.ForAgent(WarehouseTypes.OrderPicked, new AgentId("packer", "p-2")))
                    .Subscribe(Subscription.ForAgent(WarehouseTypes.DispatchDue, Dispatchers[0]))
                    .Subscribe(Subscription.ForAgent(WarehouseTypes.DispatchDue, Dispatchers[1]));
            },
            configureSilo: silo =>
            {
                silo.UseJsonJournalFormat(WarehouseJsonContext.Default);
                silo.Services.Configure<JournaledStateManagerOptions>(options => options.JournalFormatKey = format);
                if (snapshots)
                {
                    silo.Services.Configure<VolatileJournalStorageOptions>(options => options.MaxAppendsBeforeSnapshot = 1);
                }
            },
            test: builder =>
            {
                builder.UseFakeTime();
                if (recover is not null)
                {
                    builder.RecoverJournals(recover);
                }
            });

    /// <summary>Runs the warehouse until it has work pending in every piece of state that Oagents journals.</summary>
    /// <returns>What to dispose once the cluster has stopped: the deliveries withheld until then.</returns>
    public static async Task<IDisposable> LeaveWorkPendingAsync(AgentCluster cluster, CancellationToken cancellationToken)
    {
        // Deliveries that stay in their senders' outboxes: an order picked, for one packer; the reminder for an hour later, for
        // one dispatcher, and the picker's task for then; and two counts, one of which the inventory gives up on.
        var withheld = cluster.Deliveries.Withhold(delivery =>
            (delivery.Receiver == new AgentId("packer", "p-2") && delivery.Event.Type == WarehouseTypes.OrderPicked)
            || (delivery.Receiver == Dispatchers[1] && delivery.Event.Type == WarehouseTypes.DispatchDue)
            || (delivery.Receiver == Picker && delivery.Event.GetData(WarehouseJsonContext.Default.TaskAssigned)?.Task == "pack o-1")
            || (delivery.Event.Type == WarehouseTypes.ShelfCounted && $"{Stocktaker(delivery.Event.Source)} {Count(delivery.Event)}" is "s-1 2" or "s-2 1"));

        // A gap that times out: the inventory gives up on s-2's first count, and records it as missed. It starts the gap's
        // timer as it takes the second count, which the clock waits for.
        await cluster.Agents.SendAsync(new AgentId("stocktaker", "s-2"), new CountRequested(Inventory.Key, 1, 2), cancellationToken);
        await cluster.Deliveries.WaitForAsync(delivery => delivery.Receiver == Inventory && Stocktaker(delivery.Event.Source) == "s-2" && Count(delivery.Event) == 2, cancellationToken: cancellationToken);
        await JournaledAsync(cluster, Inventory, "oagents-gap-check", cancellationToken);
        await cluster.Test.AdvanceTimeAsync(GapTimeout + TimeSpan.FromSeconds(1), cancellationToken);
        await StateOfAsync(cluster, Inventory, state => state.Length == 1, cancellationToken);

        // An order: the warehouse's state; an event published to two packers, and journaled once for both; and, for an hour
        // later, an event published to two dispatchers, which one's inbox holds, and a task sent to the picker.
        await cluster.Agents.SendAsync(Warehouse, new OrderReceived("o-1", ["pear", "apple"]), cancellationToken);
        await StateOfAsync(cluster, new AgentId("packer", "p-1"), state => state.Length == 1, cancellationToken);
        await cluster.Deliveries.WaitForAsync(delivery => delivery.Receiver == Dispatchers[0], cancellationToken: cancellationToken);

        // A gap that's still open: the inventory holds s-1's third count until its second arrives.
        await cluster.Agents.SendAsync(new AgentId("stocktaker", "s-1"), new CountRequested(Inventory.Key, 1, 3), cancellationToken);
        await StateOfAsync(cluster, Inventory, state => state.Length == 2, cancellationToken);
        await cluster.Deliveries.WaitForAsync(delivery => delivery.Receiver == Inventory && Stocktaker(delivery.Event.Source) == "s-1" && Count(delivery.Event) == 3, cancellationToken: cancellationToken);

        // A task to retry, and a dead letter.
        await cluster.Agents.SendAsync(Picker, new TaskAssigned("poison"), cancellationToken);
        await cluster.Agents.SendAsync(Picker, new TaskAssigned("fail-once"), cancellationToken);
        Assert.Single(await Eventually.ReadAsync(() => cluster.Test.DeadLetters.GetAsync(Picker, cancellationToken).AsTask(), letters => letters.Count == 1, cancellationToken: cancellationToken));

        await JournaledAsync(cluster, Picker, "/attempt-2", cancellationToken);

        // A subscription at run time, which the subscription registry journals.
        await cluster.Client.ServiceProvider.GetRequiredService<ISubscriptions>().SubscribeAsync(Subscription.ForType(WarehouseTypes.OrderPicked, "auditor"), cancellationToken);

        // The deliveries that went out retire, and nothing else moves until the clock does: so each run stops with the same
        // work pending.
        await SettleAsync(cluster, cancellationToken);
        return withheld;
    }

    // Waits until an agent's journal holds a text, in a write or a snapshot, in either format: such as a message's id.
    private static async Task JournaledAsync(AgentCluster cluster, AgentId agent, string text, CancellationToken cancellationToken)
    {
        var journal = cluster.Journals.Of(agent);
        bool Holds(IReadOnlyList<string> texts) => texts.Any(written => written.Contains(text, StringComparison.Ordinal));
        Assert.True(
            Holds(await Eventually.ReadAsync(() => Task.FromResult<IReadOnlyList<string>>([.. journal.Writes, .. journal.Snapshots]), Holds, cancellationToken: cancellationToken)),
            $"{agent}'s journal doesn't hold '{text}'.");
    }

    // Waits until no journal has been written for a second.
    private static async Task SettleAsync(AgentCluster cluster, CancellationToken cancellationToken)
    {
        var started = DateTime.UtcNow;
        var operations = Operations(cluster);
        var since = DateTime.UtcNow;
        while (DateTime.UtcNow - since < TimeSpan.FromSeconds(1))
        {
            Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(30), "The warehouse's journals were still being written after 30 seconds.");
            await Task.Delay(100, cancellationToken);
            if (Operations(cluster) is var current && current != operations)
            {
                (operations, since) = (current, DateTime.UtcNow);
            }
        }

        static int Operations(AgentCluster cluster) => cluster.Journals.All.Sum(journal => journal.Writes.Count + journal.Snapshots.Count);
    }

    /// <summary>Finishes the work that the recovered journals left pending, and checks what each agent did.</summary>
    /// <remarks>
    /// The cluster's clock starts where the journals' left off. Within seconds, the withheld deliveries go out, the retry runs,
    /// the open gap closes and the count that the inventory gave up on arrives late; the clock moves no further until they
    /// have, since the gap times out a minute after it opened. Then the reminders and the task for an hour later come due.
    /// </remarks>
    public static async Task FinishAndCheckAsync(AgentCluster cluster, CancellationToken cancellationToken)
    {
        await cluster.Test.AdvanceTimeAsync(TimeSpan.FromSeconds(5), cancellationToken);

        // The dispatcher whose inbox holds the reminder activates now, an hour early: it waits for the reminder's time, which its
        // inbox recovered, or notes the reminder as early.
        await StateOfAsync(cluster, Dispatchers[0], cancellationToken);
        await StateOfAsync(cluster, new AgentId("packer", "p-2"), state => state.Length == 1, cancellationToken);
        await StateOfAsync(cluster, Picker, state => state.Length == 1, cancellationToken);
        await StateOfAsync(cluster, Inventory, state => state.Length == 4, cancellationToken);
        Assert.Equal(2, (await Eventually.ReadAsync(() => cluster.Test.DeadLetters.GetAsync(Inventory, cancellationToken).AsTask(), letters => letters.Count == 2, TimeSpan.FromSeconds(30), cancellationToken)).Count);

        await cluster.Test.AdvanceTimeAsync(TimeSpan.FromHours(1), cancellationToken);
        await StateOfAsync(cluster, Dispatchers[0], state => state.Length == 1, cancellationToken);
        await StateOfAsync(cluster, Dispatchers[1], state => state.Length == 1, cancellationToken);
        await StateOfAsync(cluster, Picker, state => state.Length == 2, cancellationToken);

        // The subscriptions, in code and at run time, still route; and s-1 numbers its next count after its third.
        await cluster.Agents.PublishAsync(new OrderPicked("o-9"), "o-9", cancellationToken);
        await cluster.Agents.SendAsync(new AgentId("stocktaker", "s-1"), new CountRequested(Inventory.Key, 4, 4), cancellationToken);
        await StateOfAsync(cluster, new AgentId("auditor", "o-9"), state => state.Length == 1, cancellationToken);
        await StateOfAsync(cluster, Inventory, state => state.Length == 5, cancellationToken);

        Assert.Equal(
            ["last o-1", "order o-1: pear, apple", "received o-1", "backlog o-1", "items apple, pear", "history received o-1"],
            await StateOfAsync(cluster, Warehouse, cancellationToken));
        Assert.Equal(["o-1", "o-9"], await StateOfAsync(cluster, new AgentId("packer", "p-1"), state => state.Length == 2, cancellationToken));
        Assert.Equal(["o-1", "o-9"], await StateOfAsync(cluster, new AgentId("packer", "p-2"), state => state.Length == 2, cancellationToken));
        Assert.Equal(["o-1"], await StateOfAsync(cluster, Dispatchers[0], cancellationToken));
        Assert.Equal(["o-1"], await StateOfAsync(cluster, Dispatchers[1], cancellationToken));
        Assert.Equal(["o-9"], await StateOfAsync(cluster, new AgentId("auditor", "o-9"), cancellationToken));
        Assert.Equal(
            ["s-2 2", "s-1 1", "s-1 2", "s-1 3", "s-1 4"],
            (await StateOfAsync(cluster, Inventory, cancellationToken)).Select(count => count[(count.LastIndexOf('/') + 1)..]));
        Assert.Equal(["fail-once at attempt 2", "pack o-1 at attempt 1"], await StateOfAsync(cluster, Picker, cancellationToken));

        var poisoned = Assert.Single(await cluster.Test.DeadLetters.GetAsync(Picker, cancellationToken));
        Assert.Equal(new TaskAssigned("poison"), poisoned.Event?.GetData(WarehouseJsonContext.Default.TaskAssigned));
        Assert.Contains("Task poison can never be done.", poisoned.Reason, StringComparison.Ordinal);

        // The gap that timed out: the count it gave up on, as missing, and as dead-lettered when it arrived late.
        var letters = await cluster.Test.DeadLetters.GetAsync(Inventory, cancellationToken);
        var missing = Assert.Single(letters, letter => letter.Kind == DeadLetterKind.Missing);
        Assert.Equal("stocktaker/s-2", missing.Sender?.ToString());
        Assert.Contains("Event 1 of the ordered events that 'stocktaker/s-2' sends", missing.Reason, StringComparison.Ordinal);
        var late = Assert.Single(letters, letter => letter.Kind != DeadLetterKind.Missing);
        Assert.Equal(new ShelfCounted(1), late.Event?.GetData(WarehouseJsonContext.Default.ShelfCounted));
        Assert.Contains("number 1 of the ordered events that 'stocktaker/s-2' sends it", late.Reason, StringComparison.Ordinal);
    }

    private static Task<string[]> StateOfAsync(AgentCluster cluster, AgentId agent, CancellationToken cancellationToken) =>
        cluster.Client.GetGrain<IWarehouseProbe>(cluster.Resolver.GetGrainId(agent)).GetStateAsync().WaitAsync(cancellationToken);

    // Waits for an agent's state to be done, and fails if it isn't within 30 seconds.
    private static async Task<string[]> StateOfAsync(AgentCluster cluster, AgentId agent, Func<string[], bool> done, CancellationToken cancellationToken)
    {
        var state = await Eventually.ReadAsync(() => StateOfAsync(cluster, agent, cancellationToken), done, TimeSpan.FromSeconds(30), cancellationToken);
        Assert.True(done(state), $"{agent} has [{string.Join(", ", state)}].");
        return state;
    }

    private static string Stocktaker(string source) => source[(source.LastIndexOf('/') + 1)..];

    private static int? Count(AgentEvent @event) => @event.GetData(WarehouseJsonContext.Default.ShelfCounted)?.Number;
}
