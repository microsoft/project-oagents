using System.Collections;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Orleans.Durable.Journaling;

namespace Oagents.Runtime;

/// <summary>
/// Counts the changes an agent makes to its state. A change is in the journal's next write whatever happens to the handler
/// that made it, so the dispatcher retries a failed handler in place only if it changed nothing.
/// </summary>
/// <remarks>
/// <para>An agent's state changes on its activation's scheduler, one turn at a time, so a plain count will do.</para>
/// <para>
/// A change counts once it begins, even if it then throws: a collection that changes item by item, as
/// <see cref="IDurableList{T}.AddRange"/> does, can journal some items before an exception. A change that reports it changed
/// nothing, as a <c>Remove</c> of an item that isn't there, doesn't count. Setting a value counts, whatever it held, since its
/// object can have changed in place, and its <c>Equals</c> can overlook what changed; a value that the journal can't write
/// throws before it's set, so that doesn't count.
/// </para>
/// </remarks>
internal sealed class StateChanges
{
    // Set in the flow of a request handler, which reads state only: there, every change and staged event throws first.
    private readonly AsyncLocal<bool> _answering = new();

    public long Count { get; private set; }

    /// <summary>Gets or sets whether the current flow answers a request. Set it in an async method, whose flow it ends with.</summary>
    public bool Answering
    {
        get => _answering.Value;
        set => _answering.Value = value;
    }

    /// <summary>Throws before a change that a request handler makes, so that nothing it does reaches the journal.</summary>
    /// <exception cref="InvalidOperationException">The current flow answers a request.</exception>
    public void Check()
    {
        if (_answering.Value)
        {
            throw new InvalidOperationException("A request handler only reads the agent's state: the agent's event handlers change it.");
        }
    }

    public void Add() => Count++;

    public void AddIf(bool changed)
    {
        if (changed)
        {
            Count++;
        }
    }
}

/// <summary>
/// Writes values as the journal will. The journal writes a value only when it commits, unlike a collection, which writes each
/// change as it's made: so a value that it can't write, such as a NaN that JSON can't represent, would fail the write that
/// commits its handler's batch, where no handler contains the failure, and the inbox runs the batch again until it gives up
/// on every event in it.
/// </summary>
internal sealed class JournalValues(IServiceProvider services, IOptions<JournaledStateManagerOptions> options)
{
    private readonly string _format = options.Value.JournalFormatKey;

    /// <summary>Gets a check that writes a value as the journal will, to a buffer that it then drops, and throws as the journal would.</summary>
    public Action<T?> CheckOf<T>()
    {
        var format = services.GetRequiredKeyedService<IJournalFormat>(_format);
        var codec = services.GetRequiredKeyedService<IDurableValueCommandCodec<T>>(_format);
        return value =>
        {
            using var writer = format.CreateWriter();
            codec.WriteSet(value!, writer.CreateJournalStreamWriter(default));
        };
    }
}

internal sealed class TrackedValue<T>(IDurableValue<T> inner, StateChanges changes, Action<T?>? check = null) : IDurableValue<T>
{
    /// <summary>Gets the manager's own value, which Orleans' watch takes.</summary>
    public IDurableValue<T> Inner => inner;

    public T? Value
    {
        get => inner.Value;
        set
        {
            // A value that the journal can't write throws here, in its handler, before anything changes.
            check?.Invoke(value);
            changes.Check();
            try
            {
                inner.Value = value;
            }
            finally
            {
                changes.Add();
            }
        }
    }
}

internal sealed class TrackedDictionary<TKey, TValue>(IDurableDictionary<TKey, TValue> inner, StateChanges changes) : IDurableDictionary<TKey, TValue>
    where TKey : notnull
{
    public TValue this[TKey key]
    {
        get => inner[key];
        set
        {
            changes.Check();
            try
            {
                inner[key] = value;
            }
            finally
            {
                changes.Add();
            }
        }
    }

    public ICollection<TKey> Keys => inner.Keys;

    public ICollection<TValue> Values => inner.Values;

    public int Count => inner.Count;

    public bool IsReadOnly => inner.IsReadOnly;

    public void Add(TKey key, TValue value)
    {
        changes.Check();
        try
        {
            inner.Add(key, value);
        }
        finally
        {
            changes.Add();
        }
    }

    public void Add(KeyValuePair<TKey, TValue> item)
    {
        changes.Check();
        try
        {
            inner.Add(item);
        }
        finally
        {
            changes.Add();
        }
    }

    public void Clear()
    {
        changes.Check();
        try
        {
            inner.Clear();
        }
        finally
        {
            changes.Add();
        }
    }

    public bool Contains(KeyValuePair<TKey, TValue> item) => inner.Contains(item);

    public bool ContainsKey(TKey key) => inner.ContainsKey(key);

    public void CopyTo(KeyValuePair<TKey, TValue>[] array, int arrayIndex) => inner.CopyTo(array, arrayIndex);

    public IEnumerator<KeyValuePair<TKey, TValue>> GetEnumerator() => inner.GetEnumerator();

    public bool Remove(TKey key)
    {
        var changed = true;
        changes.Check();
        try
        {
            return changed = inner.Remove(key);
        }
        finally
        {
            changes.AddIf(changed);
        }
    }

    public bool Remove(KeyValuePair<TKey, TValue> item)
    {
        var changed = true;
        changes.Check();
        try
        {
            return changed = inner.Remove(item);
        }
        finally
        {
            changes.AddIf(changed);
        }
    }

    public bool TryGetValue(TKey key, [MaybeNullWhen(false)] out TValue value) => inner.TryGetValue(key, out value);

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

internal sealed class TrackedList<T>(IDurableList<T> inner, StateChanges changes) : IDurableList<T>
{
    public T this[int index]
    {
        get => inner[index];
        set
        {
            changes.Check();
            try
            {
                inner[index] = value;
            }
            finally
            {
                changes.Add();
            }
        }
    }

    public int Count => inner.Count;

    public bool IsReadOnly => inner.IsReadOnly;

    public void Add(T item)
    {
        changes.Check();
        try
        {
            inner.Add(item);
        }
        finally
        {
            changes.Add();
        }
    }

    public void AddRange(IEnumerable<T> collection)
    {
        changes.Check();
        try
        {
            inner.AddRange(collection);
        }
        finally
        {
            changes.Add();
        }
    }

    public ReadOnlyCollection<T> AsReadOnly() => inner.AsReadOnly();

    public void Clear()
    {
        changes.Check();
        try
        {
            inner.Clear();
        }
        finally
        {
            changes.Add();
        }
    }

    public bool Contains(T item) => inner.Contains(item);

    public void CopyTo(T[] array, int arrayIndex) => inner.CopyTo(array, arrayIndex);

    public IEnumerator<T> GetEnumerator() => inner.GetEnumerator();

    public int IndexOf(T item) => inner.IndexOf(item);

    public void Insert(int index, T item)
    {
        changes.Check();
        try
        {
            inner.Insert(index, item);
        }
        finally
        {
            changes.Add();
        }
    }

    public bool Remove(T item)
    {
        var changed = true;
        changes.Check();
        try
        {
            return changed = inner.Remove(item);
        }
        finally
        {
            changes.AddIf(changed);
        }
    }

    public void RemoveAt(int index)
    {
        changes.Check();
        try
        {
            inner.RemoveAt(index);
        }
        finally
        {
            changes.Add();
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

internal sealed class TrackedQueue<T>(IDurableQueue<T> inner, StateChanges changes) : IDurableQueue<T>
{
    public int Count => inner.Count;

    public void Clear()
    {
        changes.Check();
        try
        {
            inner.Clear();
        }
        finally
        {
            changes.Add();
        }
    }

    public bool Contains(T item) => inner.Contains(item);

    public void CopyTo(T[] array, int arrayIndex) => inner.CopyTo(array, arrayIndex);

    public T Dequeue()
    {
        changes.Check();
        try
        {
            return inner.Dequeue();
        }
        finally
        {
            changes.Add();
        }
    }

    public void Enqueue(T item)
    {
        changes.Check();
        try
        {
            inner.Enqueue(item);
        }
        finally
        {
            changes.Add();
        }
    }

    public IEnumerator<T> GetEnumerator() => inner.GetEnumerator();

    public T Peek() => inner.Peek();

    public bool TryDequeue([MaybeNullWhen(false)] out T item)
    {
        var changed = true;
        changes.Check();
        try
        {
            return changed = inner.TryDequeue(out item);
        }
        finally
        {
            changes.AddIf(changed);
        }
    }

    public bool TryPeek([MaybeNullWhen(false)] out T item) => inner.TryPeek(out item);

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

internal sealed class TrackedSet<T>(IDurableSet<T> inner, StateChanges changes) : IDurableSet<T>
{
    public int Count => inner.Count;

    public bool IsReadOnly => ((ICollection<T>)inner).IsReadOnly;

    public bool Add(T item)
    {
        var changed = true;
        changes.Check();
        try
        {
            return changed = inner.Add(item);
        }
        finally
        {
            changes.AddIf(changed);
        }
    }

    public void Clear()
    {
        changes.Check();
        try
        {
            inner.Clear();
        }
        finally
        {
            changes.Add();
        }
    }

    public bool Contains(T item) => inner.Contains(item);

    public void CopyTo(T[] array, int arrayIndex) => inner.CopyTo(array, arrayIndex);

    // The set operations change any number of items, so each counts as a change.
    public void ExceptWith(IEnumerable<T> other)
    {
        changes.Check();
        try
        {
            inner.ExceptWith(other);
        }
        finally
        {
            changes.Add();
        }
    }

    public IEnumerator<T> GetEnumerator() => inner.GetEnumerator();

    public void IntersectWith(IEnumerable<T> other)
    {
        changes.Check();
        try
        {
            inner.IntersectWith(other);
        }
        finally
        {
            changes.Add();
        }
    }

    public bool IsProperSubsetOf(IEnumerable<T> other) => inner.IsProperSubsetOf(other);

    public bool IsProperSupersetOf(IEnumerable<T> other) => inner.IsProperSupersetOf(other);

    public bool IsSubsetOf(IEnumerable<T> other) => inner.IsSubsetOf(other);

    public bool IsSupersetOf(IEnumerable<T> other) => inner.IsSupersetOf(other);

    public bool Overlaps(IEnumerable<T> other) => inner.Overlaps(other);

    public bool Remove(T item)
    {
        var changed = true;
        changes.Check();
        try
        {
            return changed = inner.Remove(item);
        }
        finally
        {
            changes.AddIf(changed);
        }
    }

    public bool SetEquals(IEnumerable<T> other) => inner.SetEquals(other);

    public void SymmetricExceptWith(IEnumerable<T> other)
    {
        changes.Check();
        try
        {
            inner.SymmetricExceptWith(other);
        }
        finally
        {
            changes.Add();
        }
    }

    public void UnionWith(IEnumerable<T> other)
    {
        changes.Check();
        try
        {
            inner.UnionWith(other);
        }
        finally
        {
            changes.Add();
        }
    }

    void ICollection<T>.Add(T item) => Add(item);

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

internal sealed class TrackedLog<T>(IDurableLog<T> inner, StateChanges changes) : IDurableLog<T>
{
    public long Epoch => inner.Epoch;

    public long FirstSequence => inner.FirstSequence;

    public long NextSequence => inner.NextSequence;

    public long CommittedSequence => inner.CommittedSequence;

    public bool IsSealed => inner.IsSealed;

    public int Count => inner.Count;

    public T this[long sequence] => inner[sequence];

    public long Append(T item)
    {
        changes.Check();
        try
        {
            return inner.Append(item);
        }
        finally
        {
            changes.Add();
        }
    }

    // A draft journals what it writes, so beginning one counts as a change, as each of its own changes does.
    public IDurableLogDraft<T> BeginDraft()
    {
        changes.Check();
        try
        {
            return new TrackedLogDraft<T>(inner.BeginDraft(), changes);
        }
        finally
        {
            changes.Add();
        }
    }

    public void Clear()
    {
        changes.Check();
        try
        {
            inner.Clear();
        }
        finally
        {
            changes.Add();
        }
    }

    public IEnumerator<T> GetEnumerator() => inner.GetEnumerator();

    public IAsyncEnumerable<LogEvent<T>> ReadAsync(
        long fromSequence = 0,
        long epoch = 0,
        bool includeDrafts = false,
        LogDraftId? resumeDraftId = null,
        CancellationToken cancellationToken = default) => inner.ReadAsync(fromSequence, epoch, includeDrafts, resumeDraftId, cancellationToken);

    public void Seal()
    {
        changes.Check();
        try
        {
            inner.Seal();
        }
        finally
        {
            changes.Add();
        }
    }

    public void TrimBefore(long sequence)
    {
        changes.Check();
        try
        {
            inner.TrimBefore(sequence);
        }
        finally
        {
            changes.Add();
        }
    }

    public bool TryGet(long sequence, [MaybeNullWhen(false)] out T item) => inner.TryGet(sequence, out item);

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

internal sealed class TrackedLogDraft<T>(IDurableLogDraft<T> inner, StateChanges changes) : IDurableLogDraft<T>
{
    public LogDraftId Id => inner.Id;

    public bool IsOpen => inner.IsOpen;

    public int Count => inner.Count;

    public void Abandon(string? message = null)
    {
        changes.Check();
        try
        {
            inner.Abandon(message);
        }
        finally
        {
            changes.Add();
        }
    }

    public long Commit(params ReadOnlySpan<T> entries)
    {
        changes.Check();
        try
        {
            return inner.Commit(entries);
        }
        finally
        {
            changes.Add();
        }
    }

    public void Dispose()
    {
        var open = inner.IsOpen;
        changes.Check();
        try
        {
            inner.Dispose();
        }
        finally
        {
            changes.AddIf(open);
        }
    }

    public void Write(T item)
    {
        changes.Check();
        try
        {
            inner.Write(item);
        }
        finally
        {
            changes.Add();
        }
    }
}
