using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Oagents.Chaos.Api;
using Oagents.Chaos.Hosting;

namespace Oagents.Chaos.Tests.Infrastructure;

/// <summary>
/// The cluster that <c>scripts/up.sh</c> creates: kubectl with the chaos test's own kubeconfig, the silos' API on
/// localhost:30180, and docker for the kind nodes. Scenarios share it, so each one starts from <see cref="ResetAsync"/>.
/// </summary>
public sealed class ChaosCluster
{
    public const string Namespace = "oagents";
    public const string SiloSelector = "app.kubernetes.io/name=oagents-silo";

    /// <summary>The silos' environment variables that tune failure detection, which a scenario sets and takes away again.</summary>
    public static readonly string[] FailureDetectionTuning = ["Orleans__Membership__ProbeTimeout", "Orleans__Membership__MaxProbeTimeout"];

    private ChaosCluster()
    {
        Root = FindRoot();
        Kubeconfig = Environment.GetEnvironmentVariable("OAGENTS_CHAOS_KUBECONFIG") ?? Path.Combine(Root, ".kubeconfig");
    }

    public static ChaosCluster Instance { get; } = new();

    /// <summary>The API's JSON contracts.</summary>
    public static JsonSerializerOptions Json => ChaosJsonContext.Default.Options;

    /// <summary>The chaos test's folder, <c>tests/Oagents.Chaos</c>.</summary>
    public string Root { get; }

    public string Kubeconfig { get; }

    /// <summary>The silos' API through the NodePort: kube-proxy picks a ready pod for each connection.</summary>
    public HttpClient Silos { get; } = new() { BaseAddress = new("http://localhost:30180/"), Timeout = Timeout.InfiniteTimeSpan };

    public static void SkipUnlessEnabled() => Assert.SkipUnless(
        Environment.GetEnvironmentVariable("OAGENTS_CHAOS") == "1",
        "The chaos scenarios run with OAGENTS_CHAOS=1, against the cluster that tests/Oagents.Chaos/scripts/up.sh creates.");

    public Task<string> KubectlAsync(CancellationToken cancellationToken, params string[] arguments) =>
        RunAsync("kubectl", ["--kubeconfig", Kubeconfig, .. arguments], cancellationToken);

    public static Task<string> DockerAsync(CancellationToken cancellationToken, params string[] arguments) => RunAsync("docker", arguments, cancellationToken);

    /// <summary>The silo pods, including any that are terminating.</summary>
    public async Task<SiloPod[]> SiloPodsAsync(CancellationToken cancellationToken)
    {
        var pods = JsonNode.Parse(await KubectlAsync(cancellationToken, "-n", Namespace, "get", "pods", "-l", SiloSelector, "-o", "json"))!;
        return [.. pods["items"]!.AsArray().Select(pod => new SiloPod(
            pod!["metadata"]!["name"]!.GetValue<string>(),
            pod["spec"]!["nodeName"]?.GetValue<string>() ?? "",
            pod["status"]!["podIP"]?.GetValue<string>() ?? "",
            pod["status"]!["conditions"]?.AsArray().Any(condition =>
                condition!["type"]!.GetValue<string>() == "Ready" && condition["status"]!.GetValue<string>() == "True") ?? false,
            pod["metadata"]!["deletionTimestamp"] is not null))];
    }

    public async Task<SiloPod> SiloPodAsync(string name, CancellationToken cancellationToken) =>
        (await SiloPodsAsync(cancellationToken)).Single(pod => pod.Name == name);

    public async Task<DeploymentState> SiloDeploymentAsync(CancellationToken cancellationToken)
    {
        var deployment = JsonNode.Parse(await KubectlAsync(cancellationToken, "-n", Namespace, "get", "deploy", "silo", "-o", "json"))!;
        return new(
            deployment["spec"]!["replicas"]?.GetValue<int>() ?? 0,
            deployment["status"]!["replicas"]?.GetValue<int>() ?? 0,
            deployment["status"]!["readyReplicas"]?.GetValue<int>() ?? 0,
            deployment["status"]!["updatedReplicas"]?.GetValue<int>() ?? 0);
    }

    /// <summary>The names of the environment variables that the silos' pod template sets.</summary>
    public async Task<string[]> SiloEnvironmentAsync(CancellationToken cancellationToken) =>
        (await KubectlAsync(cancellationToken, "-n", Namespace, "get", "deploy", "silo", "-o", "jsonpath={.spec.template.spec.containers[0].env[*].name}"))
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);

    public async Task<string[]> SiloNodesAsync(CancellationToken cancellationToken) =>
        (await KubectlAsync(cancellationToken, "get", "nodes", "-l", "oagents.io/pool=silos", "-o", "jsonpath={.items[*].metadata.name}"))
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>The membership table, as a silo reads it.</summary>
    public async Task<Member[]> MembershipAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        return (await Silos.GetFromJsonAsync<Member[]>("chaos/cluster", Json, timeout.Token))!;
    }

    /// <summary>
    /// Waits until the deployment has exactly <paramref name="silos"/> pods, all updated and ready, and membership lists
    /// each of them as active and no other silo as active.
    /// </summary>
    public Task WaitForSteadyStateAsync(int silos, TimeSpan timeout, CancellationToken cancellationToken) => Poll.UntilAsync(async () =>
    {
        var deployment = await SiloDeploymentAsync(cancellationToken);
        var pods = await SiloPodsAsync(cancellationToken);
        if (deployment != new DeploymentState(silos, silos, silos, silos) || pods.Length != silos || pods.Any(pod => pod.Terminating || !pod.Ready))
        {
            return false;
        }

        var active = (await MembershipAsync(cancellationToken)).Where(member => member.Status == "Active").Select(member => member.Pod);
        return active.ToHashSet().SetEquals(pods.Select(pod => pod.Name));
    }, timeout, cancellationToken, TimeSpan.FromSeconds(1));

    /// <summary>
    /// Thaws every silo node, takes away failure-detection tuning that a scenario left, and scales the silos to
    /// <paramref name="silos"/>.
    /// </summary>
    public async Task ResetAsync(int silos, CancellationToken cancellationToken)
    {
        foreach (var node in await SiloNodesAsync(cancellationToken))
        {
            if (await DockerAsync(cancellationToken, "inspect", "-f", "{{.State.Paused}}", node) == "true")
            {
                await ThawNodeAsync(node, cancellationToken);
            }
        }

        var tuning = (await SiloEnvironmentAsync(cancellationToken)).Intersect(FailureDetectionTuning).ToArray();
        if (tuning.Length > 0)
        {
            await KubectlAsync(cancellationToken, ["-n", Namespace, "set", "env", "deploy/silo", .. tuning.Select(variable => $"{variable}-")]);
        }

        await KubectlAsync(cancellationToken, "-n", Namespace, "scale", "deploy/silo", $"--replicas={silos}");
        await WaitForSteadyStateAsync(silos, TimeSpan.FromMinutes(6), cancellationToken);
    }

    /// <summary>
    /// Kills the silo process of <paramref name="pod"/> with SIGKILL from its node, as a crash would: nothing of its
    /// shutdown runs. The kubelet then restarts the container in the same pod, with the same IP address.
    /// </summary>
    public static async Task KillSiloProcessAsync(SiloPod pod, CancellationToken cancellationToken)
    {
        var container = await DockerAsync(cancellationToken, "exec", pod.Node, "crictl", "ps", "--name", "silo", "--label", $"io.kubernetes.pod.name={pod.Name}", "-q");
        var pid = await DockerAsync(cancellationToken, "exec", pod.Node, "crictl", "inspect", "--output", "go-template", "--template", "{{.info.pid}}", container);
        await DockerAsync(cancellationToken, "exec", pod.Node, "sh", "-c", $"kill -9 {pid}");
    }

    /// <summary>Freezes a kind node, as a machine that hangs or drops off the network: its pods neither answer nor close connections.</summary>
    public static Task FreezeNodeAsync(string node, CancellationToken cancellationToken) => DockerAsync(cancellationToken, "pause", node);

    public static Task ThawNodeAsync(string node, CancellationToken cancellationToken) => DockerAsync(cancellationToken, "unpause", node);

    private static async Task<string> RunAsync(string file, string[] arguments, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException($"{file} didn't start.");
        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        return process.ExitCode == 0
            ? (await output).Trim()
            : throw new InvalidOperationException($"{file} {string.Join(' ', arguments)} exited with {process.ExitCode}: {(await error).Trim()}");
    }

    private static string FindRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "deploy", "kind.yaml")) && Directory.Exists(Path.Combine(directory.FullName, "Silo")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("The chaos test's folder, which holds deploy/kind.yaml, isn't above the test assembly.");
    }
}

public sealed record SiloPod(string Name, string Node, string Ip, bool Ready, bool Terminating);

public sealed record DeploymentState(int Desired, int Replicas, int Ready, int Updated);
