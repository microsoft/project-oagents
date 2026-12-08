using System.Globalization;
using System.Net;

namespace Oagents.Chaos.Hosting;

/// <summary>
/// The silo's settings, from environment variables. Kubernetes passes the pod's identity through the downward API, so the
/// silo needs no service-account token and no access to the Kubernetes API. Outside Kubernetes the defaults run one silo
/// on localhost against a local Redis.
/// </summary>
public sealed record ChaosSettings
{
    /// <summary>The pod's name, which is also the silo's name in membership.</summary>
    public required string PodName { get; init; }

    /// <summary>The pod's IP address, which the silo advertises: silos talk pod IP to pod IP, never through a Service.</summary>
    public required IPAddress PodIp { get; init; }

    public required string ClusterId { get; init; }

    public required string ServiceId { get; init; }

    /// <summary>The Redis which holds membership, every journal and the Durable Jobs shards.</summary>
    public required string Redis { get; init; }

    public int SiloPort { get; init; } = 11111;

    public int GatewayPort { get; init; } = 30000;

    /// <summary>How long a stopping silo may take to drain; the pod's grace period must exceed it.</summary>
    public TimeSpan ShutdownTimeout { get; init; } = TimeSpan.FromSeconds(120);

    /// <summary>
    /// The journal length at which an agent's journal is replaced by a snapshot. Redis holds each journal in memory as one
    /// string, and the provider's default, 128 MB, lets every agent's journal grow that large.
    /// </summary>
    public long JournalCompactionBytes { get; init; } = 1024 * 1024;

    public static ChaosSettings From(IConfiguration configuration) => new()
    {
        PodName = configuration["POD_NAME"] ?? Environment.MachineName,
        PodIp = IPAddress.Parse(configuration["POD_IP"] ?? "127.0.0.1"),
        ClusterId = configuration["ORLEANS_CLUSTER_ID"] ?? "oagents-chaos-local",
        ServiceId = configuration["ORLEANS_SERVICE_ID"] ?? "oagents-chaos",
        Redis = configuration["REDIS_CONNECTION"] ?? "localhost:6379",
        ShutdownTimeout = double.TryParse(configuration["SHUTDOWN_TIMEOUT_SECONDS"], CultureInfo.InvariantCulture, out var seconds)
            ? TimeSpan.FromSeconds(seconds)
            : TimeSpan.FromSeconds(120),
        JournalCompactionBytes = long.TryParse(configuration["JOURNAL_COMPACTION_BYTES"], CultureInfo.InvariantCulture, out var compaction)
            ? compaction
            : 1024 * 1024,
    };
}
