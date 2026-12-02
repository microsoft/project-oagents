using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Spikes.Kubernetes.Hosting;

/// <summary>
/// The pod is ready while its silo is an active cluster member and isn't stopping. A rolling update replaces a pod only
/// once its successor is ready, so a new silo has joined the cluster before an old one leaves.
/// </summary>
public sealed class SiloReadiness(ISiloStatusOracle silo, IHostApplicationLifetime lifetime) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult(silo.CurrentStatus == SiloStatus.Active && !lifetime.ApplicationStopping.IsCancellationRequested
            ? HealthCheckResult.Healthy()
            : HealthCheckResult.Unhealthy($"The silo is {silo.CurrentStatus}."));
}
