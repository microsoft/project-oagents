using System.Collections.Concurrent;
using System.Diagnostics;

namespace Spikes.Streaming.Hosting;

/// <summary>What the silos and the gateway observe. Every component of the in-process cluster shares one instance.</summary>
public sealed class StreamProbe
{
    private readonly ConcurrentDictionary<(string TurnId, int Index), long> _produced = new();
    private readonly ConcurrentQueue<(long At, string Reason)> _reattachments = new();
    private int _activeReaders;
    private int _readersStarted;

    /// <summary>Grain-side readers of conversation logs which are still open.</summary>
    public int ActiveReaders => Volatile.Read(ref _activeReaders);

    public int ReadersStarted => Volatile.Read(ref _readersStarted);

    /// <summary>Why the gateway read a conversation again: a read failed, ended unsealed, or fell silent.</summary>
    public string[] Reattachments => [.. _reattachments.Select(reattachment => reattachment.Reason)];

    /// <summary>When the gateway read a conversation again, as <see cref="Stopwatch"/> timestamps.</summary>
    public long[] ReattachedAt => [.. _reattachments.Select(reattachment => reattachment.At)];

    public void Produced(string turnId, int index) => _produced[(turnId, index)] = Stopwatch.GetTimestamp();

    /// <summary>When the model produced a fragment, as a <see cref="Stopwatch"/> timestamp; the process shares the clock.</summary>
    public long ProducedAt(string turnId, int index) => _produced.TryGetValue((turnId, index), out var timestamp)
        ? timestamp
        : throw new InvalidOperationException($"Fragment {index} of {turnId} was never produced.");

    public void ReaderStarted()
    {
        Interlocked.Increment(ref _readersStarted);
        Interlocked.Increment(ref _activeReaders);
    }

    public void ReaderEnded() => Interlocked.Decrement(ref _activeReaders);

    public void Reattached(string reason) => _reattachments.Enqueue((Stopwatch.GetTimestamp(), reason));

    public void Reset()
    {
        _produced.Clear();
        _reattachments.Clear();
        Volatile.Write(ref _readersStarted, 0);
    }
}
