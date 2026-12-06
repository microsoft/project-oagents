using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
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

    [Fact]
    public async Task ACopyOfTheJournalsRecoversInAnotherClusterAsOfTheTimeItWasCopied()
    {
        // The ponger counts two pings, and has a reminder scheduled for an hour later, when its cluster stops.
        var first = await Cluster().UseFakeTime().StartAsync(CancellationToken);
        try
        {
            await first.Agents.SendAsync(Ponger, new Pinged("now"), CancellationToken);
            await first.Agents.SendAsync(Ponger, new Pinged("later", Later: TimeSpan.FromHours(1)), CancellationToken);
            await first.Deliveries.WaitForAsync(IsPong, cancellationToken: CancellationToken);
            static bool Counted(JournalEntry entry) => entry.State == "pings" && entry.Change[1].GetInt32() == 2;
            Assert.Contains(await Eventually.ReadAsync(() => Task.FromResult(first.Journals.Of(Ponger).Entries), entries => entries.Any(Counted), cancellationToken: CancellationToken), Counted);
        }
        finally
        {
            await first.DisposeAsync();
        }

        var copy = await first.Journals.CopyAsync(CancellationToken);
        Assert.Equal(("json", first.Time.GetUtcNow()), (copy.Format, copy.Time));
        Assert.Contains(copy.Journals, journal => journal.Id.Value.StartsWith("jobs/shards/", StringComparison.Ordinal) && journal.Properties.Count > 0);

        // Saved and read back, it's the same: a list, and the content of each journal as the store held it.
        var directory = Directory.CreateTempSubdirectory("oagents-journals-");
        try
        {
            copy.Save(directory.FullName);
            Assert.Throws<IOException>(() => copy.Save(directory.FullName));
            var loaded = JournalSet.Load(directory.FullName);
            Assert.Equal((copy.Format, copy.Time), (loaded.Format, loaded.Time));
            Assert.Equal(copy.Journals, loaded.Journals);
            Assert.Contains(Directory.GetFiles(directory.FullName), file => Path.GetFileName(file).StartsWith("oagents.agent.ponger%2Fp-1.", StringComparison.Ordinal) && file.EndsWith(".jsonl", StringComparison.Ordinal));

            // A cluster that recovers it starts its clock at the copy's time: the ponger counts on, and its reminder comes due
            // an hour later.
            await using var second = await Cluster().UseFakeTime().RecoverJournals(loaded).StartAsync(CancellationToken);
            Assert.Equal(copy.Time, second.Time.GetUtcNow());
            await second.Agents.SendAsync(Ponger, new Pinged("again"), CancellationToken);
            Assert.Equal(new Ponged("again", 3, 1), PongOf(await second.Deliveries.WaitForAsync(IsPong, cancellationToken: CancellationToken)));

            // The recovered journal's first snapshot is what it recovered, which names its states for the entries after it.
            var journal = second.Journals.Of(Ponger);
            Assert.Equal(Encoding.UTF8.GetString(copy.Journals.Single(copied => copied.Id.Value == "oagents.agent.ponger/p-1").Content.Span), journal.Snapshots[0]);
            Assert.Contains(journal.Entries, entry => entry.State == "pings" && entry.Change[1].GetInt32() == 3);
            await second.AdvanceTimeAsync(TimeSpan.FromHours(1), CancellationToken);
            Assert.Equal(new Ponged("later", 3, 1), PongOf(await second.Deliveries.WaitForAsync(delivery => IsPong(delivery) && PongOf(delivery).Note == "later", cancellationToken: CancellationToken)));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task TheNewSilosTakeOverTheStoppedClustersShardsAndWakeTheirAgents()
    {
        // The ponger's reminder is due an hour later, and only its Durable Jobs shard can wake it: nothing else calls it.
        var first = await Cluster().UseFakeTime().StartAsync(CancellationToken);
        try
        {
            await first.Agents.SendAsync(Ponger, new Pinged("later", Later: TimeSpan.FromHours(1)), CancellationToken);
            static bool Counted(JournalEntry entry) => entry.State == "pings" && entry.Change[1].GetInt32() == 1;
            Assert.Contains(await Eventually.ReadAsync(() => Task.FromResult(first.Journals.Of(Ponger).Entries), entries => entries.Any(Counted), cancellationToken: CancellationToken), Counted);
        }
        finally
        {
            await first.DisposeAsync();
        }

        // A cluster that has run longer records a later membership version with its shards, which the new cluster hasn't
        // reached, and would wait for before it took them over.
        var copy = await first.Journals.CopyAsync(CancellationToken);
        Assert.Contains(copy.Journals, journal => journal.Properties.ContainsKey("DurableJobsMembershipVersion"));
        var later = new JournalSet(copy.Format, copy.Time, copy.Journals.Select(journal => journal.Properties.ContainsKey("DurableJobsMembershipVersion")
            ? journal with { Properties = new Dictionary<string, string>(journal.Properties) { ["DurableJobsMembershipVersion"] = "100" } }
            : journal));

        await using var second = await Cluster().UseFakeTime().RecoverJournals(later).StartAsync(CancellationToken);
        await second.AdvanceTimeAsync(TimeSpan.FromHours(1), CancellationToken);
        Assert.Equal(new Ponged("later", 1, 1), PongOf(await second.Deliveries.WaitForAsync(IsPong, TimeSpan.FromSeconds(30), CancellationToken)));
    }

    [Fact]
    public async Task RecoveredDeadLettersStayHoweverLongAgoTheJournalsWereCopied()
    {
        // A ponger takes pings, not pongs: a pong sent to it is dead-lettered.
        var first = await Cluster().UseFakeTime().StartAsync(CancellationToken);
        try
        {
            await first.Agents.SendAsync(Ponger, new Ponged("stray", 0, 1), CancellationToken);
            Assert.Single(await Eventually.ReadAsync(() => first.DeadLetters.GetAsync(Ponger, CancellationToken).AsTask(), letters => letters.Count == 1, cancellationToken: CancellationToken));
        }
        finally
        {
            await first.DisposeAsync();
        }

        // Durable messaging stamps dead letters with real time, and keeps them for 30 days unless configured otherwise: as if
        // the journals had been copied 60 days ago.
        var copy = await first.Journals.CopyAsync(CancellationToken);
        var aged = new JournalSet(copy.Format, copy.Time, copy.Journals.Select(journal => journal with
        {
            Content = Encoding.UTF8.GetBytes(Regex.Replace(
                Encoding.UTF8.GetString(journal.Content.Span),
                "\"DeadLetteredAt\":\"([^\"]+)\"",
                match => $"\"DeadLetteredAt\":\"{DateTimeOffset.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture).AddDays(-60):O}\"")),
        }));

        await using var second = await Cluster().UseFakeTime().RecoverJournals(aged).StartAsync(CancellationToken);
        var letter = Assert.Single(await second.DeadLetters.GetAsync(Ponger, CancellationToken));
        Assert.True(letter.DeadLetteredAt < DateTimeOffset.UtcNow.AddDays(-59), $"The dead letter is from {letter.DeadLetteredAt:O}.");
    }

    [Fact]
    public async Task JournalsToRecoverAreInTheFormatThatTheSilosWrite()
    {
        var copy = new JournalSet("json", time: null, [new JournalCopy(new JournalId("oagents.agent.ponger/p-1"), new Dictionary<string, string>(), "[0,[\"set\",\"pings\",8]]\n"u8.ToArray())]);
        var starting = Cluster()
            .RecoverJournals(copy)
            .ConfigureSilo(silo => silo.Services.Configure<JournaledStateManagerOptions>(options => options.JournalFormatKey = "orleans-binary"))
            .StartAsync(CancellationToken);

        var refused = await Assert.ThrowsAnyAsync<Exception>(() => starting);
        Assert.Contains("configure JournaledStateManagerOptions.JournalFormatKey = \"json\"", refused.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void JournalsWhoseIdsDifferOnlyInCaseOrAreLongHaveFilesOfTheirOwn()
    {
        var directory = Directory.CreateTempSubdirectory("oagents-journals-");
        try
        {
            JournalCopy[] journals =
            [
                new(new JournalId("oagents.agent.customer/Alice"), new Dictionary<string, string>(), "[0,[\"set\",\"name\",8]]\n"u8.ToArray()),
                new(new JournalId("oagents.agent.customer/alice"), new Dictionary<string, string>(), "[0,[\"set\",\"other\",8]]\n"u8.ToArray()),
                new(new JournalId($"oagents.agent.customer/{new string('x', 1_000)}"), new Dictionary<string, string>(), "[0,[\"set\",\"long\",8]]\n"u8.ToArray()),
                new(new JournalId($"oagents.agent.customer/{new string('x', 999)}y"), new Dictionary<string, string>(), "[0,[\"set\",\"longer\",8]]\n"u8.ToArray()),
            ];
            new JournalSet("json", time: null, journals).Save(directory.FullName);

            Assert.Equal(5, Directory.GetFiles(directory.FullName).Length);
            Assert.Equal(journals.OrderBy(journal => journal.Id.Value, StringComparer.Ordinal), JournalSet.Load(directory.FullName).Journals);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void ASavedSetNeedsItsListAndEveryJournalItLists()
    {
        var directory = Directory.CreateTempSubdirectory("oagents-journals-");
        try
        {
            Assert.Throws<FileNotFoundException>(() => JournalSet.Load(directory.FullName));
            new JournalSet("orleans-binary", time: null, [new JournalCopy(new JournalId("jobs/shards/a"), new Dictionary<string, string> { ["owner"] = "s" }, new byte[] { 1, 2 })]).Save(directory.FullName);
            Assert.Equal([1, 2], JournalSet.Load(directory.FullName).Journals.Single().Content.ToArray());

            File.Delete(Assert.Single(Directory.GetFiles(directory.FullName, "jobs%2Fshards%2Fa.*.bin")));
            Assert.Contains("'jobs/shards/a'", Assert.Throws<FileNotFoundException>(() => JournalSet.Load(directory.FullName)).Message, StringComparison.Ordinal);
            Assert.Throws<ArgumentException>(() => new JournalSet("json", time: null, [new JournalCopy(new JournalId("a/b"), new Dictionary<string, string>(), default), new JournalCopy(new JournalId("a/b"), new Dictionary<string, string>(), default)]));

            // Copies are equal when their ids, properties and bytes are.
            var copy = new JournalCopy(new JournalId("a/b"), new Dictionary<string, string> { ["owner"] = "s" }, new byte[] { 1 });
            Assert.Equal(copy, copy with { Properties = new Dictionary<string, string> { ["owner"] = "s" }, Content = new byte[] { 1 } });
            Assert.NotEqual(copy, copy with { Properties = new Dictionary<string, string> { ["owner"] = "t" } });
            Assert.NotEqual(copy, copy with { Content = new byte[] { 2 } });
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
