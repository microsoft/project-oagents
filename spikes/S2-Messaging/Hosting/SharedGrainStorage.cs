using Orleans.Serialization;
using Orleans.Storage;

namespace Spikes.Messaging.Hosting;

/// <summary>
/// Grain state which every silo of an in-process cluster shares, as they would share a database, so stream
/// subscriptions (the PubSub store) survive a silo crash. Memory grain storage lives in grains, which die with their silo.
/// </summary>
public sealed class SharedGrainStore
{
    private readonly Dictionary<(string StateName, GrainId GrainId), (byte[] Data, string ETag)> _entries = [];
    private readonly Lock _lock = new();

    public bool TryRead(string stateName, GrainId grainId, out byte[] data, out string etag)
    {
        lock (_lock)
        {
            var found = _entries.TryGetValue((stateName, grainId), out var entry);
            (data, etag) = entry;
            return found;
        }
    }

    public string Write(string stateName, GrainId grainId, byte[] data, string? expectedETag)
    {
        lock (_lock)
        {
            ThrowIfStale(stateName, grainId, expectedETag);
            var etag = Guid.NewGuid().ToString("N");
            _entries[(stateName, grainId)] = (data, etag);
            return etag;
        }
    }

    public void Clear(string stateName, GrainId grainId, string? expectedETag)
    {
        lock (_lock)
        {
            ThrowIfStale(stateName, grainId, expectedETag);
            _entries.Remove((stateName, grainId));
        }
    }

    private void ThrowIfStale(string stateName, GrainId grainId, string? expectedETag)
    {
        var current = _entries.TryGetValue((stateName, grainId), out var entry) ? entry.ETag : null;
        if (current != expectedETag)
        {
            throw new InconsistentStateException($"Stale write to {stateName} of {grainId}.", current, expectedETag);
        }
    }
}

/// <summary>One silo's view of a <see cref="SharedGrainStore"/>, which copies state through that silo's serializer.</summary>
public sealed class SharedGrainStorage(SharedGrainStore store, Serializer serializer) : IGrainStorage
{
    public Task ReadStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState)
    {
        if (store.TryRead(stateName, grainId, out var data, out var etag))
        {
            grainState.State = serializer.Deserialize<T>(data);
            grainState.ETag = etag;
            grainState.RecordExists = true;
        }
        else
        {
            grainState.ETag = null;
            grainState.RecordExists = false;
        }

        return Task.CompletedTask;
    }

    public Task WriteStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState)
    {
        grainState.ETag = store.Write(stateName, grainId, serializer.SerializeToArray(grainState.State), grainState.ETag);
        grainState.RecordExists = true;
        return Task.CompletedTask;
    }

    public Task ClearStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState)
    {
        store.Clear(stateName, grainId, grainState.ETag);
        grainState.ETag = null;
        grainState.RecordExists = false;
        return Task.CompletedTask;
    }
}
