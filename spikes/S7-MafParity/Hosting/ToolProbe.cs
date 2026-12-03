using System.Collections.Concurrent;

namespace Spikes.MafParity.Hosting;

/// <summary>
/// The spike's test seam inside durable tools, as spike S1's tools had one: named points that a tool's call passes in its
/// steps. A test holds a call's first pass of a point to crash a silo there, between the tool's durable operations, and
/// counts the passes, which a replay repeats only for a step that the crash interrupted.
/// </summary>
/// <remarks>Every silo gets the same instance, so its records survive a silo crash.</remarks>
public sealed class ToolProbe
{
    private readonly ConcurrentDictionary<(string Call, string Point), Hold> _holds = new();
    private readonly ConcurrentDictionary<(string Call, string Point), ConcurrentQueue<string>> _passes = new();

    /// <summary>Holds the first pass of <paramref name="point"/> by the call <paramref name="call"/> until the hold is released.</summary>
    public Hold HoldFirstPass(string call, string point) => _holds.GetOrAdd((call, point), static _ => new Hold());

    /// <summary>What each pass of a point reported, in order.</summary>
    public IReadOnlyList<string> Passes(string call, string point) =>
        _passes.TryGetValue((call, point), out var passes) ? [.. passes] : [];

    /// <summary>Passes a point, reporting <paramref name="detail"/>; the first pass waits if a test holds it.</summary>
    public async Task PassAsync(string call, string point, string detail, CancellationToken cancellationToken)
    {
        var passes = _passes.GetOrAdd((call, point), static _ => new());
        passes.Enqueue(detail);
        if (passes.Count == 1 && _holds.TryGetValue((call, point), out var hold))
        {
            await hold.WaitAsync(cancellationToken);
        }
    }

    public void ReleaseAll()
    {
        foreach (var hold in _holds.Values)
        {
            hold.Release();
        }
    }
}
