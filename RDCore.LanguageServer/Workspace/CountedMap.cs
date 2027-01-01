using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;

namespace RDCore.LanguageServer.Workspace;

/// <summary>
/// A concurrent map that counts its changes, so that what is made of its entries can be kept until one of them is another.
/// </summary>
/// <remarks>
/// The count moves after the change is made. Whoever keeps something reads the count <em>before</em> the entries: a change made meanwhile is then either in what was read,
/// or moves the count after it, and what was kept is made again. Read in the other order, an old answer could be kept under the new count for good.
/// </remarks>
/// <param name="comparer">How two keys are one; <see langword="null"/> for the keys' own equality.</param>
internal sealed class CountedMap<TKey, TValue>(IEqualityComparer<TKey>? comparer = null) : IEnumerable<KeyValuePair<TKey, TValue>> where TKey : notnull
{
    private readonly ConcurrentDictionary<TKey, TValue> _entries = new(comparer);
    private long _changes;

    /// <summary>
    /// A number that is another one once an entry was written or removed, or <see cref="Changed"/> was called. It only goes up.
    /// </summary>
    public long Changes => Interlocked.Read(ref _changes);

    /// <summary>
    /// Says that what the entries are read with changed, though no entry did.
    /// </summary>
    public void Changed() => Interlocked.Increment(ref _changes);

    public TValue this[TKey key]
    {
        get => _entries[key];
        set
        {
            _entries[key] = value;
            Changed();
        }
    }

    public ICollection<TValue> Values => _entries.Values;

    public bool TryGetValue(TKey key, [MaybeNullWhen(false)] out TValue value) => _entries.TryGetValue(key, out value);

    public bool TryRemove(TKey key)
    {
        var removed = _entries.TryRemove(key, out _);
        if (removed)
        {
            Changed();
        }

        return removed;
    }

    public bool TryUpdate(TKey key, TValue value, TValue comparison)
    {
        var updated = _entries.TryUpdate(key, value, comparison);
        if (updated)
        {
            Changed();
        }

        return updated;
    }

    public void AddOrUpdate(TKey key, TValue value, Func<TKey, TValue, TValue> update)
    {
        _ = _entries.AddOrUpdate(key, value, update);
        Changed();
    }

    public IEnumerator<KeyValuePair<TKey, TValue>> GetEnumerator() => _entries.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
