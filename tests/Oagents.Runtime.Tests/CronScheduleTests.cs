namespace Oagents.Runtime.Tests;

/// <summary>
/// Cron schedules' occurrences, in time zones, across daylight saving time: a local time that it skips occurs once its gap
/// ends, and one that it repeats occurs once, unless the expression is an interval, which occurs in both.
/// </summary>
public sealed class CronScheduleTests
{
    private static readonly AgentId Agent = new("planner", "p-1");

    [Fact]
    public void AnExpressionHasFiveFieldsOrSixWithSecondsOrIsAMacro()
    {
        var friday = At("2026-12-04T09:00:00Z");

        Assert.Equal(At("2026-12-07T09:00:00Z"), Parse("0 9 * * MON-FRI").NextAfter(friday));
        Assert.Equal(At("2026-12-04T09:00:10Z"), Parse("*/10 * * * * *").NextAfter(friday));
        Assert.Equal(At("2026-12-05T00:00:00Z"), Parse("@daily").NextAfter(friday));
        Assert.Equal(At("2026-12-04T10:00:00Z"), Parse("  @hourly ").NextAfter(friday));
    }

    [Theory]
    [InlineData("0 9 * *", "4 field(s)")]
    [InlineData("0 0 9 * * MON 2027", "7 field(s)")]
    [InlineData("61 * * * *", "isn't valid")]
    [InlineData("0 9 * * FUNDAY", "isn't valid")]
    [InlineData("@fortnightly", "isn't valid")]
    public void AnExpressionThatIsntOneIsRefused(string expression, string reason)
    {
        var refused = Assert.Throws<ArgumentException>(() => Parse(expression));

        Assert.Contains(reason, refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ATimeZoneThatTheProcessDoesntKnowIsRefused()
    {
        var refused = Assert.Throws<ArgumentException>(() => CronSchedule.Parse("0 9 * * *", "Mars/Olympus_Mons", Agent, "daily"));

        Assert.Contains("Time zone 'Mars/Olympus_Mons' isn't one that this process knows", refused.Message, StringComparison.Ordinal);
        Assert.Same(TimeZoneInfo.Utc, CronSchedule.ZoneOf(null));
    }

    [Fact]
    public void AnExpressionThatNeverOccursHasNoOccurrence() =>
        Assert.Null(Parse("0 0 30 2 *").NextAfter(At("2026-12-04T09:00:00Z")));

    [Fact]
    public void ALocalTimeThatSpringSkipsOccursOnceItsGapEnds()
    {
        // In Amsterdam, 2027-03-28's clocks go from 02:00 to 03:00, CET to CEST.
        Assert.Equal(
            ["2027-03-27T01:30:00Z", "2027-03-28T01:00:00Z", "2027-03-29T00:30:00Z"],
            Occurrences(Parse("30 2 * * *", "Europe/Amsterdam"), At("2027-03-27T00:00:00Z"), 3));

        // The latest occurrence that's due is the gap's end once it has passed, and the day before's until then, to the instant.
        var daily = Parse("30 2 * * *", "Europe/Amsterdam");
        Assert.Equal(At("2027-03-28T01:00:00Z"), daily.LatestAtOrBefore(At("2027-03-28T01:00:00Z")));
        Assert.Equal(At("2027-03-28T01:00:00Z"), daily.LatestAtOrBefore(At("2027-03-28T05:00:00Z")));
        Assert.Equal(At("2027-03-27T01:30:00Z"), daily.LatestAtOrBefore(At("2027-03-28T00:59:59.5Z")));
        Assert.Equal(At("2027-03-27T01:30:00Z"), daily.LatestAtOrBefore(At("2027-03-28T00:59:59.9999999Z")));

        // An interval goes on, from where the gap ends.
        Assert.Equal(
            ["2027-03-28T00:30:00Z", "2027-03-28T01:00:00Z", "2027-03-28T01:30:00Z"],
            Occurrences(Parse("*/30 * * * *", "Europe/Amsterdam"), At("2027-03-28T00:00:00Z"), 3));
    }

    [Fact]
    public void ALocalTimeThatAutumnRepeatsOccursOnceUnlessItsAnInterval()
    {
        // In Amsterdam, 2026-10-25's clocks go from 03:00 back to 02:00, CEST to CET: 02:30 is local time twice.
        Assert.Equal(
            ["2026-10-24T00:30:00Z", "2026-10-25T00:30:00Z", "2026-10-26T01:30:00Z"],
            Occurrences(Parse("30 2 * * *", "Europe/Amsterdam"), At("2026-10-24T00:00:00Z"), 3));
        Assert.Equal(
            ["2026-10-25T00:00:00Z", "2026-10-25T00:30:00Z", "2026-10-25T01:00:00Z", "2026-10-25T01:30:00Z", "2026-10-25T02:00:00Z"],
            Occurrences(Parse("*/30 2-3 * * *", "Europe/Amsterdam"), At("2026-10-24T23:45:00Z"), 5));
    }

    [Fact]
    public void OtherZonesKeepTheirOwnTransitions()
    {
        // New York springs forward at 02:00 on 2027-03-14, and falls back at 02:00 on 2026-11-01.
        Assert.Equal(At("2027-03-14T07:00:00Z"), Parse("30 2 * * *", "America/New_York").NextAfter(At("2027-03-14T05:00:00Z")));
        Assert.Equal(
            ["2026-11-01T05:30:00Z", "2026-11-02T06:30:00Z"],
            Occurrences(Parse("30 1 * * *", "America/New_York"), At("2026-11-01T04:00:00Z"), 2));

        // Sydney springs forward in October, at 02:00 on 2027-10-03.
        Assert.Equal(At("2027-10-02T16:00:00Z"), Parse("30 2 * * *", "Australia/Sydney").NextAfter(At("2027-10-02T14:00:00Z")));

        // Lord Howe Island springs forward by half an hour, from 02:00 to 02:30, on 2027-10-03.
        Assert.Equal(At("2027-10-02T15:30:00Z"), Parse("15 2 * * *", "Australia/Lord_Howe").NextAfter(At("2027-10-02T14:00:00Z")));
    }

    [Theory]
    [InlineData("30 2 * * *")]
    [InlineData("*/20 * * * *")]
    [InlineData("0 1-3 * * *")]
    [InlineData("0 0 9 * * 1-5")]
    [InlineData("15,45 2 * * *")]
    public void TheLatestOccurrenceThatsDueAndTheNextAreThoseOfTheSequenceAcrossTransitions(string expression)
    {
        // A wake-up triggers the latest occurrence that's due, and goes on to the first after it: both must be occurrences of
        // the sequence that the schedule runs through, both sides of each transition, so that it neither skips nor repeats one.
        var schedule = Parse(expression, "Europe/Amsterdam");
        foreach (var start in new[] { At("2026-10-24T22:00:00Z"), At("2027-03-27T22:00:00Z") })
        {
            List<DateTimeOffset> sequence = [];
            for (var time = schedule.NextAfter(start.AddDays(-7))!.Value; time < start.AddDays(2); time = schedule.NextAfter(time)!.Value)
            {
                sequence.Add(time);
            }

            for (var time = start; time < start.AddHours(8); time = time.AddMinutes(7))
            {
                Assert.Equal(sequence.Last(occurrence => occurrence <= time), schedule.LatestAtOrBefore(time));
                Assert.Equal(sequence.First(occurrence => occurrence > time), schedule.NextAfter(time));
            }
        }
    }

    [Fact]
    public void HPicksAValueOfItsOwnForEachAgentAndSchedule()
    {
        var friday = At("2026-12-04T10:00:00Z");
        var minutes = Enumerable.Range(1, 20)
            .Select(key => CronSchedule.Parse("H 9 * * *", null, new AgentId("planner", $"p-{key}"), "daily").NextAfter(friday)!.Value)
            .ToList();

        // Each an occurrence in the hour after 9:00, the same every time it's parsed, and not the same for every agent.
        Assert.All(minutes, minute => Assert.Equal((9, 0), (minute.Hour, minute.Second)));
        Assert.Equal(minutes[0], CronSchedule.Parse("H 9 * * *", null, new AgentId("planner", "p-1"), "daily").NextAfter(friday));
        Assert.True(minutes.Distinct().Count() > 10);
        Assert.NotEqual(minutes[0], CronSchedule.Parse("H 9 * * *", null, new AgentId("planner", "p-1"), "nightly").NextAfter(friday));

        // A macro keeps its fixed time.
        Assert.Equal(At("2026-12-05T00:00:00Z"), CronSchedule.Parse("@daily", null, new AgentId("planner", "p-7"), "daily").NextAfter(friday));
    }

    private static CronSchedule Parse(string expression, string? timeZone = null) => CronSchedule.Parse(expression, timeZone, Agent, "daily");

    private static DateTimeOffset At(string time) => DateTimeOffset.Parse(time, System.Globalization.CultureInfo.InvariantCulture);

    private static string[] Occurrences(CronSchedule schedule, DateTimeOffset from, int count)
    {
        var occurrences = new List<string>();
        for (var time = from; occurrences.Count < count;)
        {
            time = schedule.NextAfter(time)!.Value;
            occurrences.Add(time.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture));
        }

        return [.. occurrences];
    }
}
