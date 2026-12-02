using Spikes.Kubernetes.Tests.Infrastructure;

namespace Spikes.Kubernetes.Tests;

/// <summary>
/// Disrupts the silos while three publishers fan events out to ten subscribers, then checks that every subscriber
/// applied every event exactly once. Graceful disruptions (a rolling update, a scale-in) drain silos; crashes (a killed
/// process, a frozen node) run no shutdown at all.
/// </summary>
public sealed class DisruptionTests
{
    /// <summary>Each publisher publishes about 80 events/s for about a minute: 150,000 deliveries in all.</summary>
    private const long Events = 5_000;

    private static readonly FanOutLoad Load = new(Publishers: 3, Subscribers: 10, IntervalMilliseconds: 10, BatchSize: 200);

    private static KindCluster Cluster => KindCluster.Instance;

    [Fact(Timeout = 900_000)]
    public async Task ARollingUpdateLosesAndRepeatsNothing()
    {
        KindCluster.SkipUnlessEnabled();
        var cancellationToken = TestContext.Current.CancellationToken;
        await Cluster.ResetAsync(3, cancellationToken);
        var run = new FanOutRun(Cluster, Load);
        var publishing = run.PublishAsync(Events, cancellationToken);
        await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);

        var started = run.Clock.Elapsed;
        await Cluster.KubectlAsync(cancellationToken, "-n", KindCluster.Namespace, "rollout", "restart", "deploy/silo");
        await Cluster.KubectlAsync(cancellationToken, "-n", KindCluster.Namespace, "rollout", "status", "deploy/silo", "--timeout=600s");

        // The rollout reports completion once the new pods are ready; the old ones may still be draining.
        await Cluster.WaitForSteadyStateAsync(3, TimeSpan.FromMinutes(5), cancellationToken);
        var rolledOut = run.Clock.Elapsed;
        await publishing;
        var published = run.Clock.Elapsed;
        var outcome = await run.WaitUntilAppliedAsync(TimeSpan.FromMinutes(5), cancellationToken);

        outcome.AssertExactlyOnce();
        Assert.True(rolledOut < published, $"The rollout ended at {Results.Seconds(rolledOut)}, after publishing ended at {Results.Seconds(published)}.");
        Results.Record("Rolling update", Summary(run, outcome) + $" Replacing the 3 silos one at a time, until the last old one had left the cluster, took {Results.Seconds(rolledOut - started)}, all of it under load.");
    }

    [Fact(Timeout = 900_000)]
    public async Task ScalingInDrainsSilosWithoutLosingOrRepeatingAnything()
    {
        KindCluster.SkipUnlessEnabled();
        var cancellationToken = TestContext.Current.CancellationToken;
        await Cluster.ResetAsync(5, cancellationToken);
        var run = new FanOutRun(Cluster, Load);
        var publishing = run.PublishAsync(Events, cancellationToken);
        await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);

        // Scaling a deployment directly removes every surplus pod at once: three silos drain together.
        var started = run.Clock.Elapsed;
        await Cluster.KubectlAsync(cancellationToken, "-n", KindCluster.Namespace, "scale", "deploy/silo", "--replicas=2");
        await Cluster.WaitForSteadyStateAsync(2, TimeSpan.FromMinutes(5), cancellationToken);
        var drained = run.Clock.Elapsed;
        await publishing;
        var published = run.Clock.Elapsed;
        var outcome = await run.WaitUntilAppliedAsync(TimeSpan.FromMinutes(5), cancellationToken);

        outcome.AssertExactlyOnce();
        Assert.True(drained < published, $"The silos drained at {Results.Seconds(drained)}, after publishing ended at {Results.Seconds(published)}.");
        Results.Record("Scale-in", Summary(run, outcome) + $" Scaling from 5 silos to 2 drained 3 silos at once in {Results.Seconds(drained - started)}, under load.");
    }

    [Fact(Timeout = 900_000)]
    public async Task ASiloWhoseProcessIsKilledLosesAndRepeatsNothing()
    {
        KindCluster.SkipUnlessEnabled();
        var cancellationToken = TestContext.Current.CancellationToken;
        await Cluster.ResetAsync(3, cancellationToken);
        var run = new FanOutRun(Cluster, Load);
        await using var membership = new MembershipWatch(Cluster, run.Clock);
        var publishing = run.PublishAsync(Events, cancellationToken);
        await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);

        // The silo of the first publisher, so the crash takes a publisher and its share of subscribers.
        var pod = await Cluster.SiloPodAsync((await Cluster.LocateAsync("publisher", run.Publishers[0], cancellationToken))!, cancellationToken);
        var silo = membership.AddressOf(pod.Name, run.Clock.Elapsed)!;
        var hosts = await run.LocateSubscribersAsync(cancellationToken);
        var killed = run.Clock.Elapsed;
        await KindCluster.KillSiloProcessAsync(pod, cancellationToken);
        await publishing;
        var outcome = await run.WaitUntilAppliedAsync(TimeSpan.FromMinutes(5), cancellationToken);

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
        KindCluster.SkipUnlessEnabled();
        var cancellationToken = TestContext.Current.CancellationToken;
        await Cluster.ResetAsync(3, cancellationToken);
        if (tunedFailureDetection)
        {
            await SetSiloEnvironmentAsync(cancellationToken, "Orleans__Membership__ProbeTimeout=00:00:02", "Orleans__Membership__MaxProbeTimeout=00:00:04");
        }

        try
        {
            var run = new FanOutRun(Cluster, Load);
            await using var membership = new MembershipWatch(Cluster, run.Clock);
            var publishing = run.PublishAsync(Events, cancellationToken);
            await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);

            var pod = await Cluster.SiloPodAsync((await Cluster.LocateAsync("publisher", run.Publishers[0], cancellationToken))!, cancellationToken);
            var silo = membership.AddressOf(pod.Name, run.Clock.Elapsed)!;
            var hosts = await run.LocateSubscribersAsync(cancellationToken);
            var frozen = run.Clock.Elapsed;
            await KindCluster.FreezeNodeAsync(pod.Node, cancellationToken);
            FanOutOutcome outcome;
            try
            {
                await Poll.UntilAsync(() => Task.FromResult(membership.FirstSeen(silo, "Dead") is not null), TimeSpan.FromMinutes(3), cancellationToken);
                await publishing;
                outcome = await run.WaitUntilAppliedAsync(TimeSpan.FromMinutes(5), cancellationToken);
                outcome.AssertExactlyOnce();
            }
            finally
            {
                await KindCluster.ThawNodeAsync(pod.Node, CancellationToken.None);
            }

            // The thawed silo runs on for a while before it learns it was declared dead. Journals fence it: every append is
            // conditional on what its writer last read, so its writes fail rather than apply anything a second time.
            var thawed = run.Clock.Elapsed;
            await Cluster.WaitForSteadyStateAsync(3, TimeSpan.FromMinutes(6), cancellationToken);
            var rejoined = run.Clock.Elapsed;
            (await run.WaitUntilAppliedAsync(TimeSpan.FromMinutes(1), cancellationToken)).AssertExactlyOnce();

            var dead = membership.FirstSeen(silo, "Dead") - frozen;
            Results.Record(tunedFailureDetection ? "Frozen node, tuned failure detection" : "Frozen node", Summary(run, outcome) + Split(outcome, hosts, pod.Name, "frozen") +
                $" Membership declared the frozen silo dead {Results.Seconds(dead)} after its node froze. After the node thawed, " +
                $"the cluster was back to 3 active silos in {Results.Seconds(rejoined - thawed)}, and every tally was still exact.");
        }
        finally
        {
            if (tunedFailureDetection)
            {
                await SetSiloEnvironmentAsync(CancellationToken.None, "Orleans__Membership__ProbeTimeout-", "Orleans__Membership__MaxProbeTimeout-");
            }
        }
    }

    /// <summary>Sets or (with a trailing <c>-</c>) removes silo environment variables, and waits for the rollout.</summary>
    private static async Task SetSiloEnvironmentAsync(CancellationToken cancellationToken, params string[] variables)
    {
        await Cluster.KubectlAsync(cancellationToken, ["-n", KindCluster.Namespace, "set", "env", "deploy/silo", .. variables]);
        await Cluster.KubectlAsync(cancellationToken, "-n", KindCluster.Namespace, "rollout", "status", "deploy/silo", "--timeout=300s");
        await Cluster.WaitForSteadyStateAsync(3, TimeSpan.FromMinutes(5), cancellationToken);
    }

    /// <summary>How the late deliveries split between the subscribers on the disrupted silo and the others.</summary>
    private static string Split(FanOutOutcome outcome, Dictionary<string, string?> hosts, string pod, string disrupted)
    {
        var onPod = hosts.Count(host => host.Value == pod);
        return $" Of the late deliveries, {outcome.LateFor(subscriber => hosts[subscriber] == pod):N0} went to the {onPod} subscribers on the {disrupted} " +
            $"silo and {outcome.LateFor(subscriber => hosts[subscriber] != pod):N0} to the {hosts.Count - onPod} on the others.";
    }

    private static string Summary(FanOutRun run, FanOutOutcome outcome) =>
        $"{run.Deliveries:N0} deliveries were each applied exactly once. The slowest took {outcome.MaxLatencyMilliseconds / 1000:F1} s from " +
        $"publish to apply, and {outcome.Late:N0} took over 1 s. The driver retried {run.Failures.Count} publish calls; the longest " +
        $"a publisher went without progress was {Results.Seconds(run.LongestStall)}." +
        (run.Failures.Count == 0 ? "" : $" First failure: {run.Failures.First()}.");
}
