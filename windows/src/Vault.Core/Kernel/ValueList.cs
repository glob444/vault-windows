using System.Collections;
using System.Runtime.CompilerServices;

namespace Vault.Core;

/// <summary>
/// An immutable list with structural equality: the stand-in for a Swift array stored in a
/// model struct. Every "mutation" returns a new list, so a copy of a record can never change
/// behind its owner's back, and two records holding equal elements compare equal.
/// </summary>
[CollectionBuilder(typeof(ValueList), nameof(ValueList.Create))]
public sealed class ValueList<T> : IReadOnlyList<T>, IEquatable<ValueList<T>>
{
    public static readonly ValueList<T> Empty = new([]);

    private readonly T[] items;

    /// <summary>Takes ownership of <paramref name="items"/>; callers must not keep a reference.</summary>
    internal ValueList(T[] items) => this.items = items;

    public int Count => items.Length;
    public bool IsEmpty => items.Length == 0;
    public T this[int index] => items[index];
    public ReadOnlySpan<T> AsSpan() => items;

    /// <summary>Swift's <c>first</c>: the first element, or the default value when empty.</summary>
    public T? First => items.Length == 0 ? default : items[0];
    /// <summary>Swift's <c>last</c>: the last element, or the default value when empty.</summary>
    public T? Last => items.Length == 0 ? default : items[^1];

    public ValueList<T> Add(T item) => new([.. items, item]);
    public ValueList<T> AddRange(IEnumerable<T> more) => new([.. items, .. more]);

    public ValueList<T> Insert(int index, T item)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan((uint)index, (uint)items.Length, nameof(index));
        var result = new T[items.Length + 1];
        Array.Copy(items, 0, result, 0, index);
        result[index] = item;
        Array.Copy(items, index, result, index + 1, items.Length - index);
        return new(result);
    }

    public ValueList<T> InsertRange(int index, IEnumerable<T> more)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan((uint)index, (uint)items.Length, nameof(index));
        return new([.. items[..index], .. more, .. items[index..]]);
    }

    public ValueList<T> SetItem(int index, T item)
    {
        var result = (T[])items.Clone();
        result[index] = item;
        return new(result);
    }

    public ValueList<T> RemoveAt(int index)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)items.Length, nameof(index));
        var result = new T[items.Length - 1];
        Array.Copy(items, 0, result, 0, index);
        Array.Copy(items, index + 1, result, index, items.Length - index - 1);
        return new(result);
    }

    /// <summary>Swift's <c>removeAll(where:)</c>.</summary>
    public ValueList<T> RemoveAll(Func<T, bool> match)
    {
        var kept = new List<T>(items.Length);
        foreach (var item in items) if (!match(item)) kept.Add(item);
        return kept.Count == items.Length ? this : new([.. kept]);
    }

    /// <summary>Applies <paramref name="update"/> to every element that matches.</summary>
    public ValueList<T> Replace(Func<T, bool> match, Func<T, T> update)
    {
        T[]? result = null;
        for (var i = 0; i < items.Length; i++)
        {
            if (!match(items[i])) continue;
            result ??= (T[])items.Clone();
            result[i] = update(items[i]);
        }
        return result is null ? this : new(result);
    }

    /// <summary>Swift's <c>map</c> that keeps the list type.</summary>
    public ValueList<TResult> Map<TResult>(Func<T, TResult> transform)
    {
        var result = new TResult[items.Length];
        for (var i = 0; i < items.Length; i++) result[i] = transform(items[i]);
        return new(result);
    }

    /// <summary>Swift's <c>filter</c> that keeps the list type.</summary>
    public ValueList<T> Filter(Func<T, bool> isIncluded) => RemoveAll(item => !isIncluded(item));

    /// <summary>Swift's <c>firstIndex(where:)</c>; -1 when nothing matches.</summary>
    public int FirstIndex(Func<T, bool> match)
    {
        for (var i = 0; i < items.Length; i++) if (match(items[i])) return i;
        return -1;
    }

    /// <summary>Swift's <c>firstIndex(of:)</c>; -1 when absent.</summary>
    public int IndexOf(T item) => Array.IndexOf(items, item);

    public bool Contains(T item) => Array.IndexOf(items, item) >= 0;

    public IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)items).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => items.GetEnumerator();

    public bool Equals(ValueList<T>? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other is null || other.items.Length != items.Length) return false;
        var comparer = EqualityComparer<T>.Default;
        for (var i = 0; i < items.Length; i++) if (!comparer.Equals(items[i], other.items[i])) return false;
        return true;
    }

    public override bool Equals(object? obj) => Equals(obj as ValueList<T>);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(items.Length);
        foreach (var item in items) hash.Add(item);
        return hash.ToHashCode();
    }

    public static bool operator ==(ValueList<T>? left, ValueList<T>? right) => left is null ? right is null : left.Equals(right);
    public static bool operator !=(ValueList<T>? left, ValueList<T>? right) => !(left == right);

    public override string ToString() => $"ValueList<{typeof(T).Name}>[{items.Length}]";
}

public static class ValueList
{
    /// <summary>Collection-expression support: <c>ValueList&lt;int&gt; x = [1, 2, 3];</c>.</summary>
    public static ValueList<T> Create<T>(ReadOnlySpan<T> items) => items.IsEmpty ? ValueList<T>.Empty : new(items.ToArray());

    public static ValueList<T> ToValueList<T>(this IEnumerable<T> source) =>
        source as ValueList<T> ?? (source.ToArray() is { Length: > 0 } items ? new(items) : ValueList<T>.Empty);
}
