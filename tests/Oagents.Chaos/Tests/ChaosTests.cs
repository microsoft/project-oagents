using Oagents.Chaos.Api;
using Oagents.Chaos.Tests.Infrastructure;

namespace Oagents.Chaos.Tests;

/// <summary>
/// Disrupts the silos while three sources send events to ten sinks and publish them to their ledgers, then checks that
/// every sink and ledger applied every event exactly once, with no dead letters. Graceful disruptions (a rolling update, a
/// scale-in) drain silos; crashes (a killed process, a frozen node) run no shutdown at all.
/// </summary>
public sealed class ChaosTests
{
    /// <summary>Each source numbers 80 events/s for about a minute: 165,000 deliveries in all.</summary>
    private const long Events = 5_000;

    private static readonly ChaosLoad Load = new(Sources: 3, Sinks: 10, BatchSize: 10, IntervalMilliseconds: 125);

    private static ChaosCluster Cluster => ChaosCluster.Instance;

    [Fact(Timeout = 900_000)]
    public async Task WithNothingDisruptedEveryEventTakesEffectOnce()
    {
        ChaosCluster.SkipUnlessEnabled();
        var cancellationToken = TestContext.Current.CancellationToken;
        await Cluster.ResetAsync(3, cancellationToken);
        var run = new ChaosRun(Cluster, Load);
        await run.AdvanceAsync(Events, cancellationToken);
        var outcome = await run.WaitUntilAppliedAsync(Events, TimeSpan.FromMinutes(5), cancellationToken);

        outcome.AssertExactlyOnce();
        Assert.Empty(run.Regressions);
        Results.Record("Nothing disrupted", Summary(run, outcome) + $" Numbering the events took {Results.Seconds(run.Clock.Elapsed)}.");
    }

    [Fact(Timeout = 900_000)]
    public async Task ARollingUpdateLosesAndRepeatsNothing()
    {
        ChaosCluster.SkipUnlessEnabled();
        var cancellationToken = TestContext.Current.CancellationToken;
        await Cluster.ResetAsync(3, cancellationToken);
        var run = new ChaosRun(Cluster, Load);
        var advancing = run.AdvanceAsync(Events, cancellationToken);
        await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);

        var started = run.Clock.Elapsed;
        await Cluster.KubectlAsync(cancellationToken, "-n", ChaosCluster.Namespace, "rollout", "restart", "deploy/silo");
        await Cluster.KubectlAsync(cancellationToken, "-n", ChaosCluster.Namespace, "rollout", "status", "deploy/silo", "--timeout=600s");

        // The rollout reports completion once the new pods are ready; the old ones may still be draining.
        await Cluster.WaitForSteadyStateAsync(3, TimeSpan.FromMinutes(5), cancellationToken);
        var rolledOut = run.Clock.Elapsed;
        await advancing;
        var advanced = run.Clock.Elapsed;
        var outcome = await run.WaitUntilAppliedAsync(Events, TimeSpan.FromMinutes(5), cancellationToken);

        outcome.AssertExactlyOnce();
        Assert.True(rolledOut < advanced, $"The rollout ended at {Results.Seconds(rolledOut)}, after the sources had numbered their events, at {Results.Seconds(advanced)}.");
        Results.Record("Rolling update", Summary(run, outcome) + $" Replacing the 3 silos one at a time, until the last old one had left the cluster, took {Results.Seconds(rolledOut - started)}, all of it under load.");
    }

    [Fact(Timeout = 900_000)]
    public async Task ScalingInDrainsSilosWithoutLosingOrRepeatingAnything()
    {
        ChaosCluster.SkipUnlessEnabled();
        var cancellationToken = TestContext.Current.CancellationToken;
        await Cluster.ResetAsync(5, cancellationToken);
        var run = new ChaosRun(Cluster, Load);
        var advancing = run.AdvanceAsync(Events, cancellationToken);
        await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);

        // Scaling a deployment directly removes every surplus pod at once: three silos drain together.
        var started = run.Clock.Elapsed;
        await Cluster.KubectlAsync(cancellationToken, "-n", ChaosCluster.Namespace, "scale", "deploy/silo", "--replicas=2");
        await Cluster.WaitForSteadyStateAsync(2, TimeSpan.FromMinutes(5), cancellationToken);
        var drained = run.Clock.Elapsed;
        await advancing;
        var advanced = run.Clock.Elapsed;
        var outcome = await run.WaitUntilAppliedAsync(Events, TimeSpan.FromMinutes(5), cancellationToken);

        outcome.AssertExactlyOnce();
        Assert.True(drained < advanced, $"The silos drained at {Results.Seconds(drained)}, after the sources had numbered their events, at {Results.Seconds(advanced)}.");
        Results.Record("Scale-in", Summary(run, outcome) + $" Scaling from 5 silos to 2 drained 3 silos at once in {Results.Seconds(drained - started)}, under load.");
    }

    [Fact(Timeout = 900_000)]
    public async Task ASiloWhoseProcessIsKilledLosesAndRepeatsNothing()
    {
        ChaosCluster.SkipUnlessEnabled();
        var cancellationToken = TestContext.Current.CancellationToken;
        await Cluster.ResetAsync(3, cancellationToken);
        var run = new ChaosRun(Cluster, Load);
        await using var membership = new MembershipWatch(Cluster, run.Clock);
        var advancing = run.AdvanceAsync(Events, cancellationToken);
        await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);

        // The silo of the first source, so that the crash takes a source and its share of sinks and ledgers.
        var hosts = await run.ReportAsync(cancellationToken);
        var pod = await Cluster.SiloPodAsync(PodOf(hosts.Sources, run.Sources[0]), cancellationToken);
        var silo = membership.AddressOf(pod.Name, run.Clock.Elapsed)!;
        var killed = run.Clock.Elapsed;
        await ChaosCluster.KillSiloProcessAsync(pod, cancellationToken);
        await advancing;
        var outcome = await run.WaitUntilAppliedAsync(Events, TimeSpan.FromMinutes(5), cancellationToken);

        outcome.AssertExactlyOnce();
        var dead = membership.FirstSeen(silo, "Dead") - killed;
        var replaced = membership.FirstSeen(pod.Name, "Active", killed) - killed;
        Assert.NotNull(dead);
        Results.Record("Killed silo process", Summary(run, outcome) + Split(outcome, hosts, pod.Name, "killed") +
            $" After SIGKILL, membership declared the silo dead {Results.Seconds(dead)} later; the kubelet restarted the container in the " +
            $"same pod, and its new silo was active after {Results.Seconds(replaced)}.");
    }

    /// <summary>
    /// A frozen node's silo neither answers nor closes its connections. By default Orleans suppresses votes against a
    /// silo it received a message from within <c>MaxProbeTimeout</c> × <c>NumMissedProbesLimit</c> (20 s × 3), so it is
    /// declared dead a minute after it froze. The tuned run shortens that window to 4 s × 3.
    /// </summary>
    [Theory(Timeout = 1_200_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASiloWhoseNodeFreezesLosesAndRepeatsNothingEvenAfterItThaws(bool tunedFailureDetection)
    {
        ChaosCluster.SkipUnlessEnabled();
        var cancellationToken = TestContext.Current.CancellationToken;
        await Cluster.ResetAsync(3, cancellationToken);
        if (tunedFailureDetection)
        {
            await SetSiloEnvironmentAsync(cancellationToken, "Orleans__Membership__ProbeTimeout=00:00:02", "Orleans__Membership__MaxProbeTimeout=00:00:04");
        }

        try
        {
            var run = new ChaosRun(Cluster, Load);
            await using var membership = new MembershipWatch(Cluster, run.Clock);
            var advancing = run.AdvanceAsync(Events, cancellationToken);
            await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);

            var hosts = await run.ReportAsync(cancellationToken);
            var pod = await Cluster.SiloPodAsync(PodOf(hosts.Sources, run.Sources[0]), cancellationToken);
            var silo = membership.AddressOf(pod.Name, run.Clock.Elapsed)!;
            var frozen = run.Clock.Elapsed;
            await ChaosCluster.FreezeNodeAsync(pod.Node, cancellationToken);
            ChaosOutcome outcome;
            try
            {
                await Poll.UntilAsync(() => Task.FromResult(membership.FirstSeen(silo, "Dead") is not null), TimeSpan.FromMinutes(3), cancellationToken);
                await advancing;
                outcome = await run.WaitUntilAppliedAsync(Events, TimeSpan.FromMinutes(5), cancellationToken);
                outcome.AssertExactlyOnce();
            }
            finally
            {
                await ChaosCluster.ThawNodeAsync(pod.Node, CancellationToken.None);
            }

            // The thawed silo runs on for a while before it learns it was declared dead. Journals fence it: every append is
            // conditional on what its writer last read, so its writes fail rather than apply anything a second time.
            var thawed = run.Clock.Elapsed;
            await Cluster.WaitForSteadyStateAsync(3, TimeSpan.FromMinutes(6), cancellationToken);
            var rejoined = run.Clock.Elapsed;
            (await run.WaitUntilAppliedAsync(Events, TimeSpan.FromMinutes(1), cancellationToken)).AssertExactlyOnce();

            var dead = membership.FirstSeen(silo, "Dead") - frozen;
            Results.Record(tunedFailureDetection ? "Frozen node, tuned failure detection" : "Frozen node", Summary(run, outcome) + Split(outcome, hosts, pod.Name, "frozen") +
                $" Membership declared the frozen silo dead {Results.Seconds(dead)} after its node froze. After the node thawed, " +
                $"the cluster was back to 3 active silos in {Results.Seconds(rejoined - thawed)}, and every tally was still exact.");
        }
        finally
        {
            if (tunedFailureDetection)
            {
                await SetSiloEnvironmentAsync(CancellationToken.None, [.. ChaosCluster.FailureDetectionTuning.Select(variable => $"{variable}-")]);
            }
        }
    }

    /// <summary>Sets or (with a trailing <c>-</c>) removes silo environment variables, and waits for the rollout.</summary>
    private static async Task SetSiloEnvironmentAsync(CancellationToken cancellationToken, params string[] variables)
    {
        await Cluster.KubectlAsync(cancellationToken, ["-n", ChaosCluster.Namespace, "set", "env", "deploy/silo", .. variables]);
        await Cluster.KubectlAsync(cancellationToken, "-n", ChaosCluster.Namespace, "rollout", "status", "deploy/silo", "--timeout=300s");
        await Cluster.WaitForSteadyStateAsync(3, TimeSpan.FromMinutes(5), cancellationToken);
    }

    private static string PodOf(AgentReport[] agents, string key) =>
        agents.Single(agent => agent.Key == key).Pod ?? throw new InvalidOperationException($"Agent {key} didn't say where it's active.");

    /// <summary>How the late deliveries split between the sinks on the disrupted silo and the others.</summary>
    private static string Split(ChaosOutcome outcome, ChaosReport hosts, string pod, string disrupted)
    {
        var onPod = hosts.Sinks.Where(sink => sink.Pod == pod).Select(sink => sink.Key).ToHashSet();
        return $" Of the late deliveries, {outcome.LateFor(onPod.Contains):N0} went to the {onPod.Count} sinks on the {disrupted} " +
            $"silo and {outcome.LateFor(sink => !onPod.Contains(sink)):N0} to the {hosts.Sinks.Length - onPod.Count} on the others.";
    }

    private static string Summary(ChaosRun run, ChaosOutcome outcome) =>
        $"{outcome.Deliveries:N0} deliveries were each applied exactly once, with no dead letters. The slowest took " +
        $"{outcome.MaxLatencyMilliseconds / 1000:F1} s from the source's turn to the receiver's, and {outcome.Late:N0} took over 1 s. " +
        $"The driver made {run.Failures.Count} failed calls again; the longest a source went without progress was {Results.Seconds(run.LongestStall)}." +
        (run.Failures.Count == 0 ? "" : $" First failure: {run.Failures.First()}.") +
        (run.Regressions.Count == 0 ? "" : $" A source answered with a lower number than before {run.Regressions.Count} times, first {run.Regressions.First()}, and caught up on its own.");
}
