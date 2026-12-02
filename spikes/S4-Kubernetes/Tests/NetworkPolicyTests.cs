using Spikes.Kubernetes.Tests.Infrastructure;

namespace Spikes.Kubernetes.Tests;

/// <summary>The network policies: only silos reach the silo and gateway ports, and only silos reach Redis.</summary>
public sealed class NetworkPolicyTests
{
    private static KindCluster Cluster => KindCluster.Instance;

    [Fact(Timeout = 300_000)]
    public async Task APodThatIsNotASiloReachesOnlyTheHttpApi()
    {
        KindCluster.SkipUnlessEnabled();
        var cancellationToken = TestContext.Current.CancellationToken;
        await Cluster.ResetAsync(3, cancellationToken);
        var silo = (await Cluster.SiloPodsAsync(cancellationToken))[0].Ip;
        var redis = await Cluster.KubectlAsync(cancellationToken, "-n", KindCluster.Namespace, "get", "pods", "-l", "app.kubernetes.io/name=redis", "-o", "jsonpath={.items[0].status.podIP}");
        var targets = new[] { $"{silo}:8080", $"{silo}:11111", $"{silo}:30000", $"{redis}:6379" };

        var probe = $"for t in {string.Join(' ', targets)}; do if nc -z -w 3 ${{t%:*}} ${{t#*:}}; then echo \"$t open\"; else echo \"$t blocked\"; fi; done";
        var output = await Cluster.KubectlAsync(cancellationToken, "-n", KindCluster.Namespace, "run", $"probe-{Guid.NewGuid():N}"[..14],
            "--image=busybox:1.37", "--restart=Never", "--rm", "-i", "--quiet", "--pod-running-timeout=3m", "--", "sh", "-c", probe);

        var reached = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Split(' ')).ToDictionary(parts => parts[0], parts => parts[1]);
        Assert.Equal(["open", "blocked", "blocked", "blocked"], targets.Select(target => reached[target]));
        Results.Record("Network policies", $"From a pod that isn't a silo: {string.Join("; ", targets.Select(target => $"{target} {reached[target]}"))}.");
    }
}
