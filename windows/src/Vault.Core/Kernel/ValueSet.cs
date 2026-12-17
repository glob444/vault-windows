using System.Collections;
using System.Runtime.CompilerServices;

namespace Vault.Core;

/// <summary>
/// An immutable set with structural equality: the port of a Swift <c>Set&lt;T&gt;</c> stored in a
/// model struct. Equality ignores order, as Swift's does. Enumeration (and the JSON array it
/// encodes to) follows insertion order, which Swift leaves unspecified.
/// </summary>
[CollectionBuilder(typeof(ValueSet), nameof(ValueSet.Create))]
public sealed class ValueSet<T> : IReadOnlyCollection<T>, IEquatable<ValueSet<T>>
    where T : notnull
{
    public static readonly ValueSet<T> Empty = new([], []);

    private readonly HashSet<T> lookup;
    private readonly T[] ordered;

    /// <summary>Takes ownership of both arguments, which must hold the same elements.</summary>
    internal ValueSet(HashSet<T> lookup, T[] ordered)
    {
        this.lookup = lookup;
        this.ordered = ordered;
    }

    public int Count => ordered.Length;
    public bool IsEmpty => ordered.Length == 0;

    public bool Contains(T member) => lookup.Contains(member);

    /// <summary>Swift's <c>insert</c>: the set with <paramref name="member"/> in it.</summary>
    public ValueSet<T> Insert(T member) => lookup.Contains(member) ? this : ValueSet.Create<T>([.. ordered, member]);

    /// <summary>Swift's <c>remove</c>: the set without <paramref name="member"/>.</summary>
    public ValueSet<T> Remove(T member)
    {
        if (!lookup.Contains(member)) return this;
        var comparer = EqualityComparer<T>.Default;
        return ValueSet.Create<T>(Array.FindAll(ordered, item => !comparer.Equals(item, member)));
    }

    /// <summary>Swift's <c>union</c> / <c>formUnion</c>.</summary>
    public ValueSet<T> Union(IEnumerable<T> other) => ValueSet.Create<T>([.. ordered, .. other]);

    /// <summary>Swift's <c>subtracting</c> / <c>subtract</c>.</summary>
    public ValueSet<T> Subtracting(IEnumerable<T> other)
    {
        var removed = new HashSet<T>(other);
        return ValueSet.Create<T>(Array.FindAll(ordered, item => !removed.Contains(item)));
    }

    /// <summary>Swift's <c>intersection</c> / <c>formIntersection</c>.</summary>
    public ValueSet<T> Intersection(IEnumerable<T> other)
    {
        var kept = new HashSet<T>(other);
        return ValueSet.Create<T>(Array.FindAll(ordered, kept.Contains));
    }

    /// <summary>Swift's <c>filter</c> that keeps the set type.</summary>
    public ValueSet<T> Filter(Func<T, bool> isIncluded) => ValueSet.Create<T>(Array.FindAll(ordered, item => isIncluded(item)));

    public bool IsSubset(IEnumerable<T> of) => lookup.IsSubsetOf(of);
    public bool IsSuperset(IEnumerable<T> of) => lookup.IsSupersetOf(of);
    public bool IsDisjoint(IEnumerable<T> with) => !lookup.Overlaps(with);

    public IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)ordered).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => ordered.GetEnumerator();

    public bool Equals(ValueSet<T>? other) =>
        ReferenceEquals(this, other) || (other is not null && other.ordered.Length == ordered.Length && lookup.SetEquals(other.lookup));

    public override bool Equals(object? obj) => Equals(obj as ValueSet<T>);

    public override int GetHashCode()
    {
        // Order-independent, because equality is.
        var hash = ordered.Length;
        foreach (var item in ordered) hash ^= item.GetHashCode();
        return hash;
    }

    public static bool operator ==(ValueSet<T>? left, ValueSet<T>? right) => left is null ? right is null : left.Equals(right);
    public static bool operator !=(ValueSet<T>? left, ValueSet<T>? right) => !(left == right);

    public override string ToString() => $"ValueSet<{typeof(T).Name}>[{ordered.Length}]";
}

public static class ValueSet
{
    /// <summary>Builds a set from the items, dropping repeats and keeping first-seen order.</summary>
    public static ValueSet<T> Create<T>(ReadOnlySpan<T> items) where T : notnull
    {
        if (items.IsEmpty) return ValueSet<T>.Empty;
        var lookup = new HashSet<T>(items.Length);
        var ordered = new List<T>(items.Length);
        foreach (var item in items)
        {
            if (lookup.Add(item)) ordered.Add(item);
        }
        return new(lookup, [.. ordered]);
    }

    public static ValueSet<T> ToValueSet<T>(this IEnumerable<T> source) where T : notnull =>
        source as ValueSet<T> ?? Create<T>([.. source]);
}
