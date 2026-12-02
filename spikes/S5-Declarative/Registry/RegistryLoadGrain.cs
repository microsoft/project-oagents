using System.Diagnostics;
using Orleans.Concurrency;

namespace Spikes.Declarative.Registry;

/// <summary>Load for the registry benchmark: lookups from inside the cluster, as new sessions make them.</summary>
[Alias("oagents.spike.s5.registry-load")]
public interface IRegistryLoadGrain : IGrainWithIntegerKey
{
    /// <summary>Makes <paramref name="count"/> lookups, <paramref name="concurrency"/> at a time, and returns each one's latency in milliseconds.</summary>
    Task<double[]> ResolveManyAsync(string name, int count, int concurrency, bool readOnly);
}

[StatelessWorker]
public sealed class RegistryLoadGrain : Grain, IRegistryLoadGrain
{
    public async Task<double[]> ResolveManyAsync(string name, int count, int concurrency, bool readOnly)
    {
        var registry = GrainFactory.Agent(name);
        var latencies = new double[count];
        var next = -1;
        await Task.WhenAll(Enumerable.Range(0, concurrency).Select(async worker =>
        {
            for (var index = Interlocked.Increment(ref next); index < count; index = Interlocked.Increment(ref next))
            {
                var started = Stopwatch.GetTimestamp();
                var key = $"session-{this.GetPrimaryKeyLong()}-{index}";
                _ = readOnly ? await registry.ResolveAsync(key) : await registry.ResolveExclusiveAsync(key);
                latencies[index] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            }
        }));
        return latencies;
    }
}
