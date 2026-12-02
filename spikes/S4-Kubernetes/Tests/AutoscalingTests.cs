using System.Diagnostics;
using System.Text;
using Spikes.Kubernetes.Tests.Infrastructure;

namespace Spikes.Kubernetes.Tests;

/// <summary>KEDA scales the silos on their inbox backlog, which Prometheus holds, and scales them back in one pod at a time.</summary>
public sealed class AutoscalingTests
{
    /// <summary>The ScaledObject's query: live pods' inbox depth, summed.</summary>
    private const string Backlog = "sum(last_over_time(orleans_messaging_inbox_depth[15s])) or vector(0)";

    private static KindCluster Cluster => KindCluster.Instance;

    [Fact(Timeout = 1_800_000)]
    public async Task KedaScalesOutOnInboxBacklogAndBackInOnePodAtATime()
    {
        KindCluster.SkipUnlessEnabled();
        var cancellationToken = TestContext.Current.CancellationToken;
        await Cluster.ResetAsync(2, cancellationToken);
        try
        {
            await Cluster.KubectlAsync(cancellationToken, "apply", "-f", Path.Combine(Cluster.Root, "deploy", "keda", "scaledobject.yaml"));
            await Poll.UntilAsync(async () => (await Cluster.KubectlAsync(cancellationToken, "-n", KindCluster.Namespace, "get", "hpa", "-o", "name")).Length > 0,
                TimeSpan.FromMinutes(2), cancellationToken);

            // A burst the subscribers can't keep up with: each receives 150 events/s and applies about 50/s (20 ms of work each).
            var burst = new FanOutRun(Cluster, new FanOutLoad(Publishers: 3, Subscribers: 20, IntervalMilliseconds: 20, BatchSize: 100) { WorkMilliseconds = 20 });

            // A trickle well within capacity, which goes on while the silos scale back in, so they drain under load.
            var trickle = new FanOutRun(Cluster, new FanOutLoad(Publishers: 3, Subscribers: 10, IntervalMilliseconds: 100, BatchSize: 20));
            var timeline = new List<Sample>();
            using var stop = new CancellationTokenSource();
            var sampling = SampleAsync(timeline, burst.Clock, stop.Token);
            var trickling = trickle.PublishAsync(long.MaxValue, cancellationToken, stop.Token);
            await burst.PublishAsync(1_500, cancellationToken);
            var burstEnded = burst.Clock.Elapsed;

            await Poll.UntilAsync(() => Task.FromResult(timeline.Count > 0 && timeline.Max(sample => sample.Desired) >= 4), TimeSpan.FromMinutes(3), cancellationToken);

            // Where the backlog is: an activation stays on its silo, so the burst's subscribers stay where they were activated.
            await Poll.UntilAsync(async () => (await Cluster.SiloDeploymentAsync(cancellationToken)).Ready >= 4, TimeSpan.FromMinutes(3), cancellationToken);
            var hosts = (await burst.LocateSubscribersAsync(cancellationToken)).Values.Distinct().Count();
            var silos = (await Cluster.SiloDeploymentAsync(cancellationToken)).Ready;
            await Poll.UntilAsync(async () =>
            {
                var deployment = await Cluster.SiloDeploymentAsync(cancellationToken);
                return deployment == new DeploymentState(2, 2, 2, 2) && timeline.Max(sample => sample.Desired) >= 4;
            }, TimeSpan.FromMinutes(15), cancellationToken, TimeSpan.FromSeconds(5));
            await stop.CancelAsync();
            await Task.WhenAll(sampling, trickling);

            (await burst.WaitUntilAppliedAsync(TimeSpan.FromMinutes(5), cancellationToken)).AssertExactlyOnce();
            (await trickle.WaitUntilAppliedAsync(TimeSpan.FromMinutes(5), cancellationToken)).AssertExactlyOnce();

            // Scale-in removed one pod at a time, a minute apart.
            var decreases = timeline.Zip(timeline.Skip(1)).Where(pair => pair.Second.Desired < pair.First.Desired).ToList();
            Assert.All(decreases, pair => Assert.Equal(1, pair.First.Desired - pair.Second.Desired));
            Assert.All(decreases.Zip(decreases.Skip(1)), pair => Assert.True(pair.Second.Second.At - pair.First.Second.At >= TimeSpan.FromSeconds(55)));
            var drained = timeline.First(sample => sample.At > burstEnded && sample.Backlog < 100).At;
            var peak = timeline.MaxBy(sample => sample.Backlog)!;
            var drainRate = peak.Backlog / (drained - peak.At).TotalSeconds;
            Results.Record("KEDA autoscaling",
                $"The burst's backlog peaked at {timeline.Max(sample => sample.Backlog):N0} messages; KEDA scaled the silos from 2 to {timeline.Max(sample => sample.Desired)} " +
                $"({Results.Seconds(timeline.First(sample => sample.Desired > 2).At)} after the burst started). With {silos} silos ready, the burst's 20 subscribers were active " +
                $"on {hosts} of them: the new silos took none of the backlog, which drained at {drainRate:N0} messages/s, the subscribers' own pace, and was gone " +
                $"{Results.Seconds(drained - burstEnded)} after the burst ended. The silos then scaled back to 2 one pod at a time, {decreases.Count} steps. " +
                $"{burst.Deliveries:N0} burst and {trickle.Deliveries:N0} trickle deliveries were each applied exactly once.\n\n{Describe(timeline)}");
        }
        finally
        {
            await Cluster.ResetAsync(3, CancellationToken.None);
        }
    }

    private static async Task SampleAsync(List<Sample> timeline, Stopwatch clock, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var deployment = await Cluster.SiloDeploymentAsync(stop);
                var backlog = await Cluster.QueryAsync(Backlog, stop);
                lock (timeline)
                {
                    timeline.Add(new Sample(clock.Elapsed, deployment.Desired, deployment.Ready, backlog));
                }
            }
            catch (Exception exception) when (!stop.IsCancellationRequested && exception is InvalidOperationException or HttpRequestException)
            {
                // A sample is missed; the next one follows.
            }

            await Task.Delay(TimeSpan.FromSeconds(5), stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>The samples at which the replica count changed, and the backlog's peak.</summary>
    private static string Describe(List<Sample> timeline)
    {
        var text = new StringBuilder("| Time | Desired replicas | Ready | Inbox backlog |\n|--:|--:|--:|--:|\n");
        Sample? previous = null;
        var peak = timeline.MaxBy(sample => sample.Backlog);
        foreach (var sample in timeline)
        {
            if (previous is null || sample.Desired != previous.Desired || sample.Ready != previous.Ready || sample == peak)
            {
                text.Append($"| {sample.At.TotalSeconds:F0} s | {sample.Desired} | {sample.Ready} | {sample.Backlog:N0} |\n");
            }

            previous = sample;
        }

        return text.ToString();
    }

    private sealed record Sample(TimeSpan At, int Desired, int Ready, double Backlog);
}
