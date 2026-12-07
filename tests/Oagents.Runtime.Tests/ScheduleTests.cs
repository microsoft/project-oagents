using Oagents.Runtime.Tests.Agents;
using Oagents.Runtime.Tests.Hosting;
using Oagents.Testing;

namespace Oagents.Runtime.Tests;

/// <summary>
/// Agents' schedules, on the test cluster's fake clock: one-shot and cron schedules trigger at their times and never before,
/// in their time zones, survive their agents' silos crashing, and stop once cancelled, even an occurrence that's due already.
/// </summary>
public sealed class ScheduleTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AOneShotScheduleTriggersOnceAtItsTimeAndNotBefore()
    {
        await using var cluster = await StartAsync();
        var probe = Planner(cluster, "once");
        var at = cluster.Test.Time.GetUtcNow().AddHours(1);
        var plan = AgentEvent.Create("plan-1", ScheduleTypes.Planned, "https://planning.contoso.com", new Plan("once", "deadline", at), TestJsonContext.Default.Plan) with
        {
            CorrelationId = "c-1",
            TenantId = "contoso",
            SessionId = "s-1",
            Actor = "ana",
        };
        await cluster.Agents.SendAsync(new AgentId("planner", "once"), plan, CancellationToken);
        Assert.Equal([$"deadline next {Format(at)} previous - cron - zone -"], await SchedulesAsync(probe, schedules => schedules.Length == 1));

        await cluster.Test.AdvanceTimeAsync(TimeSpan.FromMinutes(59), CancellationToken);
        await cluster.SettleAsync(CancellationToken);
        Assert.Empty(await probe.GetTriggeredAsync());

        // It triggers once, caused by the plan, in its tenant, session and correlation, and is done.
        await cluster.Test.AdvanceTimeAsync(TimeSpan.FromMinutes(2), CancellationToken);
        Assert.Equal([$"deadline {Format(at)} after - attempt 1"], await TriggeredAsync(probe, 1));
        Assert.Equal(
            ["deadline from oagents://test/planner/once cause plan-1 correlation c-1 tenant contoso session s-1 actor ana schema True"],
            await probe.GetEnvelopesAsync());
        Assert.Empty(await SchedulesAsync(probe, schedules => schedules.Length == 0));
        Assert.Equal(0, await probe.GetPendingWakeUpsAsync());

        await cluster.Test.AdvanceTimeAsync(TimeSpan.FromHours(2), CancellationToken);
        await cluster.SettleAsync(CancellationToken);
        Assert.Single(await probe.GetTriggeredAsync());
    }

    [Fact]
    public async Task ACronScheduleTriggersAtEachOccurrenceAndSaysWhenItLastDid()
    {
        await using var cluster = await StartAsync();
        var probe = Planner(cluster, "cron");
        var first = NextTenMinutes(cluster.Test.Time.GetUtcNow());
        await PlanAsync(cluster, "cron", new Plan("cron", "every-ten", Cron: "*/10 * * * *"));
        Assert.Equal([$"every-ten next {Format(first)} previous - cron */10 * * * * zone -"], await SchedulesAsync(probe, schedules => schedules.Length == 1));

        for (var occurrence = 0; occurrence < 3; occurrence++)
        {
            await cluster.Test.AdvanceTimeAsync(first.AddMinutes(10 * occurrence) - cluster.Test.Time.GetUtcNow() + TimeSpan.FromSeconds(1), CancellationToken);
            await TriggeredAsync(probe, occurrence + 1);
        }

        Assert.Equal(
            [
                $"every-ten {Format(first)} after - attempt 1",
                $"every-ten {Format(first.AddMinutes(10))} after {Format(first)} attempt 1",
                $"every-ten {Format(first.AddMinutes(20))} after {Format(first.AddMinutes(10))} attempt 1",
            ],
            await probe.GetTriggeredAsync());
        Assert.Equal(
            [$"every-ten next {Format(first.AddMinutes(30))} previous {Format(first.AddMinutes(20))} cron */10 * * * * zone -"],
            await probe.GetSchedulesAsync());
        Assert.Equal(1, await probe.GetPendingWakeUpsAsync());
    }

    [Fact]
    public async Task AScheduleInATimeZoneKeepsItsLocalTimeAcrossTheZonesNextTransition()
    {
        await using var cluster = await StartAsync();
        var probe = Planner(cluster, "zoned");
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Amsterdam");

        // Two days before the zone's next transition, whichever way it goes, at 02:30 local time every day: the night of the
        // transition skips that time, which then occurs as the gap ends, or repeats it, which occurs once.
        var transition = NextTransition(zone, cluster.Test.Time.GetUtcNow());
        await cluster.Test.AdvanceTimeAsync(transition.AddDays(-2) - cluster.Test.Time.GetUtcNow(), CancellationToken);
        await PlanAsync(cluster, "zoned", new Plan("cron", "nightly", Cron: "30 2 * * *", TimeZone: "Europe/Amsterdam"));
        await SchedulesAsync(probe, schedules => schedules.Length == 1);

        var expected = new List<string>();
        var schedule = CronSchedule.Parse("30 2 * * *", "Europe/Amsterdam", new AgentId("planner", "zoned"), "nightly");
        DateTimeOffset? previous = null;
        for (var occurrence = schedule.NextAfter(cluster.Test.Time.GetUtcNow())!.Value; occurrence < transition.AddDays(2); occurrence = schedule.NextAfter(occurrence)!.Value)
        {
            await cluster.Test.AdvanceTimeAsync(occurrence - cluster.Test.Time.GetUtcNow() + TimeSpan.FromSeconds(1), CancellationToken);
            expected.Add($"nightly {Format(occurrence)} after {Format(previous)} attempt 1");
            await TriggeredAsync(probe, expected.Count);
            previous = occurrence;
        }

        Assert.Equal(expected, await probe.GetTriggeredAsync());
        Assert.InRange(expected.Count, 3, 5);

        // The transition's night: the gap's end, an hour later than usual by UTC, or the first 02:30, an hour earlier.
        var night = Assert.Single(expected, triggered => TimeZoneInfo.ConvertTime(DateTimeOffset.Parse(triggered.Split(' ')[1], System.Globalization.CultureInfo.InvariantCulture), zone).Date == TimeZoneInfo.ConvertTime(transition, zone).Date);
        var local = TimeZoneInfo.ConvertTime(DateTimeOffset.Parse(night.Split(' ')[1], System.Globalization.CultureInfo.InvariantCulture), zone);
        Assert.Equal(zone.GetUtcOffset(transition) > zone.GetUtcOffset(transition.AddHours(-1)) ? (3, 0) : (2, 30), (local.Hour, local.Minute));
    }

    [Fact]
    public async Task ACancelledScheduleStops()
    {
        await using var cluster = await StartAsync();
        var probe = Planner(cluster, "cancel");
        var first = NextTenMinutes(cluster.Test.Time.GetUtcNow());
        await PlanAsync(cluster, "cancel", new Plan("cron", "every-ten", Cron: "*/10 * * * *"));
        await SchedulesAsync(probe, schedules => schedules.Length == 1);
        await cluster.Test.AdvanceTimeAsync(first - cluster.Test.Time.GetUtcNow() + TimeSpan.FromSeconds(1), CancellationToken);
        await TriggeredAsync(probe, 1);

        await PlanAsync(cluster, "cancel", new Plan("cancel", "every-ten"));
        await PlanAsync(cluster, "cancel", new Plan("cancel", "every-ten"));
        Assert.Equal(["cancelled every-ten: True", "cancelled every-ten: False"], await Eventually.ReadAsync(() => probe.GetNotesAsync(), notes => notes.Length == 2, Wait, CancellationToken));
        Assert.Empty(await probe.GetSchedulesAsync());

        await cluster.Test.AdvanceTimeAsync(TimeSpan.FromMinutes(30), CancellationToken);
        await cluster.SettleAsync(CancellationToken);
        Assert.Single(await probe.GetTriggeredAsync());
        Assert.Equal(0, await probe.GetPendingWakeUpsAsync());
    }

    [Fact]
    public async Task ASchedulePutOffNeedsNoWakeUpOfItsOwnAndOneBroughtForwardTriggersAtItsNewTime()
    {
        await using var cluster = await StartAsync();
        var probe = Planner(cluster, "moved");
        var now = cluster.Test.Time.GetUtcNow();
        await PlanAsync(cluster, "moved", new Plan("once", "deadline", now.AddHours(1)));
        await SchedulesAsync(probe, schedules => schedules.Length == 1);

        // Put off: the wake-up for the first time stands, and moves on to the second when it comes.
        await PlanAsync(cluster, "moved", new Plan("once", "deadline", now.AddHours(2)));
        await SchedulesAsync(probe, schedules => schedules.SequenceEqual([$"deadline next {Format(now.AddHours(2))} previous - cron - zone -"]));
        Assert.Equal(1, await probe.GetPendingWakeUpsAsync());
        await cluster.Test.AdvanceTimeAsync(TimeSpan.FromMinutes(61), CancellationToken);
        await cluster.SettleAsync(CancellationToken);
        Assert.Empty(await probe.GetTriggeredAsync());
        Assert.Equal(1, await probe.GetPendingWakeUpsAsync());

        // Brought forward, before the wake-up that's due: one more wake-up, which it triggers at.
        await PlanAsync(cluster, "moved", new Plan("once", "deadline", now.AddMinutes(70)));
        await SchedulesAsync(probe, schedules => schedules.SequenceEqual([$"deadline next {Format(now.AddMinutes(70))} previous - cron - zone -"]));
        Assert.Equal(2, await probe.GetPendingWakeUpsAsync());
        await cluster.Test.AdvanceTimeAsync(TimeSpan.FromMinutes(10), CancellationToken);
        Assert.Equal([$"deadline {Format(now.AddMinutes(70))} after - attempt 1"], await TriggeredAsync(probe, 1));

        // The wake-up left behind wakes the agent for nothing.
        await cluster.Test.AdvanceTimeAsync(TimeSpan.FromHours(1), CancellationToken);
        await cluster.SettleAsync(CancellationToken);
        Assert.Single(await probe.GetTriggeredAsync());
        Assert.Equal(0, await probe.GetPendingWakeUpsAsync());
    }

    [Fact]
    public async Task AnOccurrenceThatTriggeredIsDiscardedIfItsScheduleIsCancelledBeforeTheAgentHandlesIt()
    {
        await using var cluster = await StartAsync();
        using var metrics = new MetricRecorder(cluster.Test);
        var probe = Planner(cluster, "race");
        var start = cluster.Test.Time.GetUtcNow();
        await PlanAsync(cluster, "race", new Plan("once", "deadline", start.AddMinutes(1)));
        await PlanAsync(cluster, "race", new Plan("once", "moved", start.AddMinutes(1)));
        await SchedulesAsync(probe, schedules => schedules.Length == 2);

        // While the planner's turn is held, both come due, and the cancel of one and the other's new time arrive: their wake-up
        // triggers both, then those commit, before the planner handles the occurrences.
        await PlanAsync(cluster, "race", new Plan("jam", "race"));
        await cluster.Hooks.HoldingOf("race").Task.WaitAsync(Wait, CancellationToken);
        await PlanAsync(cluster, "race", new Plan("cancel", "deadline"));
        await PlanAsync(cluster, "race", new Plan("once", "moved", start.AddHours(2)));
        await cluster.Test.AdvanceTimeAsync(TimeSpan.FromMinutes(2), CancellationToken);
        cluster.Hooks.HoldOf("race").TrySetResult();

        Assert.Equal(["cancelled deadline: True"], await Eventually.ReadAsync(() => probe.GetNotesAsync(), notes => notes.Length == 1, Wait, CancellationToken));
        await Eventually.ReadAsync(() => Task.FromResult(metrics.Of(Occurrences, ("oagents.outcome", "discarded"))), discarded => discarded.Length == 2, Wait, CancellationToken);
        await cluster.SettleAsync(CancellationToken);
        Assert.Empty(await probe.GetTriggeredAsync());
        Assert.Equal(2, metrics.Of(Occurrences, ("oagents.agent.type", "planner"), ("oagents.outcome", "triggered")).Length);
        Assert.Equal(2, metrics.Of(Occurrences, ("oagents.agent.type", "planner"), ("oagents.outcome", "discarded")).Length);

        // The one set again triggers at its new time.
        await cluster.Test.AdvanceTimeAsync(TimeSpan.FromHours(2), CancellationToken);
        Assert.Equal([$"moved {Format(start.AddHours(2))} after - attempt 1"], await TriggeredAsync(probe, 1));
    }

    [Fact]
    public async Task OccurrencesThatWereDueWhileTheAgentCouldntRunTriggerOnceForTheLatest()
    {
        await using var cluster = await StartAsync();
        var probe = Planner(cluster, "missed");
        var start = cluster.Test.Time.GetUtcNow();
        await PlanAsync(cluster, "missed", new Plan("cron", "hourly", Cron: "0 * * * *"));
        await SchedulesAsync(probe, schedules => schedules.Length == 1);

        // Five hours and a half at once: the five occurrences that came due trigger once, for the latest.
        await cluster.Test.AdvanceTimeAsync(TimeSpan.FromHours(5.5), CancellationToken);
        var latest = Hour(start.AddHours(5.5));
        Assert.Equal([$"hourly {Format(latest)} after - attempt 1"], await TriggeredAsync(probe, 1));
        Assert.Equal([$"hourly next {Format(latest.AddHours(1))} previous {Format(latest)} cron 0 * * * * zone -"], await probe.GetSchedulesAsync());

        await cluster.Test.AdvanceTimeAsync(TimeSpan.FromHours(1), CancellationToken);
        Assert.Equal($"hourly {Format(latest.AddHours(1))} after {Format(latest)} attempt 1", (await TriggeredAsync(probe, 2))[1]);
    }

    [Fact]
    public async Task SchedulesSurviveTheSiloOfTheirAgentCrashing()
    {
        await using var cluster = await StartAsync(silos: 2);
        var probe = Planner(cluster, "crash");
        var first = NextTenMinutes(cluster.Test.Time.GetUtcNow());
        await PlanAsync(cluster, "crash", new Plan("cron", "every-ten", Cron: "*/10 * * * *"));
        await PlanAsync(cluster, "crash", new Plan("once", "deadline", first.AddMinutes(15)));
        await SchedulesAsync(probe, schedules => schedules.Length == 2);

        await cluster.Test.KillSiloHostingAsync(new AgentId("planner", "crash"), CancellationToken);

        // The other silo takes over the wake-up, which activates the planner there, once for each occurrence.
        string[] expected =
        [
            $"every-ten {Format(first)} after - attempt 1",
            $"every-ten {Format(first.AddMinutes(10))} after {Format(first)} attempt 1",
            $"deadline {Format(first.AddMinutes(15))} after - attempt 1",
            $"every-ten {Format(first.AddMinutes(20))} after {Format(first.AddMinutes(10))} attempt 1",
        ];
        var times = new[] { first, first.AddMinutes(10), first.AddMinutes(15), first.AddMinutes(20) };
        for (var occurrence = 0; occurrence < times.Length; occurrence++)
        {
            await cluster.Test.AdvanceTimeAsync(times[occurrence] - cluster.Test.Time.GetUtcNow() + TimeSpan.FromSeconds(1), CancellationToken);
            await Eventually.ReadAsync(() => probe.GetTriggeredAsync(), triggered => triggered.Length == occurrence + 1, TimeSpan.FromSeconds(60), CancellationToken);
        }

        await cluster.SettleAsync(CancellationToken);
        Assert.Equal(expected, await probe.GetTriggeredAsync());
    }

    [Fact]
    public async Task AnAgentsSchedulesShareOneWakeUpAndTriggerInBatches()
    {
        await using var cluster = await StartAsync();
        var probe = Planner(cluster, "many");
        var at = cluster.Test.Time.GetUtcNow().AddHours(1);
        await PlanAsync(cluster, "many", new Plan("many", "batch", at, Count: 150));
        Assert.Equal(150, (await SchedulesAsync(probe, schedules => schedules.Length == 150)).Length);
        Assert.Equal(1, await probe.GetPendingWakeUpsAsync());

        // A hundred in the first journal write, and the rest in the next: each schedule that triggers is journaled with when.
        await cluster.Test.AdvanceTimeAsync(TimeSpan.FromMinutes(61), CancellationToken);
        var triggered = await TriggeredAsync(probe, 150);
        Assert.Equal(Enumerable.Range(0, 150).Select(number => $"batch-{number:D3} {Format(at)} after - attempt 1"), triggered.Order(StringComparer.Ordinal));
        Assert.Equal(
            [100, 50],
            cluster.Journals.Of(new AgentId("planner", "many")).Writes
                .Select(write => System.Text.RegularExpressions.Regex.Count(write, "\"Previous\""))
                .Where(count => count > 0));
        Assert.Empty(await SchedulesAsync(probe, schedules => schedules.Length == 0));
        Assert.Equal(0, await probe.GetPendingWakeUpsAsync());
    }

    [Fact]
    public async Task AHandlerSeesTheSchedulesItStagedAndOnlyThoseOfAHandlerThatThrewAreLost()
    {
        await using var cluster = await StartAsync();
        var probe = Planner(cluster, "staged");
        var at = cluster.Test.Time.GetUtcNow().AddHours(1);
        await PlanAsync(cluster, "staged", new Plan("once", "doomed", at));
        await SchedulesAsync(probe, schedules => schedules.Length == 1);

        // The handler that sets one and cancels another sees both changes, before they're committed.
        await PlanAsync(cluster, "staged", new Plan("read", "kept", at));
        Assert.Equal(["read kept (1), kept True"], await Eventually.ReadAsync(() => probe.GetNotesAsync(), notes => notes.Length == 1, Wait, CancellationToken));
        Assert.Equal([$"kept next {Format(at)} previous - cron - zone -"], await SchedulesAsync(probe, schedules => schedules.Length == 1 && schedules[0].StartsWith("kept", StringComparison.Ordinal)));

        // One whose handler throws stages nothing: whether it changed the agent's state before, which restarts the agent to
        // discard the change, or not.
        await PlanAsync(cluster, "staged", new Plan("throw", "lost", at));
        await PlanAsync(cluster, "staged", new Plan("change-and-throw", "also-lost", at));
        await cluster.SettleAsync(CancellationToken);
        Assert.Equal([$"kept next {Format(at)} previous - cron - zone -"], await probe.GetSchedulesAsync());
        Assert.Equal(["read kept (1), kept True"], await probe.GetNotesAsync());
        Assert.Equal(1, await probe.GetPendingWakeUpsAsync());
    }

    [Fact]
    public async Task AnOccurrenceWhoseHandlerThrewIsRetriedUnlessItsScheduleIsCancelledMeanwhile()
    {
        await using var cluster = await StartAsync();
        var probe = Planner(cluster, "retried");
        cluster.Hooks.FailingSchedules["sturdy"] = 1;
        cluster.Hooks.FailingSchedules["flaky"] = 1;
        var at = cluster.Test.Time.GetUtcNow().AddMinutes(1);
        await PlanAsync(cluster, "retried", new Plan("once", "sturdy", at));
        await PlanAsync(cluster, "retried", new Plan("once", "flaky", at));
        await SchedulesAsync(probe, schedules => schedules.Length == 2);

        // Both fail at first; then the flaky one's schedule is cancelled, so its retry is discarded.
        await cluster.Test.AdvanceTimeAsync(TimeSpan.FromMinutes(2), CancellationToken);
        await Eventually.ReadAsync(() => Task.FromResult(cluster.Hooks.FailingSchedules.Values.Sum()), failures => failures == 0, Wait, CancellationToken);
        await cluster.SettleAsync(CancellationToken);
        await PlanAsync(cluster, "retried", new Plan("cancel", "flaky"));
        Assert.Equal(["cancelled flaky: True"], await Eventually.ReadAsync(() => probe.GetNotesAsync(), notes => notes.Length == 1, Wait, CancellationToken));

        await cluster.Test.AdvanceTimeAsync(TimeSpan.FromMinutes(1), CancellationToken);
        Assert.Equal([$"sturdy {Format(at)} after - attempt 2"], await TriggeredAsync(probe, 1));
        await cluster.SettleAsync(CancellationToken);
        Assert.Single(await probe.GetTriggeredAsync());
        Assert.Empty(await probe.GetSchedulesAsync());
    }

    [Fact]
    public async Task AnOccurrenceWhoseHandlerFailedAfterChangingStateIsRetriedAfterTheAgentRestarts()
    {
        await using var cluster = await StartAsync();
        var probe = Planner(cluster, "restarted");
        cluster.Hooks.FailingSchedulesAfterChanges["restarted"] = true;
        var at = cluster.Test.Time.GetUtcNow().AddMinutes(1);
        await PlanAsync(cluster, "restarted", new Plan("once", "restarted", at));
        await SchedulesAsync(probe, schedules => schedules.Length == 1);

        // Its handler changes the planner's state, then throws: the planner restarts, which discards the change, and the
        // occurrence runs again once the inbox's retry is due, to be retried as the planner's retry policy says.
        await cluster.Test.AdvanceTimeAsync(TimeSpan.FromMinutes(2), CancellationToken);
        await Eventually.ReadAsync(() => Task.FromResult(cluster.Hooks.FailingSchedulesAfterChanges.Count), failures => failures == 0, Wait, CancellationToken);
        await cluster.SettleAsync(CancellationToken);
        for (var advance = 0; advance < 3 && (await probe.GetTriggeredAsync()).Length == 0; advance++)
        {
            await cluster.Test.AdvanceTimeAsync(TimeSpan.FromMinutes(1), CancellationToken);
            await cluster.SettleAsync(CancellationToken);
        }

        Assert.Equal([$"restarted {Format(at)} after - attempt 2"], await TriggeredAsync(probe, 1));
        Assert.Empty(await probe.GetSchedulesAsync());
    }

    [Fact]
    public async Task AOneShotScheduleWhoseOccurrenceIsDeadLetteredIsDoneACronScheduleGoesOnAndARedriveIsHandled()
    {
        await using var cluster = await StartAsync();
        var planner = new AgentId("planner", "doomed");
        var probe = Planner(cluster, "doomed");
        cluster.Hooks.FailingSchedules["doomed"] = -1;
        cluster.Hooks.FailingSchedules["doomed-daily"] = -1;
        var at = cluster.Test.Time.GetUtcNow().AddMinutes(1);
        var (first, daily) = Daily(at);
        await PlanAsync(cluster, "doomed", new Plan("once", "doomed", at));
        await PlanAsync(cluster, "doomed", new Plan("cron", "doomed-daily", Cron: daily));
        await SchedulesAsync(probe, schedules => schedules.Length == 2);

        // Their occurrences are dead-lettered: the one-shot schedule is done, and the cron schedule goes on.
        await cluster.Test.AdvanceTimeAsync(TimeSpan.FromMinutes(2), CancellationToken);
        var letters = await Eventually.ReadAsync(() => cluster.Test.DeadLetters.GetAsync(planner, CancellationToken).AsTask(), letters => letters.Count == 2, Wait, CancellationToken);
        Assert.All(letters, letter => Assert.Equal(ScheduleTriggered.TypeName, letter.Event?.Type));
        Assert.Equal(
            [$"doomed-daily next {Format(first.AddDays(1))} previous {Format(first)} cron {daily} zone -"],
            await SchedulesAsync(probe, schedules => schedules.Length == 1));

        // A redrive is handled whatever became of the schedule.
        cluster.Hooks.FailingSchedules.Clear();
        foreach (var letter in letters)
        {
            Assert.True(await cluster.Test.DeadLetters.RedriveAsync(planner, letter.Id, CancellationToken));
        }

        Assert.Equal(
            [$"doomed {Format(at)} after - attempt 1", $"doomed-daily {Format(first)} after - attempt 1"],
            (await TriggeredAsync(probe, 2)).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task OccurrencesThatTheInboxDeadLettersAreDealtWithAsTheirAgentActivates()
    {
        await using var cluster = await StartAsync(silos: 3);
        var planner = new AgentId("planner", "stuck");
        var probe = Planner(cluster, "stuck");
        cluster.Hooks.HangingSchedules["stuck"] = 0;
        cluster.Hooks.HangingSchedules["stuck-daily"] = 0;
        var at = cluster.Test.Time.GetUtcNow().AddMinutes(1);
        var (first, daily) = Daily(at);
        await PlanAsync(cluster, "stuck", new Plan("once", "stuck", at));
        await PlanAsync(cluster, "stuck", new Plan("cron", "stuck-daily", Cron: daily));
        await SchedulesAsync(probe, schedules => schedules.Length == 2);
        var stuckDaily = $"stuck-daily next {Format(first.AddDays(1))} previous {Format(first)} cron {daily} zone -";

        // An occurrence's handler never returns, and the planner's silo goes down with it: as the planner recovers on another,
        // its inbox charges an attempt to each occurrence, which starts the six hours that it retries them for.
        await cluster.Test.AdvanceTimeAsync(TimeSpan.FromMinutes(2), CancellationToken);
        await HangsAsync(cluster, 1);
        await cluster.Test.KillSiloHostingAsync(planner, CancellationToken);
        Assert.Equal([$"stuck next - previous {Format(at)} cron - zone -", stuckDaily], await RecoveredAsync(probe.GetSchedulesAsync));

        // Their attempts once those are over go the same way.
        await cluster.Test.AdvanceTimeAsync(TimeSpan.FromHours(7), CancellationToken);
        await HangsAsync(cluster, 2);
        await cluster.Test.KillSiloHostingAsync(planner, CancellationToken);

        // So the inbox dead-letters them as the planner recovers on the last silo: the one-shot schedule is done, as if the
        // planner had dead-lettered its occurrence, and the cron schedule goes on.
        cluster.Hooks.HangingSchedules.Clear();
        Assert.Equal([stuckDaily], await RecoveredAsync(probe.GetSchedulesAsync));
        var letters = await RecoveredAsync(() => cluster.Test.DeadLetters.GetAsync(planner, CancellationToken).AsTask());
        Assert.Equal(2, letters.Count);
        Assert.All(
            letters,
            letter => Assert.Equal(
                (ScheduleTriggered.TypeName, "The activation stopped without recording the outcome of an attempt."),
                (letter.Event?.Type, letter.Reason)));
        Assert.Equal(1, await probe.GetPendingWakeUpsAsync());

        await cluster.Test.AdvanceTimeAsync(first.AddDays(1) - cluster.Test.Time.GetUtcNow() + TimeSpan.FromMinutes(1), CancellationToken);
        Assert.Equal([$"stuck-daily {Format(first.AddDays(1))} after {Format(first)} attempt 1"], await TriggeredAsync(probe, 1));
    }

    [Fact]
    public async Task AnOccurrencesHandlerCanSetItsScheduleAgain()
    {
        await using var cluster = await StartAsync();
        var probe = Planner(cluster, "again");
        var start = cluster.Test.Time.GetUtcNow();
        await PlanAsync(cluster, "again", new Plan("once", "again", start.AddMinutes(1)));
        await SchedulesAsync(probe, schedules => schedules.Length == 1);

        for (var occurrence = 1; occurrence <= 3; occurrence++)
        {
            await cluster.Test.AdvanceTimeAsync(TimeSpan.FromMinutes(occurrence == 1 ? 1 : 10), CancellationToken);
            await TriggeredAsync(probe, occurrence);
        }

        Assert.Equal(
            [
                $"again {Format(start.AddMinutes(1))} after - attempt 1",
                $"again {Format(start.AddMinutes(11))} after - attempt 1",
                $"again {Format(start.AddMinutes(21))} after - attempt 1",
            ],
            await probe.GetTriggeredAsync());
        Assert.Empty(await SchedulesAsync(probe, schedules => schedules.Length == 0));
    }

    [Fact]
    public async Task ARequestThatInterleavesWithAHandlerSeesTheSchedulesAsTheHandledEventsLeftThem()
    {
        await using var cluster = await StartAsync();
        var planner = new AgentId("planner", "peek");
        var at = cluster.Test.Time.GetUtcNow().AddHours(1);
        await PlanAsync(cluster, "peek", new Plan("once", "committed", at));
        await SchedulesAsync(Planner(cluster, "peek"), schedules => schedules.Length == 1);

        // The handler that holds the agent's turn staged a schedule, which the request doesn't see until the turn commits.
        await PlanAsync(cluster, "peek", new Plan("set-and-jam", "staged", at));
        await cluster.Hooks.HoldingOf("staged").Task.WaitAsync(Wait, CancellationToken);
        Assert.Equal(["committed"], await cluster.Agents.AskAsync<PeekPlans, string[]>(planner, new PeekPlans(), CancellationToken));

        cluster.Hooks.HoldOf("staged").TrySetResult();
        Assert.Equal(
            ["committed", "staged"],
            await Eventually.ReadAsync(() => cluster.Agents.AskAsync<PeekPlans, string[]>(planner, new PeekPlans(), CancellationToken).AsTask(), names => names.Length == 2, Wait, CancellationToken));
    }

    [Fact]
    public async Task ACronScheduleSetAgainWithItsExpressionGoesOnAndAnotherExpressionReplacesIt()
    {
        await using var cluster = await StartAsync();
        var probe = Planner(cluster, "again-cron");
        var first = NextTenMinutes(cluster.Test.Time.GetUtcNow());
        await PlanAsync(cluster, "again-cron", new Plan("cron", "every-ten", Cron: "*/10 * * * *"));
        await SchedulesAsync(probe, schedules => schedules.Length == 1);
        await cluster.Test.AdvanceTimeAsync(first - cluster.Test.Time.GetUtcNow() + TimeSpan.FromSeconds(1), CancellationToken);
        await TriggeredAsync(probe, 1);

        // Set again as it is, it goes on, and its next occurrence follows the one before.
        await PlanAsync(cluster, "again-cron", new Plan("cron", "every-ten", Cron: "*/10 * * * *"));
        await cluster.SettleAsync(CancellationToken);
        Assert.Equal([$"every-ten next {Format(first.AddMinutes(10))} previous {Format(first)} cron */10 * * * * zone -"], await probe.GetSchedulesAsync());
        await cluster.Test.AdvanceTimeAsync(TimeSpan.FromMinutes(10), CancellationToken);
        Assert.Equal($"every-ten {Format(first.AddMinutes(10))} after {Format(first)} attempt 1", (await TriggeredAsync(probe, 2))[1]);

        // In another time zone, it's a schedule of its own, which starts afresh.
        await PlanAsync(cluster, "again-cron", new Plan("cron", "every-ten", Cron: "*/10 * * * *", TimeZone: "Europe/Amsterdam"));
        Assert.Equal(
            [$"every-ten next {Format(first.AddMinutes(20))} previous - cron */10 * * * * zone Europe/Amsterdam"],
            await SchedulesAsync(probe, schedules => schedules.Length == 1 && schedules[0].EndsWith("Europe/Amsterdam", StringComparison.Ordinal)));

        // And so it is with another expression.
        var now = cluster.Test.Time.GetUtcNow();
        var quarter = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, now.Minute / 15 * 15, 0, TimeSpan.Zero).AddMinutes(15);
        await PlanAsync(cluster, "again-cron", new Plan("cron", "every-ten", Cron: "*/15 * * * *", TimeZone: "Europe/Amsterdam"));
        Assert.Equal(
            [$"every-ten next {Format(quarter)} previous - cron */15 * * * * zone Europe/Amsterdam"],
            await SchedulesAsync(probe, schedules => schedules.Length == 1 && schedules[0].Contains("*/15", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task NamesThatACultureWouldEquateAreSchedulesOfTheirOwn()
    {
        await using var cluster = await StartAsync();
        var probe = Planner(cluster, "names");
        var at = cluster.Test.Time.GetUtcNow().AddMinutes(1);
        string[] names = ["jos\u00e9", "jose\u0301", "ab", "a\u00adb"];
        foreach (var name in names)
        {
            await PlanAsync(cluster, "names", new Plan("once", name, at));
        }

        await SchedulesAsync(probe, schedules => schedules.Length == 4);
        await cluster.Test.AdvanceTimeAsync(TimeSpan.FromMinutes(2), CancellationToken);
        Assert.Equal(
            names.Select(name => $"{name} {Format(at)} after - attempt 1").Order(StringComparer.Ordinal),
            (await TriggeredAsync(probe, 4)).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ASchedulesNameExpressionAndTimeZoneAreChecked()
    {
        await using var cluster = await StartAsync();
        var probe = Planner(cluster, "checked");
        await PlanAsync(cluster, "checked", new Plan("once", "bad\nname", cluster.Test.Time.GetUtcNow()));
        await PlanAsync(cluster, "checked", new Plan("once", new string('x', 257), cluster.Test.Time.GetUtcNow()));
        await PlanAsync(cluster, "checked", new Plan("cron", "typo", Cron: "0 9 * * FUNDAY"));
        await PlanAsync(cluster, "checked", new Plan("cron", "mars", Cron: "0 9 * * *", TimeZone: "Mars/Olympus_Mons"));
        await PlanAsync(cluster, "checked", new Plan("cron", "never", Cron: "0 0 30 2 *"));
        await PlanAsync(cluster, "checked", new Plan("half-emoji", "half ", cluster.Test.Time.GetUtcNow()));

        var notes = await Eventually.ReadAsync(() => probe.GetNotesAsync(), notes => notes.Length == 6, Wait, CancellationToken);
        Assert.Contains("a schedule's name has at most 256 characters, none of them control characters, and no surrogate without its pair", notes[0], StringComparison.Ordinal);
        Assert.StartsWith($"Schedule name '{new string('x', 257)}' isn't one", notes[1], StringComparison.Ordinal);
        Assert.StartsWith("Cron expression '0 9 * * FUNDAY' isn't valid", notes[2], StringComparison.Ordinal);
        Assert.StartsWith("Time zone 'Mars/Olympus_Mons' isn't one that this process knows", notes[3], StringComparison.Ordinal);
        Assert.StartsWith("Cron expression '0 0 30 2 *' never occurs.", notes[4], StringComparison.Ordinal);
        Assert.Contains("no surrogate without its pair", notes[5], StringComparison.Ordinal);
        Assert.Empty(await probe.GetSchedulesAsync());
    }

    [Fact]
    public async Task OnlyAnAgentThatHandlesTheOccurrencesCanHaveSchedulesAndOnlyAHandlerSetsThem()
    {
        await using var cluster = await StartAsync();
        await cluster.Agents.SendAsync(new AgentId("unplanned", "u-1"), new Plan("once", "deadline", cluster.Test.Time.GetUtcNow()), CancellationToken);
        Assert.Equal(
            ["Agent 'unplanned/u-1' can't have schedules: its class doesn't handle their occurrences' event, 'io.oagents.schedule.triggered.v1'. Implement IHandle<ScheduleTriggered>."],
            await Eventually.ReadAsync(() => cluster.Client.GetGrain<IUnplannedProbe>("u-1").GetNotesAsync(), notes => notes.Length == 1, Wait, CancellationToken));

        var outside = await Assert.ThrowsAsync<InvalidOperationException>(() => Planner(cluster, "outside").SetOutsideAHandlerAsync());
        Assert.StartsWith("Agent 'planner/outside' isn't handling an event", outside.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HSpreadsTheOccurrencesOfAgentsWithTheSameSchedule()
    {
        await using var cluster = await StartAsync();
        var now = cluster.Test.Time.GetUtcNow();
        string[] keys = ["h-1", "h-2"];
        foreach (var key in keys)
        {
            await PlanAsync(cluster, key, new Plan("cron", "hourly", Cron: "H * * * *"));
        }

        var nexts = new List<string>();
        foreach (var key in keys)
        {
            var next = CronSchedule.Parse("H * * * *", null, new AgentId("planner", key), "hourly").NextAfter(now)!.Value;
            Assert.Equal([$"hourly next {Format(next)} previous - cron H * * * * zone -"], await SchedulesAsync(Planner(cluster, key), schedules => schedules.Length == 1));
            nexts.Add(Format(next));
        }

        Assert.NotEqual(nexts[0], nexts[1]);
    }

    private const string Occurrences = "oagents.schedule.occurrences";

    private static Task<AgentCluster> StartAsync(short silos = 1) =>
        AgentCluster.StartAsync(CancellationToken, silos: silos, test: builder => builder.UseFakeTime());

    private static IPlannerProbe Planner(AgentCluster cluster, string key) => cluster.Client.GetGrain<IPlannerProbe>(key);

    // Reads from an agent whose silo was killed, once it recovers on another: a read fails until the cluster finds the silo gone.
    private static Task<T> RecoveredAsync<T>(Func<Task<T>> read) =>
        Eventually.ReadAsync(read, static _ => true, TimeSpan.FromSeconds(60), CancellationToken);

    // How many times the planner started on an occurrence that its handler never returns from.
    private static Task<int> HangsAsync(AgentCluster cluster, int hangs) =>
        Eventually.ReadAsync(() => Task.FromResult(cluster.Hooks.HangingSchedules.Values.Sum()), started => started == hangs, Wait, CancellationToken);

    private static ValueTask PlanAsync(AgentCluster cluster, string key, Plan plan) =>
        cluster.Agents.SendAsync(new AgentId("planner", key), plan, CancellationToken);

    private static async Task<string[]> SchedulesAsync(IPlannerProbe probe, Func<string[], bool> done)
    {
        var schedules = await Eventually.ReadAsync(() => probe.GetSchedulesAsync(), done, Wait, CancellationToken);
        Assert.True(done(schedules), $"The planner has [{string.Join(", ", schedules)}].");
        return schedules;
    }

    private static async Task<string[]> TriggeredAsync(IPlannerProbe probe, int count)
    {
        var triggered = await Eventually.ReadAsync(() => probe.GetTriggeredAsync(), triggered => triggered.Length >= count, Wait, CancellationToken);
        Assert.True(triggered.Length == count, $"The planner handled [{string.Join(", ", triggered)}].");
        return triggered;
    }

    private static string Format(DateTimeOffset? time) => PlannerAgent.Format(time);

    private static DateTimeOffset NextTenMinutes(DateTimeOffset time) =>
        new DateTimeOffset(time.Year, time.Month, time.Day, time.Hour, time.Minute / 10 * 10, 0, TimeSpan.Zero).AddMinutes(10);

    private static DateTimeOffset Hour(DateTimeOffset time) => new(time.Year, time.Month, time.Day, time.Hour, 0, 0, TimeSpan.Zero);

    // A cron schedule that occurs once a day at a time's minute, in UTC, and that minute.
    private static (DateTimeOffset First, string Cron) Daily(DateTimeOffset time)
    {
        var first = new DateTimeOffset(time.Year, time.Month, time.Day, time.Hour, time.Minute, 0, TimeSpan.Zero);
        return (first, $"{first.Minute} {first.Hour} * * *");
    }

    // The next time a zone's offset from UTC changes, to the minute.
    private static DateTimeOffset NextTransition(TimeZoneInfo zone, DateTimeOffset after)
    {
        var hour = new DateTimeOffset(after.Year, after.Month, after.Day, after.Hour, 0, 0, TimeSpan.Zero).AddHours(1);
        while (zone.GetUtcOffset(hour) == zone.GetUtcOffset(hour.AddHours(-1)))
        {
            hour = hour.AddHours(1);
        }

        return hour;
    }
}
