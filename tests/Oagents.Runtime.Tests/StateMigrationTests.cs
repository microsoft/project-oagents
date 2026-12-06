using Microsoft.Extensions.DependencyInjection;
using Oagents.Runtime.Tests.Agents;
using Oagents.Runtime.Tests.Hosting;
using Oagents.Testing;

namespace Oagents.Runtime.Tests;

/// <summary>
/// State migrations: an agent class's version of its state, to which the runtime migrates the state that an earlier release
/// journaled as the agent activates; and state that a later release journaled, which an earlier one doesn't run. Each cluster
/// runs a release of the pantry's class, and recovers the journals that another's wrote.
/// </summary>
public sealed class StateMigrationTests
{
    private static readonly AgentId Pantry = new("pantry", "p-1");

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AnAgentMigratesItsStateAsItActivatesAndCommitsTheMigrationWithItsNextWrite()
    {
        var notes = await RunAsync(new PantryRelease { Version = 1 }, async cluster =>
        {
            foreach (var note in (string[])["pear 2", "apple 1", "pear 3"])
            {
                await cluster.Agents.SendAsync(Pantry, new Reminded(note), CancellationToken);
            }

            Assert.Equal(["pear 2", "apple 1", "pear 3"], await StockAsync(cluster, stock => stock.Length == 3));
        });

        // Version 2 migrates the notes to quantities as the pantry activates, before it answers.
        var release = new PantryRelease { Version = 2 };
        await using var cluster = await StartAsync(release, notes);
        using var metrics = new MetricRecorder(cluster.Test);
        Assert.Equal(["apple 1", "pear 5"], await Probe(cluster).GetStockAsync());
        Assert.Equal([1], release.Migrations);
        Assert.Single(metrics.Of("oagents.state.migrated", ("oagents.agent.type", "pantry"), ("oagents.state.from_version", "1"), ("oagents.state.to_version", "2")));

        // It commits with the pantry's next journal write: the items, the notes emptied, and the version.
        var journal = cluster.Journals.Of(Pantry);
        Assert.Empty(journal.Writes);
        await cluster.Agents.SendAsync(Pantry, new Reminded("fig 4"), CancellationToken);
        Assert.Equal(["apple 1", "fig 4", "pear 5"], await StockAsync(cluster, stock => stock.Length == 3));
        var first = journal.Entries.Where(entry => entry.Write == 0).ToList();
        Assert.Contains(first, entry => entry.State == "oagents.state.version" && entry.Change[1].GetInt32() == 2);
        Assert.Contains(first, entry => entry.State == "items" && entry.Change[1].GetString() == "pear" && entry.Change[2].GetInt32() == 5);
        Assert.Contains(first, entry => entry.State == "notes" && entry.Command == "clear");
        Assert.Equal([1], release.Migrations);
    }

    [Fact]
    public async Task AnAgentWhoseStateALaterReleaseJournaledDoesntActivate()
    {
        var items = await RunAsync(new PantryRelease { Version = 2 }, async cluster =>
        {
            await cluster.Agents.SendAsync(Pantry, new Reminded("pear 2"), CancellationToken);
            await RemindLaterAsync(cluster, "fig 4");
            Assert.Equal(["pear 2"], await StockAsync(cluster, stock => stock.Length == 1));
        });

        // Version 1 can't read the items: the pantry doesn't activate, and its journal stays as version 2 wrote it, although
        // durable messaging would write it as it started, for the reminder that the pantry's inbox holds.
        await using var cluster = await StartAsync(new PantryRelease { Version = 1 }, items);
        using var metrics = new MetricRecorder(cluster.Test);
        var refused = await Assert.ThrowsAnyAsync<Exception>(() => Probe(cluster).GetStockAsync());
        Assert.Contains(
            "Agent 'pantry/p-1' has state of version 2, which a later release wrote, and its class reads version 1: it runs only where its class reads version 2 or later",
            refused.ToString(),
            StringComparison.Ordinal);
        Assert.Empty(cluster.Journals.Of(Pantry).Writes);
        Assert.NotEmpty(metrics.Of("oagents.state.refused", ("oagents.agent.type", "pantry")));
    }

    [Fact]
    public async Task AMigrationThatThrowsLeavesTheJournalAsItWas()
    {
        var notes = await RunAsync(new PantryRelease { Version = 1 }, async cluster =>
        {
            await cluster.Agents.SendAsync(Pantry, new Reminded("pear 2"), CancellationToken);
            await cluster.Agents.SendAsync(Pantry, new Reminded("apple 1"), CancellationToken);
            await RemindLaterAsync(cluster, "fig 4");
            Assert.Equal(["pear 2", "apple 1"], await StockAsync(cluster, stock => stock.Length == 2));
        });

        // The migration fails before durable messaging starts, which would write the half-done migration with the reminder's
        // record, and again as it stopped.
        var release = new PantryRelease { Version = 2, FailMigration = true };
        await using var cluster = await StartAsync(release, notes);
        var failed = await Assert.ThrowsAnyAsync<Exception>(() => Probe(cluster).GetStockAsync());
        Assert.Contains("The migration fails once it stocked 'pear 2'.", failed.ToString(), StringComparison.Ordinal);
        Assert.Empty(cluster.Journals.Of(Pantry).Writes);

        // Once a fix is deployed, the pantry migrates its state from the journal as it was.
        release.FailMigration = false;
        Assert.Equal(["apple 1", "pear 2"], await Probe(cluster).GetStockAsync());
        Assert.Equal([1, 1], release.Migrations);
    }

    [Fact]
    public async Task ANewAgentsStateStartsAtItsClassesVersion()
    {
        var release = new PantryRelease { Version = 2 };
        await using var cluster = await StartAsync(release, recover: null);
        await cluster.Agents.SendAsync(Pantry, new Reminded("fig 4"), CancellationToken);

        Assert.Equal(["fig 4"], await StockAsync(cluster, stock => stock.Length == 1));
        Assert.Equal([0], release.Migrations);
        Assert.Contains(cluster.Journals.Of(Pantry).Entries, entry => entry.State == "oagents.state.version" && entry.Change[1].GetInt32() == 2);
    }

    [Fact]
    public async Task AClassThatKeepsVersion0JournalsNoVersion()
    {
        var release = new PantryRelease { Version = 0 };
        await using var cluster = await StartAsync(release, recover: null);
        await cluster.Agents.SendAsync(Pantry, new Reminded("fig 4"), CancellationToken);

        Assert.Equal(["fig 4"], await StockAsync(cluster, stock => stock.Length == 1));
        Assert.Empty(release.Migrations);
        Assert.DoesNotContain(cluster.Journals.Of(Pantry).Entries, entry => entry.State == "oagents.state.version");
    }

    [Fact]
    public async Task AStateVersionIs0OrMore()
    {
        await using var cluster = await StartAsync(new PantryRelease { Version = -1 }, recover: null);
        var refused = await Assert.ThrowsAnyAsync<Exception>(() => Probe(cluster).GetStockAsync());
        Assert.Contains("Agent 'pantry/p-1' has state version -1: an agent class's StateVersion is 0 or more.", refused.ToString(), StringComparison.Ordinal);
    }

    // Runs a release's cluster until its journals settle, and copies them as it stops.
    private static async Task<JournalSet> RunAsync(PantryRelease release, Func<AgentCluster, Task> run)
    {
        var cluster = await StartAsync(release, recover: null);
        try
        {
            await run(cluster);

            // Long enough for the wake-up that durable messaging schedules a second after a write to run: if the copy kept it
            // due, the next cluster would run it as it recovers, and activate the pantry before the test does.
            await cluster.SettleAsync(CancellationToken, quiet: TimeSpan.FromSeconds(3));
        }
        finally
        {
            await cluster.DisposeAsync();
        }

        return await cluster.Journals.CopyAsync(CancellationToken);
    }

    private static Task<AgentCluster> StartAsync(PantryRelease release, JournalSet? recover) =>
        AgentCluster.StartAsync(
            CancellationToken,
            configureSilo: silo => silo.Services.AddSingleton(release),
            test: builder =>
            {
                if (recover is not null)
                {
                    builder.RecoverJournals(recover);
                }
            });

    private static IPantryProbe Probe(AgentCluster cluster) => cluster.Client.GetGrain<IPantryProbe>(cluster.Resolver.GetGrainId(Pantry));

    // A reminder for an hour later, which the pantry's inbox holds: so, as the pantry activates, durable messaging writes its
    // journal as it starts.
    private static ValueTask RemindLaterAsync(AgentCluster cluster, string note)
    {
        var reminder = AgentEvent.Create("later", EventTypes.Reminded, "https://tests.contoso.com", new Reminded(note), TestJsonContext.Default.Reminded);
        return cluster.Agents.SendAsync(Pantry, reminder with { DeliverAt = DateTimeOffset.UtcNow.AddHours(1) }, CancellationToken);
    }

    private static async Task<string[]> StockAsync(AgentCluster cluster, Func<string[], bool> done)
    {
        var stock = await Eventually.ReadAsync(() => Probe(cluster).GetStockAsync(), done, cancellationToken: CancellationToken);
        Assert.True(done(stock), $"The pantry stocks [{string.Join(", ", stock)}].");
        return stock;
    }
}
