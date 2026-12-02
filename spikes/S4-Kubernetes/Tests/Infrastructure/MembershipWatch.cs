using System.Collections.Concurrent;
using System.Diagnostics;

namespace Spikes.Kubernetes.Tests.Infrastructure;

/// <summary>
/// Polls the membership table in the background and records when each silo first had each status, on a scenario's
/// clock. Polling reads the table only; it activates no grain, so it doesn't hasten recovery.
/// </summary>
public sealed class MembershipWatch : IAsyncDisposable
{
    private readonly ConcurrentDictionary<(string Address, string Status), TimeSpan> _firstSeen = new();
    private readonly ConcurrentDictionary<string, string> _pods = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _watching;

    public MembershipWatch(KindCluster cluster, Stopwatch clock)
    {
        _watching = WatchAsync(cluster, clock, _stop.Token);
    }

    /// <summary>When a silo of <paramref name="pod"/> was first seen with <paramref name="status"/>, after <paramref name="after"/>.</summary>
    public TimeSpan? FirstSeen(string pod, string status, TimeSpan after) => _firstSeen
        .Where(entry => entry.Key.Status == status && _pods.GetValueOrDefault(entry.Key.Address) == pod && entry.Value >= after)
        .Select(entry => (TimeSpan?)entry.Value)
        .Min();

    /// <summary>When the silo at <paramref name="address"/> was first seen with <paramref name="status"/>.</summary>
    public TimeSpan? FirstSeen(string address, string status) => _firstSeen.TryGetValue((address, status), out var at) ? at : null;

    /// <summary>The active silo of <paramref name="pod"/> before <paramref name="before"/>: its address.</summary>
    public string? AddressOf(string pod, TimeSpan before) => _firstSeen
        .Where(entry => entry.Key.Status == "Active" && entry.Value <= before && _pods.GetValueOrDefault(entry.Key.Address) == pod)
        .OrderByDescending(entry => entry.Value)
        .Select(entry => entry.Key.Address)
        .FirstOrDefault();

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _watching.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _stop.Dispose();
    }

    private async Task WatchAsync(KindCluster cluster, Stopwatch clock, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                foreach (var member in await cluster.MembershipAsync(cancellationToken))
                {
                    _pods[member.Address] = member.Pod;
                    _firstSeen.TryAdd((member.Address, member.Status), clock.Elapsed);
                }
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is HttpRequestException or OperationCanceledException)
            {
                // The request reached a silo that is gone; the next poll picks another connection.
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }
}
