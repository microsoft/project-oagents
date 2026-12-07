using System.Text;
using Oagents.Hosting;
using Oagents.Runtime.Tests.Agents;
using Oagents.Runtime.Tests.Hosting;
using Oagents.Testing;

namespace Oagents.Runtime.Tests;

/// <summary>
/// The schedules that agent types declare, with <see cref="ScheduleAttribute"/> or in code, on the test cluster's fake clock:
/// every agent of the type keeps them from its first activation, as the release that it runs declares them, and handles
/// their occurrences, which no handler sets or cancels.
/// </summary>
public sealed class DeclaredScheduleTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task EveryAgentOfAClassKeepsTheSchedulesThatItDeclaresAndHandlesTheirOccurrences()
    {
        await using var cluster = await StartAsync();
        var now = await AfterMidnightAsync(cluster);
        var check = now.AddMinutes(9);
        string[] keys = ["n-1", "n-2", "n-3"];
        var digests = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            // From its first activation, here for a call rather than an event: H picks its digest's minute.
            var digest = Format(CronSchedule.Parse("H 9 * * *", "Europe/Amsterdam", new AgentId("newsletter", key), "digest").NextAfter(now));
            Assert.Equal(
                [
                    $"check next {Format(check)} previous - cron */10 * * * * zone - declared",
                    $"digest next {digest} previous - cron H 9 * * * zone Europe/Amsterdam declared",
                ],
                await Newsletter(cluster, key).GetSchedulesAsync());
            Assert.True(digests.Add(digest), $"Two newsletters' digests are due at {digest}.");
        }

        // Each handles each occurrence once: one that the runtime sent from the agent's own source, which no event caused.
        await cluster.Test.AdvanceTimeAsync(TimeSpan.FromMinutes(10), CancellationToken);
        foreach (var key in keys)
        {
            await TriggeredAsync(Newsletter(cluster, key), 1);
        }

        await cluster.Test.AdvanceTimeAsync(TimeSpan.FromMinutes(10), CancellationToken);
        foreach (var key in keys)
        {
            var probe = Newsletter(cluster, key);
            Assert.Equal([$"check {Format(check)} after -", $"check {Format(check.AddMinutes(10))} after {Format(check)}"], await TriggeredAsync(probe, 2));
            Assert.Equal(
                [$"check from oagents://test/newsletter/{key} cause - correlation - tenant - session - actor -"],
                (await probe.GetEnvelopesAsync()).Distinct());
            Assert.Equal(1, await probe.GetPendingWakeUpsAsync());
        }
    }

    [Fact]
    public async Task AnAgentKeepsTheSchedulesThatItsClassDeclaresAsTheyWereAcrossActivations()
    {
        var check = default(DateTimeOffset);
        var digest = string.Empty;
        var journals = await RunAsync(null, async cluster =>
        {
            var now = await AfterMidnightAsync(cluster);
            check = now.AddMinutes(9);
            var probe = Newsletter(cluster, "n-1");
            digest = (await probe.GetSchedulesAsync())[1];
            await cluster.Test.AdvanceTimeAsync(TimeSpan.FromMinutes(10), CancellationToken);
            await TriggeredAsync(probe, 1);
        });

        // A new activation finds them as the last one left them, with the wake-up that it sent, and writes none of them.
        await using var recovered = await StartAsync(recover: journals);
        var probe = Newsletter(recovered, "n-1");
        Assert.Equal(
            [$"check next {Format(check.AddMinutes(10))} previous {Format(check)} cron */10 * * * * zone - declared", digest],
            await probe.GetSchedulesAsync());
        Assert.Equal(1, await probe.GetPendingWakeUpsAsync());
        Assert.DoesNotContain(recovered.Journals.Of(new AgentId("newsletter", "n-1")).Writes, write => write.Contains("\"Generation\"", StringComparison.Ordinal));

        await recovered.Test.AdvanceTimeAsync(TimeSpan.FromMinutes(10), CancellationToken);
        Assert.Equal($"check {Format(check.AddMinutes(10))} after {Format(check)}", (await TriggeredAsync(probe, 2))[1]);
    }

    [Fact]
    public async Task AnAgentsSchedulesFollowWhatTheReleaseThatItRunsDeclaresAsItActivates()
    {
        var now = default(DateTimeOffset);
        var journals = await RunAsync(
            options => options
                .AddSchedule("almanac", "kept", "*/15 * * * *")
                .AddSchedule("almanac", "changed", "0 * * * *")
                .AddSchedule("almanac", "rezoned", "0 * * * *")
                .AddSchedule("almanac", "dropped", "*/10 * * * *"),
            async cluster =>
            {
                // At 00:01, a plan sets a schedule of the almanac's own, which the next release declares as it is.
                now = await AfterMidnightAsync(cluster);
                var plan = AgentEvent.Create("plan-1", ScheduleTypes.Planned, "https://planning.contoso.com", new Plan("cron", "adopted", Cron: "*/5 * * * *"), TestJsonContext.Default.Plan) with
                {
                    CorrelationId = "c-1",
                    TenantId = "contoso",
                    SessionId = "s-1",
                    Actor = "ana",
                };
                await cluster.Agents.SendAsync(new AgentId("almanac", "a-1"), plan, CancellationToken);
                await SchedulesAsync(Almanac(cluster, "a-1"), schedules => schedules.Length == 5);

                // At 00:16, those every five, ten and fifteen minutes have triggered once, for their latest occurrences.
                await cluster.Test.AdvanceTimeAsync(TimeSpan.FromMinutes(15), CancellationToken);
                Assert.Equal(
                    [$"adopted {Format(now.AddMinutes(14))} after -", $"dropped {Format(now.AddMinutes(9))} after -", $"kept {Format(now.AddMinutes(14))} after -"],
                    (await TriggeredAsync(Almanac(cluster, "a-1"), 3)).Order(StringComparer.Ordinal));
                Assert.Contains(
                    "adopted from oagents://test/almanac/a-1 cause plan-1 correlation c-1 tenant contoso session s-1 actor ana",
                    await Almanac(cluster, "a-1").GetEnvelopesAsync());
            });

        // The next release declares one schedule as it was, another anew, one with another expression and one in another time
        // zone; one that the almanac set, as it is; and no longer one of them. They follow it as the almanac activates.
        await using var release = await StartAsync(
            options => options
                .AddSchedule("almanac", "kept", "*/15 * * * *")
                .AddSchedule("almanac", "changed", "30 * * * *")
                .AddSchedule("almanac", "rezoned", "0 * * * *", "Asia/Kolkata")
                .AddSchedule("almanac", "adopted", "*/5 * * * *")
                .AddSchedule("almanac", "added", "@hourly"),
            recover: journals);
        var probe = Almanac(release, "a-1");
        Assert.Equal(
            [
                $"added next {Format(now.AddMinutes(59))} previous - cron @hourly zone - declared",
                $"adopted next {Format(now.AddMinutes(19))} previous {Format(now.AddMinutes(14))} cron */5 * * * * zone - declared",
                $"changed next {Format(now.AddMinutes(29))} previous - cron 30 * * * * zone - declared",
                $"kept next {Format(now.AddMinutes(29))} previous {Format(now.AddMinutes(14))} cron */15 * * * * zone - declared",
                $"rezoned next {Format(now.AddMinutes(29))} previous - cron 0 * * * * zone Asia/Kolkata declared",
            ],
            await probe.GetSchedulesAsync());

        // The schedule that the almanac set is its class's now: its occurrences go on, and no event causes them.
        await release.Test.AdvanceTimeAsync(TimeSpan.FromMinutes(4), CancellationToken);
        Assert.Equal($"adopted {Format(now.AddMinutes(19))} after {Format(now.AddMinutes(14))}", (await TriggeredAsync(probe, 4))[3]);
        Assert.Equal(
            "adopted from oagents://test/almanac/a-1 cause - correlation - tenant - session - actor -",
            (await probe.GetEnvelopesAsync())[^1]);
    }

    [Fact]
    public async Task AHandlerReadsTheSchedulesThatItsClassDeclaresButCantSetOrCancelThem()
    {
        await using var cluster = await StartAsync();
        var now = await AfterMidnightAsync(cluster);
        var newsletter = new AgentId("newsletter", "n-1");
        await cluster.Agents.SendAsync(newsletter, new Plan("cron", "check", Cron: "*/5 * * * *"), CancellationToken);
        await cluster.Agents.SendAsync(newsletter, new Plan("once", "digest", now.AddHours(1)), CancellationToken);
        await cluster.Agents.SendAsync(newsletter, new Plan("cancel", "check"), CancellationToken);

        // A schedule of its own, which a handler sets, it keeps alongside them.
        await cluster.Agents.SendAsync(newsletter, new Plan("once", "reminder", now.AddHours(1)), CancellationToken);
        var probe = Newsletter(cluster, "n-1");
        Assert.Equal(
            [
                "Agent 'newsletter/n-1' can't set or cancel its schedule 'check', which its class declares: the agent keeps it as its class declares it, and a handler reads it.",
                "Agent 'newsletter/n-1' can't set or cancel its schedule 'check', which its class declares: the agent keeps it as its class declares it, and a handler reads it.",
                "Agent 'newsletter/n-1' can't set or cancel its schedule 'digest', which its class declares: the agent keeps it as its class declares it, and a handler reads it.",
            ],
            (await Eventually.ReadAsync(() => probe.GetNotesAsync(), notes => notes.Length == 3, Wait, CancellationToken)).Order(StringComparer.Ordinal));

        var schedules = await SchedulesAsync(probe, schedules => schedules.Length == 3);
        Assert.Equal($"check next {Format(now.AddMinutes(9))} previous - cron */10 * * * * zone - declared", schedules[0]);
        Assert.EndsWith("cron H 9 * * * zone Europe/Amsterdam declared", schedules[1], StringComparison.Ordinal);
        Assert.Equal($"reminder next {Format(now.AddHours(1))} previous - cron - zone -", schedules[2]);
    }

    [Fact]
    public async Task AScheduleThatAReleaseWithoutDeclaredSchedulesRewroteWithoutItsMarkIsStillTheClasss()
    {
        // The census, which the almanac's class declares, and a schedule of the almanac's own, which a handler set; then the
        // journals as a release without declared schedules leaves them, which rewrites the census without its mark as it triggers.
        var now = default(DateTimeOffset);
        var journals = Unmarked(await RunAsync(
            options => options.AddSchedule("almanac", "census", "0 * * * *"),
            async cluster =>
            {
                now = await AfterMidnightAsync(cluster);
                await cluster.Agents.SendAsync(new AgentId("almanac", "a-1"), new Plan("cron", "own", Cron: "*/30 * * * *"), CancellationToken);
                await SchedulesAsync(Almanac(cluster, "a-1"), schedules => schedules.Length == 2);
            }));
        var own = $"own next {Format(now.AddMinutes(29))} previous - cron */30 * * * * zone -";

        // A release that declares it makes it the class's again, as it is.
        await using (var declaring = await StartAsync(options => options.AddSchedule("almanac", "census", "0 * * * *"), recover: journals))
        {
            Assert.Equal(
                [$"census next {Format(now.AddMinutes(59))} previous - cron 0 * * * * zone - declared", own],
                await Almanac(declaring, "a-1").GetSchedulesAsync());
        }

        // One that no longer declares it removes it, since no event caused it, and keeps the almanac's own.
        await using var release = await StartAsync(recover: journals);
        Assert.Equal([own], await Almanac(release, "a-1").GetSchedulesAsync());
    }

    [Fact]
    public void TheSchedulesThatAnAgentTypeDeclaresAreChecked()
    {
        var options = new OagentsOptions();
#pragma warning disable OAG0010, OAG0027 // The runtime's own checks of the names that the analyzers check at compile time.
        Assert.StartsWith("Schedule name 'bad\nname' isn't one", Assert.Throws<ArgumentException>(() => options.AddSchedule("almanac", "bad\nname", "@daily")).Message, StringComparison.Ordinal);
        Assert.StartsWith("'Almanac' isn't an agent type", Assert.Throws<ArgumentException>(() => options.AddSchedule("Almanac", "daily", "@daily")).Message, StringComparison.Ordinal);
#pragma warning restore OAG0010, OAG0027
        Assert.StartsWith("Cron expression '0 9 * * FUNDAY' isn't valid", Assert.Throws<ArgumentException>(() => options.AddSchedule("almanac", "typo", "0 9 * * FUNDAY")).Message, StringComparison.Ordinal);
        Assert.StartsWith("Cron expression '0 0 30 2 *' never occurs.", Assert.Throws<ArgumentException>(() => options.AddSchedule("almanac", "never", "0 0 30 2 *")).Message, StringComparison.Ordinal);
        Assert.StartsWith(
            "Cron expression '0 0 31 H *' never occurs for some agents: H stands for values of each agent's own",
            Assert.Throws<ArgumentException>(() => options.AddSchedule("almanac", "late", "0 0 31 H *")).Message,
            StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => options.AddSchedule("almanac", "daily", "@daily", " "));
        Assert.Empty(options.Schedules);

        // Declared again alike, a schedule is declared once; otherwise, the runtime refuses it as it starts.
        options.AddSchedule("almanac", "daily", "@daily").AddSchedule("almanac", "daily", "@daily");
        Assert.Equal([new ScheduleDeclaration("almanac", "daily", "@daily", null)], new ScheduleDeclarationMap(options.Schedules).Of("almanac"));
        options.AddSchedule("almanac", "daily", "@daily", "Europe/Amsterdam");
        Assert.Equal(
            "Agent type 'almanac' declares schedule 'daily' as '@daily' in UTC, and as '@daily' in Europe/Amsterdam: a name of an agent type's has one schedule.",
            Assert.Throws<InvalidOperationException>(() => new ScheduleDeclarationMap(options.Schedules)).Message);
    }

    [Fact]
    public async Task ASiloThatDoesntKnowTheTimeZoneOfADeclaredScheduleDoesntStart()
    {
        var refused = await Assert.ThrowsAnyAsync<Exception>(() => StartAsync(options => options.AddSchedule("almanac", "mars", "0 9 * * *", "Mars/Olympus_Mons")));
        Assert.Contains(
            "Agent type 'almanac' declares schedule 'mars' in a time zone that this silo doesn't know, so its agents couldn't work out its occurrences: Time zone 'Mars/Olympus_Mons' isn't one that this process knows",
            refused.ToString(),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAgentWhoseClassDoesntHandleTheOccurrencesOfItsDeclaredSchedulesDoesntActivate()
    {
        await using var cluster = await StartAsync(options => options.AddSchedule("unplanned", "digest", "@daily"));
        var refused = await Assert.ThrowsAnyAsync<Exception>(() => cluster.Client.GetGrain<IUnplannedProbe>("u-1").GetNotesAsync());
        Assert.Contains(
            "Agent 'unplanned/u-1' can't have the schedules that its class declares: its class doesn't handle their occurrences' event, 'io.oagents.schedule.triggered.v1'. Implement IHandle<ScheduleTriggered>.",
            refused.ToString(),
            StringComparison.Ordinal);
    }

    private static Task<AgentCluster> StartAsync(Action<OagentsOptions>? oagents = null, JournalSet? recover = null) =>
        AgentCluster.StartAsync(
            CancellationToken,
            oagents: oagents,
            test: builder =>
            {
                builder.UseFakeTime();
                if (recover is not null)
                {
                    builder.RecoverJournals(recover);
                }
            });

    // Runs a release's cluster, and copies its journals once it stops.
    private static async Task<JournalSet> RunAsync(Action<OagentsOptions>? oagents, Func<AgentCluster, Task> run)
    {
        var cluster = await StartAsync(oagents);
        try
        {
            await run(cluster);
            await cluster.SettleAsync(CancellationToken);
        }
        finally
        {
            await cluster.DisposeAsync();
        }

        return await cluster.Journals.CopyAsync(CancellationToken);
    }

    // Moves the clock on to a minute after the next midnight, UTC, before any agent activates: far from a newsletter's digest,
    // and on a schedule's every-so-many minutes.
    private static async Task<DateTimeOffset> AfterMidnightAsync(AgentCluster cluster)
    {
        var now = cluster.Test.Time.GetUtcNow();
        var after = new DateTimeOffset(now.UtcDateTime.Date.AddDays(1), TimeSpan.Zero).AddMinutes(1);
        await cluster.Test.AdvanceTimeAsync(after - now, CancellationToken);
        return after;
    }

    // The JSON journals without the marks of the schedules that classes declare, as a release without declared schedules
    // rewrites them.
    private static JournalSet Unmarked(JournalSet journals)
    {
        Assert.Contains(journals.Journals, journal => Encoding.UTF8.GetString(journal.Content.Span).Contains(",\"Declared\":true", StringComparison.Ordinal));
        return new JournalSet(journals.Format, journals.Time, journals.Journals.Select(journal => journal with
        {
            Content = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(journal.Content.Span).Replace(",\"Declared\":true", string.Empty, StringComparison.Ordinal)),
        }));
    }

    private static IScheduleKeeperProbe Newsletter(AgentCluster cluster, string key) =>
        cluster.Client.GetGrain<IScheduleKeeperProbe>(cluster.Resolver.GetGrainId(new AgentId("newsletter", key)));

    private static IScheduleKeeperProbe Almanac(AgentCluster cluster, string key) =>
        cluster.Client.GetGrain<IScheduleKeeperProbe>(cluster.Resolver.GetGrainId(new AgentId("almanac", key)));

    private static async Task<string[]> SchedulesAsync(IScheduleKeeperProbe probe, Func<string[], bool> done)
    {
        var schedules = await Eventually.ReadAsync(() => probe.GetSchedulesAsync(), done, Wait, CancellationToken);
        Assert.True(done(schedules), $"The agent has [{string.Join(", ", schedules)}].");
        return schedules;
    }

    private static async Task<string[]> TriggeredAsync(IScheduleKeeperProbe probe, int count)
    {
        var triggered = await Eventually.ReadAsync(() => probe.GetTriggeredAsync(), triggered => triggered.Length >= count, Wait, CancellationToken);
        Assert.True(triggered.Length == count, $"The agent handled [{string.Join(", ", triggered)}].");
        return triggered;
    }

    private static string Format(DateTimeOffset? time) => PlannerAgent.Format(time);
}
