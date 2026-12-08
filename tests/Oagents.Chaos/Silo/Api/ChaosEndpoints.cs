using System.Diagnostics;
using Oagents.Chaos.Agents;
using Oagents.Chaos.Hosting;

namespace Oagents.Chaos.Api;

/// <summary>
/// The API that the scenarios drive the agents through, as an application's API would: it sends and asks agents with the
/// silo's <see cref="IAgentClient"/>. Each pod serves it, so a call reaches whichever pod kube-proxy picks.
/// </summary>
public static class ChaosEndpoints
{
    // Where the driver's requests come from. An event's source and id identify it, so a request that the driver repeats,
    // with the same number, is the same event, which the source's inbox accepts once.
    private const string DriverSource = "/chaos/driver";

    private static readonly TimeSpan ProgressPollInterval = TimeSpan.FromMilliseconds(20);

    public static void MapChaosEndpoints(this WebApplication app)
    {
        var chaos = app.MapGroup("/chaos");
        chaos.MapGet("/cluster", ClusterAsync);
        chaos.MapPost("/sources/{source}/advance", AdvanceAsync);
        chaos.MapGet("/sources/{source}/progress", ProgressAsync);
        chaos.MapPost("/report", ReportAsync);
    }

    /// <summary>The membership table, as this silo reads it.</summary>
    private static async Task<Member[]> ClusterAsync(IGrainFactory grains) =>
        [.. (await grains.GetGrain<IManagementGrain>(0).GetDetailedHosts(onlyActive: false)).Select(entry => new Member(
            entry.SiloName, entry.SiloAddress.ToString(), entry.Status.ToString(), entry.StartTime, entry.IAmAliveTime, entry.SuspectTimes?.Count ?? 0))];

    /// <summary>Sends a source the request to number its events up to a number; it answers once the source's inbox has it.</summary>
    private static async Task<IResult> AdvanceAsync(string source, AdvancePlan plan, IAgentClient agents, CancellationToken cancellationToken)
    {
        var advance = AgentEvent.Create(
            $"advance-{plan.Request}",
            ChaosEventTypes.AdvanceRequested,
            DriverSource,
            new AdvanceRequested(plan.Request, plan.UpTo, plan.Sinks, plan.DataBytes),
            ChaosJsonContext.Default.AdvanceRequested);
        await agents.SendAsync(new AgentId(ChaosAgents.Source, source), advance, cancellationToken);
        return TypedResults.NoContent();
    }

    /// <summary>
    /// A source's sequence number, once it's at least <paramref name="atLeast"/>, or below <paramref name="below"/>, or as
    /// it is after <paramref name="waitMilliseconds"/>. A source answers from its state, which can be a little ahead of its
    /// journal: a number below what it answered before is one that its silo failed to write.
    /// </summary>
    private static async Task<SourceProgress> ProgressAsync(
        string source, long atLeast, long? below, int? waitMilliseconds, IAgentClient agents, CancellationToken cancellationToken)
    {
        var wait = TimeSpan.FromMilliseconds(waitMilliseconds ?? 20_000);
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            var progress = await agents.AskAsync<ProgressRequested, SourceProgress>(new AgentId(ChaosAgents.Source, source), new ProgressRequested(), cancellationToken);
            if (progress.Sequence >= atLeast || progress.Sequence < below || Stopwatch.GetElapsedTime(started) >= wait)
            {
                return progress;
            }

            await Task.Delay(ProgressPollInterval, cancellationToken);
        }
    }

    /// <summary>Asks every agent of a run what it has, at once; an agent that doesn't answer in time is reported with why.</summary>
    private static async Task<ChaosReport> ReportAsync(ReportRequest request, IAgentClient agents, IDeadLetters deadLetters)
    {
        var timeout = TimeSpan.FromMilliseconds(request.TimeoutMilliseconds);
        var sources = Task.WhenAll(request.Sources.Select(key => ReportOnAsync(new AgentId(ChaosAgents.Source, key), async (agent, cancellationToken) =>
        {
            var progress = await agents.AskAsync<ProgressRequested, SourceProgress>(agent, new ProgressRequested(), cancellationToken);
            return (progress.Pod, progress.Sequence, progress.Requests, null);
        })));
        var sinks = Task.WhenAll(request.Sinks.Select(key => ReportOnAsync(new AgentId(ChaosAgents.Sink, key), TalliesAsync)));
        var ledgers = Task.WhenAll(request.Sources.Select(key => ReportOnAsync(new AgentId(ChaosAgents.Ledger, key), TalliesAsync)));
        return new ChaosReport(await sources, await sinks, await ledgers);

        async ValueTask<(string, long?, Tally?, IReadOnlyDictionary<string, Tally>?)> TalliesAsync(AgentId agent, CancellationToken cancellationToken)
        {
            var tallies = await agents.AskAsync<TalliesRequested, Tallies>(agent, new TalliesRequested(), cancellationToken);
            return (tallies.Pod, null, null, tallies.BySource);
        }

        async Task<AgentReport> ReportOnAsync(
            AgentId agent,
            Func<AgentId, CancellationToken, ValueTask<(string Pod, long? Sequence, Tally? Requests, IReadOnlyDictionary<string, Tally>? Tallies)>> read)
        {
            using var cancellation = new CancellationTokenSource(timeout);
            try
            {
                var (pod, sequence, requests, tallies) = await read(agent, cancellation.Token).AsTask().WaitAsync(cancellation.Token);
                var letters = await deadLetters.GetAsync(agent, cancellation.Token).AsTask().WaitAsync(cancellation.Token);
                var first = letters.Count == 0 ? null : $"{letters[0].Kind} {letters[0].Event?.Id}: {letters[0].Reason}";
                return new AgentReport(agent.Key, pod, sequence, requests, tallies, letters.Count, first, Error: null);
            }
            catch (Exception exception)
            {
                return new AgentReport(
                    agent.Key, Pod: null, Sequence: null, Requests: null, Tallies: null, DeadLetters: null, FirstDeadLetter: null, $"{exception.GetType().Name}: {exception.Message}");
            }
        }
    }
}
