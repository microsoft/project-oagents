using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Json;
using Oagents.Chaos.Agents;
using Oagents.Chaos.Api;

namespace Oagents.Chaos.Tests.Infrastructure;

/// <summary>The load: sources that number events a batch at a time, each for every sink, and for its own ledger.</summary>
/// <param name="Sources">How many sources.</param>
/// <param name="Sinks">How many sinks.</param>
/// <param name="BatchSize">The events that a source numbers in one turn.</param>
/// <param name="IntervalMilliseconds">How often, at most, the driver asks a source for its next batch.</param>
public sealed record ChaosLoad(int Sources, int Sinks, int BatchSize, int IntervalMilliseconds)
{
    public int DataBytes { get; init; } = 256;
}

/// <summary>
/// Drives a run's agents through the silos' API, as an application's clients would, and reads what they did. The driver
/// asks each source for its next batch once the source has the last, with requests that it numbers from 1: it repeats a
/// request that failed, which the source's inbox accepts once whichever pod serves the repeat, and then waits for the
/// source's progress, which the source makes on its own, from its inbox. It never repeats a request that an inbox has.
/// </summary>
public sealed class ChaosRun
{
    /// <summary>How long a call may take: one to a frozen silo never answers.</summary>
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(45);

    /// <summary>How long a source may go without progress before the run gives up on it.</summary>
    private static readonly TimeSpan StallTimeout = TimeSpan.FromMinutes(5);

    private readonly ChaosCluster _cluster;
    private readonly ConcurrentDictionary<string, long> _advanced = new();
    private readonly ConcurrentQueue<string> _failures = new();
    private readonly ConcurrentQueue<string> _regressions = new();
    private readonly Lock _gate = new();
    private TimeSpan _longestStall;

    public ChaosRun(ChaosCluster cluster, ChaosLoad load)
    {
        _cluster = cluster;
        Load = load;
        var id = $"r{Guid.NewGuid():N}"[..9];
        Sources = [.. Enumerable.Range(0, load.Sources).Select(index => $"{id}-p{index}")];
        Sinks = [.. Enumerable.Range(0, load.Sinks).Select(index => $"{id}-s{index}")];
    }

    public ChaosLoad Load { get; }

    /// <summary>The sources' keys, which their ledgers have too.</summary>
    public string[] Sources { get; }

    public string[] Sinks { get; }

    /// <summary>The scenario's clock, which starts when the driver first asks the sources for events.</summary>
    public Stopwatch Clock { get; } = new();

    /// <summary>Calls that failed, which the driver made again.</summary>
    public IReadOnlyCollection<string> Failures => _failures;

    /// <summary>
    /// The times that a source answered with a lower number than before: it had answered from state that its journal didn't
    /// have yet when its silo failed, and its next activation numbers those events again, from the requests in its inbox.
    /// </summary>
    public IReadOnlyCollection<string> Regressions => _regressions;

    /// <summary>The longest time any source went without progress.</summary>
    public TimeSpan LongestStall => _longestStall;

    /// <summary>The requests the driver makes of each source for <paramref name="events"/> events: one for each batch.</summary>
    public long RequestsFor(long events) => (events + Load.BatchSize - 1) / Load.BatchSize;

    /// <summary>Has every source number <paramref name="events"/> events.</summary>
    public async Task AdvanceAsync(long events, CancellationToken cancellationToken)
    {
        Clock.Start();
        await Task.WhenAll(Sources.Select(source => AdvanceAsync(source, events, cancellationToken)));
    }

    /// <summary>
    /// Reads the run's agents until every sink and ledger applied every event of every source that it should, failing at
    /// once on what more time can't put right: an event applied twice, a dead letter, or a tally of a source not its own.
    /// </summary>
    public async Task<ChaosOutcome> WaitUntilAppliedAsync(long events, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + timeout;
        ChaosOutcome? outcome = null;
        while (true)
        {
            if (await TryReportAsync(cancellationToken) is { } report)
            {
                outcome = new ChaosOutcome(this, events, report);
                outcome.AssertNothingIrreparable();
                if (outcome.Complete)
                {
                    return outcome;
                }
            }

            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"The run wasn't complete within {timeout}: {outcome?.Describe() ?? "no silo answered"}.");
            }

            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
        }
    }

    /// <summary>What the run's agents answer now, such as the pods where they're active.</summary>
    public async Task<ChaosReport> ReportAsync(CancellationToken cancellationToken)
    {
        ChaosReport? report = null;
        await Poll.UntilAsync(async () => (report = await TryReportAsync(cancellationToken)) is not null, TimeSpan.FromMinutes(1), cancellationToken);
        return report!;
    }

    private async Task AdvanceAsync(string source, long events, CancellationToken cancellationToken)
    {
        var interval = TimeSpan.FromMilliseconds(Load.IntervalMilliseconds);
        var progressAt = Clock.Elapsed;
        var nextBatch = Clock.Elapsed;
        long advanced = 0;
        for (var request = 1L; request <= RequestsFor(events); request++)
        {
            var plan = new AdvancePlan(request, Math.Min(events, request * Load.BatchSize), Sinks, Load.DataBytes);
            await CallAsync(source, progressAt, async call =>
            {
                using var response = await _cluster.Silos.PostAsJsonAsync($"chaos/sources/{source}/advance", plan, ChaosCluster.Json, call);
                await EnsureSuccessAsync(response, call);
                return true;
            }, cancellationToken);

            while (advanced < plan.UpTo)
            {
                var progress = await CallAsync(source, progressAt, async call =>
                {
                    // Below the last answer too, so that the driver sees a source's number go down.
                    using var response = await _cluster.Silos.GetAsync($"chaos/sources/{source}/progress?atLeast={plan.UpTo}&below={advanced}", call);
                    await EnsureSuccessAsync(response, call);
                    return (await response.Content.ReadFromJsonAsync<SourceProgress>(ChaosCluster.Json, call))!.Sequence;
                }, cancellationToken);
                if (progress < advanced)
                {
                    _regressions.Enqueue($"{Clock.Elapsed.TotalSeconds:F1} s {source}: {advanced} → {progress}");
                }
                else if (progress > advanced)
                {
                    lock (_gate)
                    {
                        _longestStall = TimeSpan.FromTicks(Math.Max(_longestStall.Ticks, (Clock.Elapsed - progressAt).Ticks));
                    }

                    progressAt = Clock.Elapsed;
                }

                advanced = progress;
                _advanced[source] = advanced;
                if (Clock.Elapsed - progressAt > StallTimeout)
                {
                    throw new TimeoutException($"Source {source} stayed at {advanced} for {StallTimeout}, though its inbox has the request for {plan.UpTo}.");
                }
            }

            nextBatch += interval;
            var wait = nextBatch - Clock.Elapsed;
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, cancellationToken);
            }
            else
            {
                nextBatch = Clock.Elapsed;
            }
        }
    }

    /// <summary>Makes a call until it succeeds, unless the source it's for has made no progress for too long.</summary>
    private async Task<T> CallAsync<T>(string source, TimeSpan progressAt, Func<CancellationToken, Task<T>> call, CancellationToken cancellationToken)
    {
        while (true)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(CallTimeout);
            try
            {
                return await call(timeout.Token);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                _failures.Enqueue($"{Clock.Elapsed.TotalSeconds:F1} s {source}: {exception.GetType().Name}: {Truncate(exception.Message)}");
                if (Clock.Elapsed - progressAt > StallTimeout)
                {
                    throw new TimeoutException($"Source {source} made no progress for {StallTimeout}.", exception);
                }

                await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
            }
        }
    }

    private async Task<ChaosReport?> TryReportAsync(CancellationToken cancellationToken)
    {
        using var call = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        call.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            using var response = await _cluster.Silos.PostAsJsonAsync("chaos/report", new ReportRequest(Sources, Sinks), ChaosCluster.Json, call.Token);
            return response.IsSuccessStatusCode ? await response.Content.ReadFromJsonAsync<ChaosReport>(ChaosCluster.Json, call.Token) : null;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is HttpRequestException or OperationCanceledException)
        {
            return null;
        }
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"{(int)response.StatusCode}: {Truncate(await response.Content.ReadAsStringAsync(cancellationToken))}");
        }
    }

    private static string Truncate(string text) => text.Length <= 200 ? text : text[..200] + "…";
}

/// <summary>What a run's agents answered.</summary>
public sealed class ChaosOutcome(ChaosRun run, long events, ChaosReport report)
{
    public ChaosReport Report => report;

    /// <summary>The deliveries the run makes: each source's events to every sink, and to the source's ledger.</summary>
    public long Deliveries => events * run.Sources.Length * (run.Sinks.Length + 1);

    /// <summary>
    /// Every agent of the run answered, every source numbered every event and handled each of the driver's requests, and
    /// every sink and ledger counts each event it should.
    /// </summary>
    public bool Complete =>
        report.Sources.Select(source => source.Key).SequenceEqual(run.Sources)
        && report.Sinks.Select(sink => sink.Key).SequenceEqual(run.Sinks)
        && report.Ledgers.Select(ledger => ledger.Key).SequenceEqual(run.Sources)
        && report.Sources.All(source => source.Sequence == events && source.Requests?.Count == Requests)
        && report.Sinks.All(sink => run.Sources.All(source => sink.Tallies?.GetValueOrDefault(source)?.Count == events))
        && report.Ledgers.All(ledger => ledger.Tallies?.GetValueOrDefault(ledger.Key)?.Count == events);

    /// <summary>The requests that the driver makes of each source.</summary>
    private long Requests => run.RequestsFor(events);

    public long Applied => Tallies.Sum(tally => tally.Count);

    /// <summary>The longest any event took from its source's turn to a receiver's.</summary>
    public double MaxLatencyMilliseconds => Tallies.Max(tally => tally.MaxLatencyMilliseconds);

    /// <summary>Deliveries applied more than <see cref="Tally.LateAfterMilliseconds"/> after they were sent.</summary>
    public long Late => Tallies.Sum(tally => tally.Late);

    private IEnumerable<Tally> Tallies => report.Sinks.Concat(report.Ledgers).SelectMany(receiver => receiver.Tallies?.Values ?? []);

    /// <summary>Late deliveries to the sinks that <paramref name="sinks"/> selects by key.</summary>
    public long LateFor(Func<string, bool> sinks) =>
        report.Sinks.Where(sink => sinks(sink.Key)).Sum(sink => sink.Tallies?.Values.Sum(tally => tally.Late) ?? 0);

    /// <summary>
    /// Each sink applied events 1 to n of each source, and each ledger of its own source, where n is what each source
    /// numbered, and each source handled the driver's requests 1 to k: so none is missing, and none was applied twice.
    /// </summary>
    public void AssertExactlyOnce()
    {
        Assert.True(Complete, Describe());
        foreach (var source in report.Sources)
        {
            AssertExactly(source.Requests!, Requests, $"Source {source.Key}", "the driver's requests");
        }

        foreach (var sink in report.Sinks)
        {
            foreach (var source in run.Sources)
            {
                AssertExactly(sink.Tallies![source], events, $"Sink {sink.Key}", $"the events of {source}");
            }
        }

        foreach (var ledger in report.Ledgers)
        {
            AssertExactly(ledger.Tallies![ledger.Key], events, $"Ledger {ledger.Key}", $"the events of {ledger.Key}");
        }
    }

    /// <summary>
    /// Fails on what more time can't put right: an event applied twice, a request handled twice, a dead letter, or a tally
    /// of a source not its own.
    /// </summary>
    public void AssertNothingIrreparable()
    {
        foreach (var agent in report.Sources.Concat(report.Sinks).Concat(report.Ledgers))
        {
            Assert.True(agent.DeadLetters is null or 0, $"{agent.Key} keeps {agent.DeadLetters} dead letters; the first: {agent.FirstDeadLetter}");
        }

        foreach (var source in report.Sources)
        {
            Assert.True(source.Sequence is null || source.Sequence <= events, $"Source {source.Key} numbered {source.Sequence} events; the driver asked for {events}.");
            Assert.True(source.Requests is null || source.Requests.Count <= Requests, $"Source {source.Key} handled {source.Requests?.Count} requests; the driver makes {Requests}.");
        }

        foreach (var sink in report.Sinks)
        {
            foreach (var (source, tally) in sink.Tallies ?? new Dictionary<string, Tally>())
            {
                Assert.True(run.Sources.Contains(source) && tally.Count <= events, $"Sink {sink.Key} applied {tally.Count} events of {source}, which numbered {events}.");
            }
        }

        foreach (var ledger in report.Ledgers)
        {
            foreach (var (source, tally) in ledger.Tallies ?? new Dictionary<string, Tally>())
            {
                Assert.True(source == ledger.Key && tally.Count <= events, $"Ledger {ledger.Key} applied {tally.Count} events of {source}, which numbered {events}.");
            }
        }
    }

    public string Describe()
    {
        var unanswered = report.Sources.Concat(report.Sinks).Concat(report.Ledgers)
            .Where(agent => agent.Error is not null)
            .Select(agent => $"{agent.Key} ({agent.Error})")
            .ToArray();
        var sources = string.Join(", ", report.Sources.Select(source =>
            $"{source.Key} at {source.Sequence?.ToString() ?? "?"} after {source.Requests?.Count.ToString() ?? "?"} of {Requests} requests"));
        return $"{Applied:N0} of {Deliveries:N0} deliveries applied; sources {sources}" + (unanswered.Length == 0 ? "" : $"; no answer from {string.Join(", ", unanswered)}");
    }

    private static void AssertExactly(Tally tally, long count, string agent, string what)
    {
        var expected = Tally.Expected(count);
        Assert.True(
            tally.IsExactly(count),
            $"{agent} applied {tally.Count} of {what}, whose numbers sum to {tally.Sum} and their squares to {tally.SumOfSquares}; " +
            $"1 to {count}, each once, count {expected.Count} and sum to {expected.Sum} and {expected.SumOfSquares}.");
    }
}
