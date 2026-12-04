using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Oagents.Runtime;
using Orleans.Durable.Journaling;
using static Oagents.Testing.Tests.Kit;

namespace Oagents.Testing.Tests;

/// <summary>The silos' shared journal store records every write, and fails the writes that a test says to.</summary>
public sealed class JournalTests
{
    private static readonly AgentId Ponger = new("ponger", "p-1");

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RecordsAnAgentsWritesWithTheStateThatEachEntryChanges()
    {
        await using var cluster = await Cluster().StartAsync(CancellationToken);
        await cluster.Agents.SendAsync(Ponger, new Pinged("hello"), CancellationToken);
        await cluster.Deliveries.WaitForAsync(IsPong, cancellationToken: CancellationToken);

        var journal = cluster.Journals.Of(Ponger);
        var counted = Assert.Single(journal.Entries, entry => entry.State == "pings");
        Assert.Equal(("set", 1, null), (counted.Command, counted.Change[1].GetInt32(), counted.Kind));
        Assert.Contains("[0,[\"set\",\"pings\",", journal.Writes[0], StringComparison.Ordinal);
        Assert.Contains($",{counted.Change.GetRawText()}]", journal.Writes[counted.Write], StringComparison.Ordinal);

        // The handler's change commits with the event's completion, in one write.
        var completed = Assert.Single(journal.Entries, entry => entry.State == "orleans.messaging.inbox" && entry.Kind == "complete");
        Assert.Equal(("set", counted.Write), (completed.Command, completed.Write));

        // A grain's journal is the same, by its grain id; one that hasn't written has no writes.
        var grain = cluster.Client.ServiceProvider.GetRequiredService<IAgentIdResolver>().GetGrainId(Ponger);
        Assert.Equal(journal.Writes, cluster.Journals.Of(grain).Writes);
        Assert.Empty(cluster.Journals.Of(new AgentId("ponger", "idle")).Writes);
    }

    [Fact]
    public async Task KeepsTheSnapshotsThatReplaceAJournalApartFromItsWrites()
    {
        // The store compacts a journal into a snapshot after as many writes as the silos' volatile journal storage would.
        await using var cluster = await Cluster()
            .ConfigureSilo(silo => silo.Services.Configure<VolatileJournalStorageOptions>(options => options.MaxAppendsBeforeSnapshot = 10))
            .StartAsync(CancellationToken);
        var journal = cluster.Journals.Of(Ponger);

        for (var ping = 1; journal.Snapshots.Count == 0 && ping <= 10; ping++)
        {
            await cluster.Agents.SendAsync(Ponger, new Pinged($"ping {ping}"), CancellationToken);
            await cluster.Deliveries.WaitForAsync(delivery => IsPong(delivery) && PongOf(delivery).Note == $"ping {ping}", cancellationToken: CancellationToken);
        }

        var snapshot = Assert.Single(journal.Snapshots.Take(1));
        Assert.StartsWith("[0,[\"snapshot\",[[", snapshot, StringComparison.Ordinal);
        Assert.DoesNotContain(snapshot, journal.Writes);

        // The writes after it change the states that the writes before it named.
        Assert.DoesNotContain(journal.Entries, entry => entry.State.StartsWith('#'));
    }

    [Fact]
    public async Task AWriteThatTheTestFailsFailsTheDeliveryThatMadeIt()
    {
        await using var cluster = await Cluster().StartAsync(CancellationToken);
        var journal = cluster.Journals.Of(Ponger);
        journal.FailNextWrite();

        // The ponger's inbox can't write its acceptance of the ping, so the client delivers the ping again a second later.
        var sending = Stopwatch.StartNew();
        await cluster.Agents.SendAsync(Ponger, new Pinged("hello"), CancellationToken);
        Assert.InRange(sending.Elapsed, TimeSpan.FromSeconds(0.9), TimeSpan.FromSeconds(30));

        Assert.Equal(new Ponged("hello", 1, 1), PongOf(await cluster.Deliveries.WaitForAsync(IsPong, cancellationToken: CancellationToken)));
        Assert.Single(journal.Entries, entry => entry.State == "orleans.messaging.inbox" && entry.Kind == "accept");
        Assert.Single(cluster.Deliveries.All, delivery => delivery.Receiver == Ponger);
    }

    [Fact]
    public async Task AnAgentRecoversItsJournalInTheFormatItsSiloWrites()
    {
        // The shared store marks each write with the silos' journal format, which recovery reads it by.
        await using var cluster = await Cluster()
            .ConfigureSilo(silo => silo.Services.Configure<JournaledStateManagerOptions>(options => options.JournalFormatKey = "orleans-binary"))
            .StartAsync(CancellationToken);
        await cluster.Agents.SendAsync(Ponger, new Pinged("before"), CancellationToken);
        await cluster.Deliveries.WaitForAsync(IsPong, cancellationToken: CancellationToken);

        await cluster.StartSiloAsync();
        await cluster.StopSiloHostingAsync(Ponger, CancellationToken);
        await cluster.Agents.SendAsync(Ponger, new Pinged("after"), CancellationToken);
        var pong = await cluster.Deliveries.WaitForAsync(delivery => IsPong(delivery) && PongOf(delivery).Note == "after", TimeSpan.FromSeconds(60), CancellationToken);
        Assert.Equal(new Ponged("after", 2, 1), PongOf(pong));
        Assert.ThrowsAny<JsonException>(() => cluster.Journals.Of(Ponger).Entries);
    }
}
