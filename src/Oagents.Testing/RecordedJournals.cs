using System.Text.Json;
using Oagents.Runtime;
using Orleans.Durable.Journaling;

namespace Oagents.Testing;

/// <summary>The journals of the test cluster's agents and grains, as the silos' shared store records them.</summary>
public sealed class RecordedJournals
{
    private readonly RecordingJournalStorage _storage;
    private readonly IAgentIdResolver _resolver;
    private readonly TimeProvider? _time;

    internal RecordedJournals(RecordingJournalStorage storage, IAgentIdResolver resolver, TimeProvider? time)
    {
        _storage = storage;
        _resolver = resolver;
        _time = time;
    }

    /// <summary>Gets an agent's journal.</summary>
    /// <param name="agent">The agent.</param>
    /// <returns>Its journal, which is empty until the agent first writes it, unless the cluster recovered it.</returns>
    public RecordedJournal Of(AgentId agent) => Of(_resolver.GetGrainId(agent));

    /// <summary>Gets a grain's journal.</summary>
    /// <param name="grain">The grain.</param>
    /// <returns>Its journal, which is empty until the grain first writes it, unless the cluster recovered it.</returns>
    public RecordedJournal Of(GrainId grain)
    {
        var id = JournalId.FromGrainId(grain);
        return new RecordedJournal(id, _storage.JournalOf(id));
    }

    /// <summary>Gets every journal that the store has, such as to check something of all of them.</summary>
    /// <remarks>
    /// It includes the journals that the cluster recovered, and those asked for with <see cref="Of(GrainId)"/>, which are empty
    /// until their grains write them.
    /// </remarks>
    public IReadOnlyList<RecordedJournal> All => [.. _storage.Journals.Select(journal => new RecordedJournal(journal.Key, journal.Value))];

    /// <summary>
    /// Copies every journal that the store has, with its metadata, and the agents' time if the cluster runs on a fake clock: to
    /// save in the source tree, and recover in a later build's cluster, with <see cref="OagentsTestClusterBuilder.RecoverJournals"/>.
    /// </summary>
    /// <param name="cancellationToken">Cancels the copy.</param>
    /// <returns>The copy.</returns>
    /// <remarks>
    /// Copy them once the cluster is disposed, which stops its silos as a deployment does, so that each agent's journal holds
    /// what it writes when it stops, and none is being written: the store outlives the cluster.
    /// </remarks>
    public Task<JournalSet> CopyAsync(CancellationToken cancellationToken = default) => _storage.CopyAsync(_time?.GetUtcNow(), cancellationToken);
}

/// <summary>A journal, as the store recorded it: its writes, the snapshots that replaced it, and the entries of its writes.</summary>
/// <remarks>
/// It reads the store as it is when each property is read. The JSON journal, which Orleans' journaling writes unless configured
/// otherwise, writes a line for each change to a piece of state: <c>[state, change]</c>, where state 0 is the directory that
/// names the others.
/// </remarks>
public sealed class RecordedJournal
{
    private readonly RecordingJournalStorage.Journal _journal;

    internal RecordedJournal(JournalId id, RecordingJournalStorage.Journal journal)
    {
        Id = id;
        _journal = journal;
    }

    /// <summary>Gets the journal's id.</summary>
    public JournalId Id { get; }

    /// <summary>Gets the writes that the store appended, in order, as the UTF-8 text that each wrote.</summary>
    public IReadOnlyList<string> Writes => [.. _journal.Operations.Where(operation => !operation.Snapshot).Select(operation => operation.Text)];

    /// <summary>
    /// Gets the snapshots that replaced the journal, in order, as the UTF-8 text that each wrote: for a journal that the cluster
    /// recovered, the first is what it recovered.
    /// </summary>
    public IReadOnlyList<string> Snapshots => [.. _journal.Operations.Where(operation => operation.Snapshot).Select(operation => operation.Text)];

    /// <summary>Gets the entries of the JSON journal's writes, in order, each with the write it's in and the state it changes.</summary>
    /// <exception cref="JsonException">The journal isn't a JSON journal.</exception>
    /// <remarks>
    /// The journal's directory names each piece of state, in the write or snapshot that adds it, and every snapshot after it: a
    /// journal that the cluster recovered from <see cref="OagentsTestClusterBuilder.RecoverJournals"/> starts with a snapshot
    /// of what it recovered, which names its states.
    /// </remarks>
    public IReadOnlyList<JournalEntry> Entries
    {
        get
        {
            var names = new Dictionary<int, string> { [0] = "directory" };
            var entries = new List<JournalEntry>();
            var write = 0;
            foreach (var (snapshot, text) in _journal.Operations)
            {
                foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    using var document = JsonDocument.Parse(line);
                    var state = document.RootElement[0].GetInt32();
                    var change = document.RootElement[1].Clone();
                    if (state == 0)
                    {
                        Name(names, change);
                    }

                    if (!snapshot)
                    {
                        entries.Add(new JournalEntry(write, names.GetValueOrDefault(state, $"#{state}"), change));
                    }
                }

                write += snapshot ? 0 : 1;
            }

            return entries;
        }
    }

    /// <summary>Fails the journal's next write, as if the store were unavailable: the write throws an <see cref="IOException"/>.</summary>
    public void FailNextWrite() => _journal.FailNextWrite();

    // The directory names a piece of state with ["set", name, number], and all of them in a snapshot, with
    // ["snapshot", [[name, number], ...]].
    private static void Name(Dictionary<int, string> names, JsonElement change)
    {
        switch (JournalEntry.CommandOf(change))
        {
            case "set":
                names[change[2].GetInt32()] = change[1].GetString()!;
                break;
            case "snapshot":
                foreach (var state in change[1].EnumerateArray())
                {
                    names[state[1].GetInt32()] = state[0].GetString()!;
                }

                break;
        }
    }
}

/// <summary>An entry of a JSON journal: the write it's in, the state it changes, and the change.</summary>
/// <param name="Write">The write it's in: its index in <see cref="RecordedJournal.Writes"/>.</param>
/// <param name="State">The name of the state it changes, such as the name an agent gave it in <see cref="AgentState"/>.</param>
/// <param name="Change">The change: a JSON array whose first element is its command, such as <c>["set", value]</c>.</param>
public sealed record JournalEntry(int Write, string State, JsonElement Change)
{
    /// <summary>Gets the change's command, such as <c>set</c>, <c>remove</c> or <c>add</c>.</summary>
    public string? Command => CommandOf(Change);

    /// <summary>
    /// Gets the kind of a durable messaging record that the change writes, such as an inbox's <c>accept</c> and <c>complete</c>, or
    /// an outbox's <c>enqueue</c> and <c>retire</c>; or <see langword="null"/> for other changes.
    /// </summary>
    public string? Kind =>
        Change.ValueKind == JsonValueKind.Array
        && Change.GetArrayLength() > 1
        && Change[1].ValueKind == JsonValueKind.Object
        && Change[1].TryGetProperty("kind", out var kind)
        && kind.ValueKind == JsonValueKind.String
            ? kind.GetString()
            : null;

    internal static string? CommandOf(JsonElement change) =>
        change.ValueKind == JsonValueKind.Array && change.GetArrayLength() > 0 && change[0].ValueKind == JsonValueKind.String
            ? change[0].GetString()
            : null;
}
