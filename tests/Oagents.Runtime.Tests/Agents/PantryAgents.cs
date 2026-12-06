using System.Collections.Concurrent;
using System.Globalization;
using Orleans.Durable.Journaling;

namespace Oagents.Runtime.Tests.Agents;

/// <summary>
/// The release of the pantry's class that a cluster runs, as if each cluster ran a release of its own: the version of the
/// pantry's state that it reads, and whether its migration fails.
/// </summary>
public sealed class PantryRelease
{
    public int Version { get; init; }

    /// <summary>Makes the migration throw once it moved one note: as a bug would, until a fix is deployed.</summary>
    public bool FailMigration { get; set; }

    /// <summary>The versions that pantries' state was migrated from, in order.</summary>
    public ConcurrentQueue<int> Migrations { get; } = new();
}

public interface IPantryProbe : IGrainWithStringKey
{
    /// <summary>What the pantry stocks: each note it keeps, before version 2; and then each item, with its quantity.</summary>
    Task<string[]> GetStockAsync();
}

/// <summary>
/// Stocks the items that reminders name with their quantities, such as <c>pear 2</c>. Before version 2, its state keeps each
/// reminder's note in a list, <c>notes</c>; version 2 keeps each item's quantity, under a new name, <c>items</c>, and
/// migrates the notes to it.
/// </summary>
[Agent("pantry")]
public sealed class PantryAgent : Agent, IHandle<Reminded>, IPantryProbe
{
    private readonly PantryRelease _release;

    // The state before version 2, which version 2 keeps to migrate it.
    private readonly IDurableList<string> _notes;

    // Version 2's state.
    private readonly IDurableDictionary<string, int>? _items;

    public PantryAgent(AgentContext context, PantryRelease release)
        : base(context)
    {
        _release = release;
        _notes = context.State.GetOrAddList<string>("notes");
        _items = release.Version >= 2 ? context.State.GetOrAddDictionary<string, int>("items") : null;
    }

    protected override int StateVersion => _release.Version;

    protected override void MigrateState(int version)
    {
        _release.Migrations.Enqueue(version);
        if (_items is null || version >= 2 || _notes.Count == 0)
        {
            return;
        }

        foreach (var note in _notes)
        {
            Stock(note);
            if (_release.FailMigration)
            {
                throw new InvalidOperationException($"The migration fails once it stocked '{note}'.");
            }
        }

        _notes.Clear();
    }

    public ValueTask HandleAsync(Reminded reminder, EventContext context)
    {
        if (_items is null)
        {
            _notes.Add(reminder.Note);
        }
        else
        {
            Stock(reminder.Note);
        }

        return ValueTask.CompletedTask;
    }

    public Task<string[]> GetStockAsync() => Task.FromResult<string[]>(
        _items is null
            ? [.. _notes]
            : [.. _items.OrderBy(item => item.Key, StringComparer.Ordinal).Select(item => $"{item.Key} {item.Value}"), .. _notes.Select(note => $"note {note}")]);

    private void Stock(string note)
    {
        var parts = note.Split(' ');
        _items![parts[0]] = (_items.TryGetValue(parts[0], out var quantity) ? quantity : 0) + int.Parse(parts[1], CultureInfo.InvariantCulture);
    }
}
