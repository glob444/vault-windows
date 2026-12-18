using System.Collections.Specialized;

namespace Vault.App.Tests.Model;

/// <summary>KeyedList: the ItemsSource of every list (SwiftUI's ForEach with ids).</summary>
public sealed class KeyedListTests
{
    private sealed record Item(int Id, string Name);

    private static KeyedList<int, Item> Make(params Item[] items)
    {
        var list = new KeyedList<int, Item>(item => item.Id);
        _ = list.Sync(items);
        return list;
    }

    private static List<NotifyCollectionChangedAction> Watch(KeyedList<int, Item> list)
    {
        var actions = new List<NotifyCollectionChangedAction>();
        list.CollectionChanged += (_, e) => actions.Add(e.Action);
        return actions;
    }

    [Fact]
    public void SyncFillsAnEmptyListInOrder()
    {
        var list = Make(new Item(1, "a"), new Item(2, "b"));
        Assert.Equal([1, 2], list.Select(row => row.Key));
        Assert.Equal(["a", "b"], list.Values.Select(item => item.Name));
        Assert.Same(list[1], list.Row(2));
        Assert.Null(list.Row(3));
    }

    [Fact]
    public void AChangedValueKeepsItsRowAndRaisesNoCollectionChange()
    {
        var list = Make(new Item(1, "a"), new Item(2, "b"), new Item(3, "c"));
        var rows = list.ToArray();
        var actions = Watch(list);
        var valueChanges = new List<int>();
        foreach (var row in list) row.PropertyChanged += (_, _) => valueChanges.Add(row.Key);

        Assert.True(list.Sync([new Item(1, "a"), new Item(2, "B"), new Item(3, "c")]));

        Assert.Empty(actions);
        Assert.Equal(rows, list.ToArray());
        Assert.Equal([2], valueChanges);
        Assert.Equal("B", list[1].Value.Name);
    }

    [Fact]
    public void SyncWithEqualItemsChangesNothing()
    {
        var list = Make(new Item(1, "a"), new Item(2, "b"));
        var actions = Watch(list);
        Assert.False(list.Sync([new Item(1, "a"), new Item(2, "b")]));
        Assert.Empty(actions);
    }

    [Fact]
    public void InsertRemoveAndMoveTouchOnlyTheRowsConcerned()
    {
        var list = Make(new Item(1, "a"), new Item(2, "b"), new Item(3, "c"), new Item(4, "d"));
        var first = list.Row(1);
        var third = list.Row(3);
        var fourth = list.Row(4);
        var actions = Watch(list);

        // 2 goes away, 5 arrives in front, 4 moves before 3.
        Assert.True(list.Sync([new Item(5, "e"), new Item(1, "a"), new Item(4, "d"), new Item(3, "c")]));

        Assert.Equal([5, 1, 4, 3], list.Select(row => row.Key));
        Assert.Same(first, list.Row(1));
        Assert.Same(third, list.Row(3));
        Assert.Same(fourth, list.Row(4));
        Assert.Null(list.Row(2));
        Assert.Equal([NotifyCollectionChangedAction.Remove, NotifyCollectionChangedAction.Add, NotifyCollectionChangedAction.Move], actions);
    }

    [Fact]
    public void ARemovedIdThatComesBackGetsANewRow()
    {
        var list = Make(new Item(1, "a"));
        var old = list.Row(1);
        _ = list.Sync([]);
        Assert.Empty(list);
        _ = list.Sync([new Item(1, "a")]);
        Assert.NotSame(old, list.Row(1));
    }

    [Fact]
    public void TwoItemsWithOneIdAreRefusedAndNothingChanges()
    {
        var list = Make(new Item(1, "a"));
        var actions = Watch(list);
        _ = Assert.Throws<ArgumentException>(() => list.Sync([new Item(2, "b"), new Item(2, "c")]));
        Assert.Empty(actions);
        Assert.Equal([1], list.Select(row => row.Key));
    }

    [Fact]
    public void ClearForgetsTheRows()
    {
        var list = Make(new Item(1, "a"));
        list.Clear();
        Assert.Null(list.Row(1));
        Assert.True(list.Sync([new Item(1, "a")]));
        Assert.Single(list);
    }
}
