using System.Buffers;
using System.Collections.Concurrent;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Orleans.Durable.Journaling;

namespace Oagents.Testing;

/// <summary>
/// The test cluster's journal store, which every silo shares: it keeps journals in memory, as a silo's volatile journal storage
/// does, records each write as the UTF-8 text that the JSON journal writes, and fails the writes that the test says to.
/// </summary>
internal sealed class RecordingJournalStorage : IJournalStorageProvider, IJournalStorageCatalog
{
    private readonly ConcurrentDictionary<JournalId, Journal> _journals = new();
    private VolatileJournalStorageProvider? _inner;

    private VolatileJournalStorageProvider Inner =>
        Volatile.Read(ref _inner) ?? throw new InvalidOperationException("No silo has asked for the journal store yet.");

    /// <summary>
    /// Gets the store for a silo. The first silo to ask creates it with its journal format, which marks each write for recovery
    /// to read it by, and its snapshot thresholds: the test cluster configures every silo alike.
    /// </summary>
    public RecordingJournalStorage For(IServiceProvider silo)
    {
        if (Volatile.Read(ref _inner) is null)
        {
            var inner = new VolatileJournalStorageProvider(
                silo.GetRequiredService<IOptions<JournaledStateManagerOptions>>(),
                silo.GetRequiredService<IOptions<VolatileJournalStorageOptions>>(),
                instruments: null);
            Interlocked.CompareExchange(ref _inner, inner, null);
        }

        return this;
    }

    public IJournalStorage CreateStorage(JournalId journalId) => new Storage(Inner.CreateStorage(journalId), JournalOf(journalId));

    public IAsyncEnumerable<JournalCatalogEntry> ListAsync(JournalCatalogListOptions? options = null, CancellationToken cancellationToken = default) =>
        Inner.ListAsync(options, cancellationToken);

    public Journal JournalOf(JournalId journalId) => _journals.GetOrAdd(journalId, static _ => new Journal());

    /// <summary>Every journal the store has.</summary>
    public IEnumerable<KeyValuePair<JournalId, Journal>> Journals => _journals;

    /// <summary>What a journal's store did: its writes and its snapshots, in order.</summary>
    internal sealed class Journal
    {
        private readonly Lock _lock = new();
        private readonly List<(bool Snapshot, string Text)> _operations = [];
        private int _failNextWrite;

        public IReadOnlyList<(bool Snapshot, string Text)> Operations
        {
            get
            {
                lock (_lock)
                {
                    return [.. _operations];
                }
            }
        }

        public void FailNextWrite() => Volatile.Write(ref _failNextWrite, 1);

        public bool TakeFailure() => Interlocked.Exchange(ref _failNextWrite, 0) == 1;

        public void Record(bool snapshot, ReadOnlySequence<byte> value)
        {
            var text = Encoding.UTF8.GetString(value);
            lock (_lock)
            {
                _operations.Add((snapshot, text));
            }
        }
    }

    private sealed class Storage(IJournalStorage inner, Journal journal) : IJournalStorage
    {
        public bool IsCompactionRequested => inner.IsCompactionRequested;

        public ValueTask ReadAsync(IJournalStorageConsumer consumer, CancellationToken cancellationToken) => inner.ReadAsync(consumer, cancellationToken);

        public async ValueTask AppendAsync(ReadOnlySequence<byte> value, CancellationToken cancellationToken)
        {
            if (journal.TakeFailure())
            {
                throw new IOException("The test fails this journal write, as if the journal store were unavailable.");
            }

            await inner.AppendAsync(value, cancellationToken).ConfigureAwait(false);
            journal.Record(snapshot: false, value);
        }

        public async ValueTask ReplaceAsync(ReadOnlySequence<byte> value, CancellationToken cancellationToken)
        {
            await inner.ReplaceAsync(value, cancellationToken).ConfigureAwait(false);
            journal.Record(snapshot: true, value);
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
