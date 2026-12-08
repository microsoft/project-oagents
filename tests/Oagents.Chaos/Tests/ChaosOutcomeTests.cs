using Oagents.Chaos.Agents;
using Oagents.Chaos.Api;
using Oagents.Chaos.Tests.Infrastructure;
using Xunit.Sdk;

namespace Oagents.Chaos.Tests;

/// <summary>The checks that the scenarios make, on reports made up for them, so they run without a cluster.</summary>
public sealed class ChaosOutcomeTests
{
    private const long Events = 10;

    private static readonly long[] AllEvents = [.. Enumerable.Range(1, (int)Events).Select(number => (long)number)];

    // Ten events in batches of five: two requests.
    private static readonly long[] AllRequests = [1, 2];

    private readonly ChaosRun _run = new(ChaosCluster.Instance, new ChaosLoad(Sources: 2, Sinks: 2, BatchSize: 5, IntervalMilliseconds: 125));

    [Fact]
    public void TalliesOfEveryEventOnceAreExact()
    {
        var outcome = Outcome(Report());

        outcome.AssertNothingIrreparable();
        Assert.True(outcome.Complete);
        outcome.AssertExactlyOnce();
    }

    [Fact]
    public void AnEventMissingLeavesTheRunIncomplete()
    {
        var outcome = Outcome(Report(sink: [.. AllEvents.Where(number => number != 4)]));

        outcome.AssertNothingIrreparable();
        Assert.False(outcome.Complete);
        Assert.Throws<TrueException>(outcome.AssertExactlyOnce);
    }

    [Fact]
    public void AnEventAppliedTwiceFailsAtOnce() =>
        Assert.Throws<TrueException>(Outcome(Report(sink: [.. AllEvents, 4])).AssertNothingIrreparable);

    [Fact]
    public void AnEventAppliedTwiceInPlaceOfOneMissingFailsOnTheSum() =>
        Assert.Throws<TrueException>(Outcome(Report(sink: [.. AllEvents.Where(number => number != 4), 5])).AssertExactlyOnce);

    [Fact]
    public void TwoEventsAppliedTwiceInPlaceOfTwoWithTheSameSumFailOnTheSquares()
    {
        // 4 and 6 twice, 3 and 7 never: the count and the sum are those of every event once.
        var outcome = Outcome(Report(sink: [.. AllEvents.Where(number => number is not 3 and not 7), 4, 6]));

        Assert.True(outcome.Complete);
        Assert.Throws<TrueException>(outcome.AssertExactlyOnce);
    }

    [Fact]
    public void AnEventAppliedTwiceInPlaceOfTwoWithTheSameSquaresFailsOnTheSum()
    {
        // 5 three times, 1 and 7 never: the count and the sum of squares are those of every event once.
        var outcome = Outcome(Report(sink: [.. AllEvents.Where(number => number is not 1 and not 7), 5, 5]));

        Assert.True(outcome.Complete);
        Assert.Throws<TrueException>(outcome.AssertExactlyOnce);
    }

    [Fact]
    public void ALedgersEventAppliedTwiceFailsAtOnce() =>
        Assert.Throws<TrueException>(Outcome(Report(ledger: [.. AllEvents, 4])).AssertNothingIrreparable);

    [Fact]
    public void ASourcePastWhatItWasAskedForFailsAtOnce()
    {
        var report = Report();
        report.Sources[0] = report.Sources[0] with { Sequence = Events + 1 };

        Assert.Throws<TrueException>(Outcome(report).AssertNothingIrreparable);
    }

    [Fact]
    public void ASourceBehindWhatItWasAskedForLeavesTheRunIncomplete()
    {
        var report = Report();
        report.Sources[0] = report.Sources[0] with { Sequence = Events - 1 };

        Assert.False(Outcome(report).Complete);
    }

    [Fact]
    public void AnEventMissingFromALedgerLeavesTheRunIncomplete() =>
        Assert.False(Outcome(Report(ledger: [.. AllEvents.Skip(1)])).Complete);

    [Fact]
    public void ALedgersEventAppliedTwiceInPlaceOfOneMissingFailsOnTheSum() =>
        Assert.Throws<TrueException>(Outcome(Report(ledger: [.. AllEvents.Where(number => number != 4), 5])).AssertExactlyOnce);

    [Fact]
    public void ASourceThatDidntAnswerLeavesTheRunIncomplete()
    {
        var report = Report();
        report.Sources[0] = new AgentReport(report.Sources[0].Key, null, null, null, null, null, null, "AgentRequestException: Agent 'chaos-source' is recovering.");
        var outcome = Outcome(report);

        Assert.False(outcome.Complete);
        Assert.Throws<TrueException>(outcome.AssertExactlyOnce);
    }

    [Fact]
    public void ADeadLetterFailsAtOnce()
    {
        var report = Report();
        report.Sources[0] = report.Sources[0] with { DeadLetters = 1, FirstDeadLetter = "Undelivered: the outbox gave up." };

        Assert.Throws<TrueException>(Outcome(report).AssertNothingIrreparable);
    }

    [Fact]
    public void ATallyOfASourceOfAnotherRunFailsAtOnce()
    {
        var report = Report();
        var tallies = new Dictionary<string, Tally>(report.Sinks[0].Tallies!) { ["another-run-p0"] = TallyOf([1]) };
        report.Sinks[0] = report.Sinks[0] with { Tallies = tallies };

        Assert.Throws<TrueException>(Outcome(report).AssertNothingIrreparable);
    }

    [Fact]
    public void ALedgersTallyOfAnotherSourceFailsAtOnce()
    {
        var report = Report();
        report.Ledgers[0] = report.Ledgers[0] with { Tallies = new Dictionary<string, Tally> { [_run.Sources[1]] = TallyOf(AllEvents) } };

        Assert.Throws<TrueException>(Outcome(report).AssertNothingIrreparable);
    }

    [Fact]
    public void AnAgentThatDidntAnswerLeavesTheRunIncomplete()
    {
        var report = Report();
        report.Sinks[1] = new AgentReport(report.Sinks[1].Key, null, null, null, null, null, null, "TimeoutException: The operation has timed out.");
        var outcome = Outcome(report);

        outcome.AssertNothingIrreparable();
        Assert.False(outcome.Complete);
        Assert.Contains("TimeoutException", outcome.Describe(), StringComparison.Ordinal);
    }

    [Fact]
    public void ARequestHandledTwiceFailsAtOnce() =>
        Assert.Throws<TrueException>(Outcome(Report(requests: [.. AllRequests, 2])).AssertNothingIrreparable);

    [Fact]
    public void ARequestHandledTwiceInPlaceOfOneNeverHandledFailsTheCheck()
    {
        // The events of request 2 are all there, as the next request would have numbered them.
        var outcome = Outcome(Report(requests: [1, 1]));

        outcome.AssertNothingIrreparable();
        Assert.True(outcome.Complete);
        Assert.Throws<TrueException>(outcome.AssertExactlyOnce);
    }

    [Fact]
    public void ARequestNeverHandledLeavesTheRunIncomplete()
    {
        // Every event is there, as the next request numbered them: only the requests' tally shows the one lost.
        var outcome = Outcome(Report(requests: [2]));

        Assert.False(outcome.Complete);
        Assert.Contains("after 1 of 2 requests", outcome.Describe(), StringComparison.Ordinal);
    }

    [Fact]
    public void AReportWithoutAnAgentOfTheRunIsIncomplete()
    {
        var report = Report();

        Assert.False(Outcome(report with { Sinks = report.Sinks[1..] }).Complete);
        Assert.False(Outcome(report with { Ledgers = [] }).Complete);
    }

    private ChaosOutcome Outcome(ChaosReport report) => new(_run, Events, report);

    /// <summary>
    /// A report of every agent of the run, in which the first source handled the requests it's given, and the first sink
    /// and the first ledger applied the events they're given, of the first source.
    /// </summary>
    private ChaosReport Report(long[]? sink = null, long[]? ledger = null, long[]? requests = null) => new(
        [.. _run.Sources.Select((source, index) => new AgentReport(
            source,
            "pod-0",
            Events,
            TallyOf(index == 0 ? requests ?? AllRequests : AllRequests),
            null,
            0,
            null,
            null))],
        [.. _run.Sinks.Select((key, index) => new AgentReport(
            key,
            "pod-1",
            null,
            null,
            _run.Sources.ToDictionary(source => source, source => TallyOf(index == 0 && source == _run.Sources[0] ? sink ?? AllEvents : AllEvents)),
            0,
            null,
            null))],
        [.. _run.Sources.Select((source, index) => new AgentReport(
            source,
            "pod-2",
            null,
            null,
            new Dictionary<string, Tally> { [source] = TallyOf(index == 0 ? ledger ?? AllEvents : AllEvents) },
            0,
            null,
            null))]);

    private static Tally TallyOf(long[] numbers) => numbers.Aggregate(Tally.Empty, (tally, number) => tally.Add(number, latencyMilliseconds: 5));
}
