using System.Collections;
using System.Diagnostics.CodeAnalysis;

namespace Vault.Core;

/// <summary>
/// An immutable dictionary with structural equality: the stand-in for a Swift dictionary stored
/// in a model struct. Equality ignores order, as Swift's does. Enumeration follows insertion
/// order, which Swift leaves unspecified.
/// </summary>
public sealed class ValueDictionary<TKey, TValue> : IReadOnlyDictionary<TKey, TValue>, IEquatable<ValueDictionary<TKey, TValue>>
    where TKey : notnull
{
    public static readonly ValueDictionary<TKey, TValue> Empty = new(new Dictionary<TKey, TValue>());

    private readonly Dictionary<TKey, TValue> items;

    /// <summary>Takes ownership of <paramref name="items"/>; callers must not keep a reference.</summary>
    internal ValueDictionary(Dictionary<TKey, TValue> items) => this.items = items;

    public int Count => items.Count;
    public bool IsEmpty => items.Count == 0;
    public IEnumerable<TKey> Keys => items.Keys;
    public IEnumerable<TValue> Values => items.Values;

    /// <summary>Throws when the key is missing. Swift's optional subscript is <see cref="Get"/>.</summary>
    public TValue this[TKey key] => items[key];

    /// <summary>Swift's <c>dictionary[key]</c>: the value, or the default (null) when missing.</summary>
    public TValue? Get(TKey key) => items.TryGetValue(key, out var value) ? value : default;

    public bool ContainsKey(TKey key) => items.ContainsKey(key);
    public bool TryGetValue(TKey key, [MaybeNullWhen(false)] out TValue value) => items.TryGetValue(key, out value);

    /// <summary>Swift's <c>dictionary[key] = value</c>.</summary>
    public ValueDictionary<TKey, TValue> SetItem(TKey key, TValue value) => new(new Dictionary<TKey, TValue>(items) { [key] = value });

    /// <summary>Swift's <c>dictionary[key] = nil</c> / <c>removeValue(forKey:)</c>.</summary>
    public ValueDictionary<TKey, TValue> Remove(TKey key)
    {
        if (!items.ContainsKey(key)) return this;
        var copy = new Dictionary<TKey, TValue>(items);
        _ = copy.Remove(key);
        return new(copy);
    }

    /// <summary>Swift's <c>filter</c> that keeps the dictionary type.</summary>
    public ValueDictionary<TKey, TValue> Filter(Func<KeyValuePair<TKey, TValue>, bool> isIncluded)
    {
        var copy = new Dictionary<TKey, TValue>(items.Count);
        foreach (var pair in items) if (isIncluded(pair)) copy.Add(pair.Key, pair.Value);
        return copy.Count == items.Count ? this : new(copy);
    }

    /// <summary>Swift's <c>mapValues</c>.</summary>
    public ValueDictionary<TKey, TResult> MapValues<TResult>(Func<TValue, TResult> transform)
    {
        var copy = new Dictionary<TKey, TResult>(items.Count);
        foreach (var pair in items) copy.Add(pair.Key, transform(pair.Value));
        return new(copy);
    }

    public IEnumerator<KeyValuePair<TKey, TValue>> GetEnumerator() => items.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => items.GetEnumerator();

    public bool Equals(ValueDictionary<TKey, TValue>? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other is null || other.items.Count != items.Count) return false;
        var comparer = EqualityComparer<TValue>.Default;
        foreach (var pair in items)
        {
            if (!other.items.TryGetValue(pair.Key, out var value) || !comparer.Equals(pair.Value, value)) return false;
        }
        return true;
    }

    public override bool Equals(object? obj) => Equals(obj as ValueDictionary<TKey, TValue>);

    public override int GetHashCode()
    {
        // Order-independent, because equality is.
        var hash = items.Count;
        foreach (var pair in items) hash ^= HashCode.Combine(pair.Key, pair.Value);
        return hash;
    }

    public static bool operator ==(ValueDictionary<TKey, TValue>? left, ValueDictionary<TKey, TValue>? right) => left is null ? right is null : left.Equals(right);
    public static bool operator !=(ValueDictionary<TKey, TValue>? left, ValueDictionary<TKey, TValue>? right) => !(left == right);

    public override string ToString() => $"ValueDictionary<{typeof(TKey).Name}, {typeof(TValue).Name}>[{items.Count}]";
}

public static class ValueDictionary
{
    public static ValueDictionary<TKey, TValue> ToValueDictionary<TKey, TValue>(this IEnumerable<KeyValuePair<TKey, TValue>> source)
        where TKey : notnull
    {
        if (source is ValueDictionary<TKey, TValue> existing) return existing;
        var copy = new Dictionary<TKey, TValue>();
        foreach (var pair in source) copy[pair.Key] = pair.Value;
        return copy.Count == 0 ? ValueDictionary<TKey, TValue>.Empty : new(copy);
    }

    public static ValueDictionary<TKey, TValue> ToValueDictionary<TSource, TKey, TValue>(
        this IEnumerable<TSource> source, Func<TSource, TKey> key, Func<TSource, TValue> value) where TKey : notnull
    {
        var copy = new Dictionary<TKey, TValue>();
        foreach (var item in source) copy[key(item)] = value(item);
        return copy.Count == 0 ? ValueDictionary<TKey, TValue>.Empty : new(copy);
    }
}
