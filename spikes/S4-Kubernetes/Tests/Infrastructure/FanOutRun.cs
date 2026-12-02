using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Json;
using Spikes.Kubernetes.Workload;
using Spikes.Streaming.Gateway;
using static Spikes.Kubernetes.Api.FanOutEndpoints;

namespace Spikes.Kubernetes.Tests.Infrastructure;

/// <summary>A fan-out: every publisher's events go to every subscriber.</summary>
/// <param name="BatchSize">Events per publish call; a call must finish within the grain call timeout (30 s).</param>
public sealed record FanOutLoad(int Publishers, int Subscribers, int IntervalMilliseconds, int BatchSize)
{
    public int WorkMilliseconds { get; init; }

    public int PayloadBytes { get; init; } = 256;
}

/// <summary>
/// Drives a fan-out through the silos' HTTP API, as an external client would, and checks that every subscriber applied
/// every event of every publisher exactly once. Publish calls are idempotent (publish up to a sequence number), so the
/// driver retries a failed call until it succeeds, whichever pod serves the retry.
/// </summary>
public sealed class FanOutRun
{
    private readonly KindCluster _cluster;
    private readonly ConcurrentDictionary<string, long> _published = new();
    private readonly ConcurrentQueue<string> _failures = new();
    private readonly Lock _gate = new();
    private TimeSpan _longestStall;

    public FanOutRun(KindCluster cluster, FanOutLoad load, string? name = null)
    {
        _cluster = cluster;
        Load = load;
        var id = name ?? $"r{Guid.NewGuid():N}"[..9];
        Publishers = [.. Enumerable.Range(0, load.Publishers).Select(index => $"{id}-p{index}")];
        Subscribers = [.. Enumerable.Range(0, load.Subscribers).Select(index => $"{id}-s{index}")];
    }

    public FanOutLoad Load { get; }

    public string[] Publishers { get; }

    public string[] Subscribers { get; }

    /// <summary>The scenario's clock, which starts when publishing first starts.</summary>
    public Stopwatch Clock { get; } = new();

    /// <summary>Each publisher's sequence number: how many events it has published.</summary>
    public IReadOnlyDictionary<string, long> Published => _published;

    public long Deliveries => _published.Values.Sum() * Subscribers.Length;

    /// <summary>Failed publish calls, which the driver retried.</summary>
    public IReadOnlyCollection<string> Failures => _failures;

    /// <summary>The longest time any publisher went without a successful call.</summary>
    public TimeSpan LongestStall => _longestStall;

    /// <summary>
    /// Publishes until every publisher has published <paramref name="events"/> events, or until <paramref name="stop"/>
    /// is cancelled, after which each publisher finishes its current call.
    /// </summary>
    public async Task PublishAsync(long events, CancellationToken cancellationToken, CancellationToken stop = default)
    {
        Clock.Start();
        await Task.WhenAll(Publishers.Select(publisher => PublishAsync(publisher, events, stop, cancellationToken)));
    }

    /// <summary>Polls the subscribers until each applied every published event, failing at once if one applied an event twice.</summary>
    public async Task<FanOutOutcome> WaitUntilAppliedAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + timeout;
        FanOutOutcome? outcome = null;
        while (true)
        {
            if (await TryStatsAsync(cancellationToken) is { } reports)
            {
                outcome = new FanOutOutcome(this, reports);
                outcome.AssertNoneAppliedTwice();
                if (outcome.Complete)
                {
                    return outcome;
                }
            }

            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Not every delivery was applied within {timeout}: {outcome?.Describe() ?? "no subscriber answered"}.");
            }

            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
        }
    }

    /// <summary>The pod which hosts each subscriber's activation now.</summary>
    public async Task<Dictionary<string, string?>> LocateSubscribersAsync(CancellationToken cancellationToken)
    {
        var pods = await Task.WhenAll(Subscribers.Select(subscriber => _cluster.LocateAsync("subscriber", subscriber, cancellationToken)));
        return Subscribers.Zip(pods).ToDictionary(pair => pair.First, pair => pair.Second);
    }

    /// <summary>Forgets the subscribers' in-memory measurements, such as after a warm-up.</summary>
    public async Task ResetMeasurementsAsync(CancellationToken cancellationToken)
    {
        using var response = await _cluster.Silos.PostAsJsonAsync("spike/fanout/reset-measurements", new StatsRequest(Subscribers), GatewayJson.Options, cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    private async Task PublishAsync(string publisher, long events, CancellationToken stop, CancellationToken cancellationToken)
    {
        var lastProgress = Clock.Elapsed;
        while (_published.GetValueOrDefault(publisher) < events && !stop.IsCancellationRequested)
        {
            var plan = new PublishPlan
            {
                Subscribers = Subscribers,
                UpTo = Math.Min(events, _published.GetValueOrDefault(publisher) + Load.BatchSize),
                IntervalMilliseconds = Load.IntervalMilliseconds,
                PayloadBytes = Load.PayloadBytes,
                WorkMilliseconds = Load.WorkMilliseconds,
            };
            using var call = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            call.CancelAfter(TimeSpan.FromSeconds(45));
            try
            {
                using var response = await _cluster.Silos.PostAsJsonAsync($"spike/fanout/publishers/{publisher}", plan, GatewayJson.Options, call.Token);
                if (!response.IsSuccessStatusCode)
                {
                    throw new HttpRequestException($"{(int)response.StatusCode}: {Truncate(await response.Content.ReadAsStringAsync(call.Token))}");
                }

                _published[publisher] = (await response.Content.ReadFromJsonAsync<PublishProgress>(GatewayJson.Options, call.Token))!.Sequence;
                lock (_gate)
                {
                    _longestStall = TimeSpan.FromTicks(Math.Max(_longestStall.Ticks, (Clock.Elapsed - lastProgress).Ticks));
                }

                lastProgress = Clock.Elapsed;
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                _failures.Enqueue($"{Clock.Elapsed.TotalSeconds:F1} s {publisher}: {exception.GetType().Name}: {Truncate(exception.Message)}");
                await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
            }
        }
    }

    private async Task<SubscriberReport[]?> TryStatsAsync(CancellationToken cancellationToken)
    {
        using var call = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        call.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            using var response = await _cluster.Silos.PostAsJsonAsync("spike/fanout/stats", new StatsRequest(Subscribers), GatewayJson.Options, call.Token);
            return response.IsSuccessStatusCode ? await response.Content.ReadFromJsonAsync<SubscriberReport[]>(GatewayJson.Options, call.Token) : null;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is HttpRequestException or OperationCanceledException)
        {
            return null;
        }
    }

    private static string Truncate(string text) => text.Length <= 200 ? text : text[..200] + "…";
}

/// <summary>What the subscribers report: their journaled tallies, and the in-memory measurements of their current activations.</summary>
public sealed class FanOutOutcome(FanOutRun run, SubscriberReport[] reports)
{
    public SubscriberReport[] Reports => reports;

    /// <summary>Every subscriber answered, and applied as many events of each publisher as it published.</summary>
    public bool Complete => reports.All(report => report.Stats is { } stats && run.Publishers.All(publisher =>
        stats.Pairs.GetValueOrDefault(publisher)?.Count == run.Published.GetValueOrDefault(publisher)));

    public long Applied => reports.Sum(report => report.Stats?.Pairs.Values.Sum(pair => pair.Count) ?? 0);

    /// <summary>The longest any event took from being published to being applied, from the journaled tallies.</summary>
    public double MaxLatencyMilliseconds => Pairs.Max(pair => pair.MaxLatencyMs);

    /// <summary>Deliveries applied more than <see cref="PairStats.LateAfterMs"/> after they were published.</summary>
    public long Late => Pairs.Sum(pair => pair.Late);

    public double[] Latencies => [.. reports.SelectMany(report => report.Stats?.Latencies ?? [])];

    /// <summary>Late deliveries to the subscribers which <paramref name="subscribers"/> selects.</summary>
    public long LateFor(Func<string, bool> subscribers) =>
        reports.Where(report => subscribers(report.Subscriber)).Sum(report => report.Stats?.Pairs.Values.Sum(pair => pair.Late) ?? 0);

    /// <summary>The pods which host the subscribers now.</summary>
    public string[] Pods => [.. reports.Select(report => report.Stats?.Pod ?? "?").Distinct().Order()];

    private IEnumerable<PairStats> Pairs => reports.SelectMany(report => report.Stats?.Pairs.Values ?? Enumerable.Empty<PairStats>());

    /// <summary>
    /// Each subscriber applied events 1…n of each publisher, where n is what the publisher published: the count is n and
    /// the sequence numbers sum to n(n+1)/2, so no event is missing, and none was applied twice.
    /// </summary>
    public void AssertExactlyOnce()
    {
        Assert.True(Complete, Describe());
        foreach (var report in reports)
        {
            foreach (var publisher in run.Publishers)
            {
                var n = run.Published[publisher];
                var pair = report.Stats!.Pairs[publisher];
                Assert.True(pair.Count == n && pair.Sum == n * (n + 1) / 2, $"{report.Subscriber} applied {pair.Count} events of {publisher}, summing to {pair.Sum}; expected {n}, summing to {n * (n + 1) / 2}.");
            }
        }
    }

    public void AssertNoneAppliedTwice()
    {
        foreach (var report in reports)
        {
            foreach (var (publisher, pair) in report.Stats?.Pairs ?? [])
            {
                var published = run.Published.GetValueOrDefault(publisher);
                Assert.True(pair.Count <= published || published == 0, $"{report.Subscriber} applied {pair.Count} events of {publisher}, which published {published}.");
            }
        }
    }

    public string Describe()
    {
        var unanswered = reports.Where(report => report.Stats is null).Select(report => $"{report.Subscriber} ({report.Error})").ToArray();
        return $"{Applied:N0} of {run.Deliveries:N0} deliveries applied" + (unanswered.Length == 0 ? "" : $"; no answer from {string.Join(", ", unanswered)}");
    }
}
