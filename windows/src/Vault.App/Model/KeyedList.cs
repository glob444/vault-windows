using System.Collections.ObjectModel;
using System.ComponentModel;

namespace Vault.App;

/// <summary>One row of a <see cref="KeyedList{TKey, T}"/>: a stable object for one id, whose value is replaced in place.</summary>
public sealed class KeyedRow<TKey, T> : INotifyPropertyChanged
    where TKey : notnull
{
    private static readonly PropertyChangedEventArgs ValueChanged = new(nameof(Value));
    private T value;

    internal KeyedRow(TKey key, T value)
    {
        Key = key;
        this.value = value;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>The id (SwiftUI's <c>Identifiable.id</c>). Never changes.</summary>
    public TKey Key { get; }

    /// <summary>The current value for this id. Item templates bind to <c>Value.Something</c>.</summary>
    public T Value
    {
        get => value;
        internal set
        {
            if (EqualityComparer<T>.Default.Equals(this.value, value)) return;
            this.value = value;
            PropertyChanged?.Invoke(this, ValueChanged);
        }
    }

    public override string ToString() => Key.ToString() ?? "";
}

/// <summary>
/// What SwiftUI's <c>ForEach(items, id: \.id)</c> is for WPF: the <c>ItemsSource</c> of every list in the
/// app. The model's lists are immutable values that are replaced as a whole; handing a new list to an
/// <c>ItemsControl</c> throws away every row, the scroll position and the selection. <see cref="Sync"/>
/// instead changes this collection to match the new list with the fewest steps: a row whose id is still
/// there keeps its object (so its container, focus and selection survive) and only gets a new
/// <see cref="KeyedRow{TKey, T}.Value"/> when the value differs; rows are inserted, removed and moved one
/// at a time.
/// </summary>
public sealed class KeyedList<TKey, T> : ObservableCollection<KeyedRow<TKey, T>>
    where TKey : notnull
{
    private readonly Func<T, TKey> key;
    private readonly Dictionary<TKey, KeyedRow<TKey, T>> rows = [];

    /// <param name="key">The id of an item; must be unique within one list.</param>
    public KeyedList(Func<T, TKey> key)
    {
        this.key = key ?? throw new ArgumentNullException(nameof(key));
    }

    /// <summary>The row for <paramref name="id"/>, or null.</summary>
    public KeyedRow<TKey, T>? Row(TKey id) => rows.GetValueOrDefault(id);

    /// <summary>The values in order.</summary>
    public IEnumerable<T> Values => this.Select(row => row.Value);

    /// <summary>
    /// Makes the collection equal to <paramref name="items"/>. Returns whether anything changed. Throws
    /// ArgumentException when two items have the same id (in SwiftUI that is undefined behaviour).
    /// </summary>
    public bool Sync(IEnumerable<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var wanted = items as IReadOnlyList<T> ?? [.. items];
        var keys = new TKey[wanted.Count];
        var seen = new HashSet<TKey>();
        for (var i = 0; i < wanted.Count; i++)
        {
            keys[i] = key(wanted[i]);
            if (!seen.Add(keys[i])) throw new ArgumentException($"Two items of one list have the id {keys[i]}.", nameof(items));
        }

        var changed = false;
        for (var i = Count - 1; i >= 0; i--)
        {
            if (seen.Contains(this[i].Key)) continue;
            _ = rows.Remove(this[i].Key);
            RemoveAt(i);
            changed = true;
        }

        for (var i = 0; i < wanted.Count; i++)
        {
            if (rows.TryGetValue(keys[i], out var row))
            {
                if (!ReferenceEquals(this[i], row))
                {
                    Move(IndexOf(row), i);
                    changed = true;
                }
                if (!EqualityComparer<T>.Default.Equals(row.Value, wanted[i]))
                {
                    row.Value = wanted[i];
                    changed = true;
                }
            }
            else
            {
                row = new KeyedRow<TKey, T>(keys[i], wanted[i]);
                rows[keys[i]] = row;
                Insert(i, row);
                changed = true;
            }
        }
        return changed;
    }

    protected override void ClearItems()
    {
        rows.Clear();
        base.ClearItems();
    }
}
