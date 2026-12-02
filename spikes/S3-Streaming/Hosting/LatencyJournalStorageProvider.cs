using System.Buffers;
using Orleans.Durable.Journaling;

namespace Spikes.Streaming.Hosting;

/// <summary>
/// Adds a fixed latency to every journal append and replacement, to model a remote journal store (Azure Table or Blob
/// storage, Cosmos DB) in front of the in-memory one.
/// </summary>
public sealed class LatencyJournalStorageProvider(VolatileJournalStorageProvider inner, TimeSpan latency) : IJournalStorageProvider, IJournalStorageCatalog
{
    public IJournalStorage CreateStorage(JournalId journalId) => new Storage(inner.CreateStorage(journalId), latency);

    public IAsyncEnumerable<JournalCatalogEntry> ListAsync(JournalCatalogListOptions? options = null, CancellationToken cancellationToken = default) =>
        inner.ListAsync(options, cancellationToken);

    private sealed class Storage(IJournalStorage inner, TimeSpan latency) : IJournalStorage
    {
        public bool IsCompactionRequested => inner.IsCompactionRequested;

        public ValueTask ReadAsync(IJournalStorageConsumer consumer, CancellationToken cancellationToken) => inner.ReadAsync(consumer, cancellationToken);

        public async ValueTask AppendAsync(ReadOnlySequence<byte> value, CancellationToken cancellationToken)
        {
            await Task.Delay(latency, cancellationToken);
            await inner.AppendAsync(value, cancellationToken);
        }

        public async ValueTask ReplaceAsync(ReadOnlySequence<byte> value, CancellationToken cancellationToken)
        {
            await Task.Delay(latency, cancellationToken);
            await inner.ReplaceAsync(value, cancellationToken);
        }

        public ValueTask DeleteAsync(CancellationToken cancellationToken) => inner.DeleteAsync(cancellationToken);

        public ValueTask<bool> CreateIfNotExistsAsync(IReadOnlyDictionary<string, string>? metadata = null, CancellationToken cancellationToken = default) =>
            inner.CreateIfNotExistsAsync(metadata, cancellationToken);

        public ValueTask<IJournalMetadata?> GetMetadataAsync(CancellationToken cancellationToken = default) => inner.GetMetadataAsync(cancellationToken);

        public ValueTask<IJournalMetadata?> UpdateMetadataAsync(
            IReadOnlyDictionary<string, string>? set = null,
            IEnumerable<string>? remove = null,
            string? expectedETag = null,
            CancellationToken cancellationToken = default) =>
            inner.UpdateMetadataAsync(set, remove, expectedETag, cancellationToken);
    }
}
