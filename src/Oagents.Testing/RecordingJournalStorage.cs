using System.Buffers;
using System.Collections.Concurrent;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Orleans.Durable.Journaling;
using Orleans.Durable.Journaling.Json;

namespace Oagents.Testing;

/// <summary>
/// The test cluster's journal store, which every silo shares: it keeps journals in memory, as a silo's volatile journal storage
/// does, records each write as the UTF-8 text that the JSON journal writes, and fails the writes that the test says to.
/// </summary>
internal sealed class RecordingJournalStorage : IJournalStorageProvider, IJournalStorageCatalog
{
    private readonly ConcurrentDictionary<JournalId, Journal> _journals = new();
    private readonly Lock _lock = new();
    private readonly JournalSet? _recovered;
    private VolatileJournalStorageProvider? _inner;
    private string _format = JsonLinesJournalFormat.JournalFormatKey;

    /// <summary>Creates the store, which holds a set of journals to recover from the start, if given.</summary>
    public RecordingJournalStorage(JournalSet? recovered = null) => _recovered = recovered;

    private VolatileJournalStorageProvider Inner =>
        Volatile.Read(ref _inner) ?? throw new InvalidOperationException("No silo has asked for the journal store yet.");

    /// <summary>
    /// Gets the store for a silo. The first silo to ask creates it with its journal format, which marks each write for recovery
    /// to read it by, and its snapshot thresholds: the test cluster configures every silo alike. A set of journals to recover
    /// goes into it then, before any silo reads it.
    /// </summary>
    public RecordingJournalStorage For(IServiceProvider silo)
    {
        if (Volatile.Read(ref _inner) is null)
        {
            lock (_lock)
            {
                if (_inner is null)
                {
                    var options = silo.GetRequiredService<IOptions<JournaledStateManagerOptions>>();
                    var inner = new VolatileJournalStorageProvider(options, silo.GetRequiredService<IOptions<VolatileJournalStorageOptions>>(), instruments: null);
                    _format = options.Value.JournalFormatKey;
                    if (_recovered is not null)
                    {
                        Recover(inner, _recovered, _format);
                    }

                    Volatile.Write(ref _inner, inner);
                }
            }
        }

        return this;
    }

    /// <summary>Copies every journal that the store has, with its metadata.</summary>
    /// <param name="time">The agents' time, if the cluster runs on a fake clock.</param>
    /// <param name="cancellationToken">Cancels the copy.</param>
    public async Task<JournalSet> CopyAsync(DateTimeOffset? time, CancellationToken cancellationToken)
    {
        var inner = Inner;
        var copies = new List<JournalCopy>();
        var formats = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var entry in inner.ListAsync(new JournalCatalogListOptions { IncludeMetadata = true }, cancellationToken).ConfigureAwait(false))
        {
            var reader = new ContentReader();
            await inner.CreateStorage(entry.Id).ReadAsync(reader, cancellationToken).ConfigureAwait(false);
            if (reader.Metadata?.FormatKey is { } format && reader.Content.Length > 0)
            {
                formats.Add(format);
            }

            var properties = reader.Metadata?.Properties ?? entry.Metadata?.Properties ?? new Dictionary<string, string>();
            copies.Add(new JournalCopy(entry.Id, new Dictionary<string, string>(properties, StringComparer.Ordinal), reader.Content.ToArray()));
        }

        // The silos write the format they're configured with, and the store keeps it with each journal.
        var written = formats.Count switch
        {
            0 => _format,
            1 => formats.Single(),
            _ => throw new InvalidOperationException($"The store's journals are in {string.Join(" and ", formats.Order(StringComparer.Ordinal))}: a set holds one format."),
        };
        return new JournalSet(written, time, copies);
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

    // The properties of a Durable Jobs shard that name the cluster that wrote it: its owner, and the membership version that the
    // owner saw, which a new cluster's membership hasn't reached, and would wait for before it took the shard over.
    private static readonly string[] ClusterProperties = ["DurableJobsOwner", "DurableJobsMembershipVersion", "DurableJobsAdoptedCount", "DurableJobsLastAdoptedTime"];

    // Puts a set's journals into the store before any silo reads it, each with its metadata's properties and its content, which
    // the store marks with the silos' format: so the set must be in it. The store lists each journal, and records its content as
    // its first snapshot, so that its entries name their states.
    private void Recover(VolatileJournalStorageProvider inner, JournalSet set, string format)
    {
        if (set.Format != format)
        {
            throw new InvalidOperationException(
                $"The journals to recover are in the {set.Format} format, and the silos write {format}: configure JournaledStateManagerOptions.JournalFormatKey = \"{set.Format}\" to recover them.");
        }

        foreach (var journal in set.Journals)
        {
            var properties = journal.Id.Value.StartsWith("jobs/shards/", StringComparison.Ordinal)
                ? journal.Properties.Where(property => !ClusterProperties.Contains(property.Key)).ToDictionary(StringComparer.Ordinal)
                : journal.Properties;

            // The volatile store completes its operations at once.
            var storage = inner.CreateStorage(journal.Id);
            var recorded = JournalOf(journal.Id);
            storage.CreateIfNotExistsAsync(properties).AsTask().GetAwaiter().GetResult();
            if (!journal.Content.IsEmpty)
            {
                var content = new ReadOnlySequence<byte>(journal.Content);
                storage.ReplaceAsync(content, CancellationToken.None).AsTask().GetAwaiter().GetResult();
                recorded.Record(snapshot: true, content);
            }
        }
    }

    // Reads a journal's content, as its next reader would get it, and its metadata.
    private sealed class ContentReader : IJournalStorageConsumer
    {
        private readonly ArrayBufferWriter<byte> _content = new();

        public ReadOnlySpan<byte> Content => _content.WrittenSpan;

        public IJournalMetadata? Metadata { get; private set; }

        public void Read(JournalBufferReader buffer, IJournalMetadata? metadata)
        {
            Metadata = metadata;
            if (buffer.Length > 0)
            {
                _content.Write(buffer.ToArray());
                buffer.Skip(buffer.Length);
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
