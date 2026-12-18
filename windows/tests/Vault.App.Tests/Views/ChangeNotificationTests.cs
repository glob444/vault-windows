using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Vault.App.Tests.Support;
using Vault.Core;

namespace Vault.App.Tests.Views;

/// <summary>
/// The four properties of the change notification that PORTING.md ("App architecture", "Change
/// notification") promises to everyone who writes a view. Each test is one promise.
/// </summary>
[Collection(WpfCollection.Name)]
public sealed class ChangeNotificationTests
{
    private static ValueList<ProbeItem> Items(int count) =>
        Enumerable.Range(1, count).Select(id => new ProbeItem(id, "item " + id)).ToValueList();

    private static T Inside<T>(DependencyObject root)
        where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            if (TryInside<T>(child) is { } below) return below;
        }
        throw new InvalidOperationException($"No {typeof(T).Name} inside {root.GetType().Name}.");
    }

    private static T? TryInside<T>(DependencyObject root)
        where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            if (TryInside<T>(child) is { } below) return below;
        }
        return null;
    }

    // 1. A binding to a computed property can never be stale, whatever it is computed from.

    [Fact]
    public void AComputedBindingIsNeverStale() => AppTest.Run(() =>
    {
        var store = new ProbeStore { Items = Items(1) };
        ViewHarness.Run(() => new ProbeView { Store = store }, null, host =>
        {
            var text = host.Find<TextBlock>("SummaryText");
            Assert.Equal("1 items, title ''", text.Text);

            store.Items = store.Items.Add(new ProbeItem(2, "second"));
            host.Drain();
            Assert.Equal("2 items, title ''", text.Text);

            store.Title = "x";
            host.Drain();
            Assert.Equal("2 items, title 'x'", text.Text);

            host.Click("AddButton");
            Assert.Equal("3 items, title 'x'", text.Text);

            // The view's own state and parameters feed the same computed property.
            var view = (ProbeView)host.View;
            view.Draft = "!";
            view.Prefix = "> ";
            host.Drain();
            Assert.Equal("> 3 items, title 'x'!", text.Text);
        });
    });

    [Fact]
    public void AComputedBindingOnTheRealModelIsNeverStale() => AppTest.Run(() =>
    {
        using var vault = new TestVault(new VaultDocument { Accounts = [TestVault.Account("Main"), TestVault.Account("Second")] });
        var model = vault.Model;
        ViewHarness.Run(() => new ModelProbeView(), model, host =>
        {
            var shown = host.Find<TextBlock>("ShownText");
            Assert.Equal("2 of 2", shown.Text);

            // FilteredAccounts is computed from SearchText; nothing announces it by name.
            model.SearchText = "main";
            host.Drain();
            Assert.Equal("1 of 2", shown.Text);

            model.StatusMessage = "Saved";
            host.Drain();
            Assert.Equal("Saved", host.Find<TextBlock>("StatusText").Text);

            model.SearchText = "";
            host.Drain();
            Assert.Equal("2 of 2", shown.Text);
        });
    });

    // 2. A list keeps its scroll position, selection and row elements when one element changes.

    [Fact]
    public void AListKeepsScrollSelectionAndRowsWhenOneElementChanges() => AppTest.Run(() =>
    {
        var store = new ProbeStore { Items = Items(40) };
        ViewHarness.Run(() => new ProbeView { Store = store }, null, host =>
        {
            var view = (ProbeView)host.View;
            var list = host.Find<ListBox>("List");
            var row = view.Rows.Row(25);
            Assert.NotNull(row);
            list.SelectedItem = row;
            list.ScrollIntoView(row);
            host.Drain();

            var scroll = Inside<ScrollViewer>(list);
            var offset = scroll.VerticalOffset;
            Assert.True(offset > 0, "the list is scrolled");
            var container = Assert.IsType<ListBoxItem>(list.ItemContainerGenerator.ContainerFromItem(row));
            var realized = view.Rows.Select(r => list.ItemContainerGenerator.ContainerFromItem(r)).ToArray();
            Assert.Equal("item 25", Inside<TextBlock>(container).Text);
            var collectionChanges = 0;
            view.Rows.CollectionChanged += (_, _) => collectionChanges++;

            // The model replaces its whole list, as every model list is replaced; one element differs.
            store.Items = store.Items.SetItem(24, new ProbeItem(25, "renamed"));
            host.Drain();

            Assert.Equal(0, collectionChanges);
            Assert.Same(row, list.SelectedItem);
            Assert.Same(container, list.ItemContainerGenerator.ContainerFromItem(row));
            Assert.Equal(realized, view.Rows.Select(r => list.ItemContainerGenerator.ContainerFromItem(r)).ToArray());
            Assert.Equal(offset, scroll.VerticalOffset);
            Assert.Equal("renamed", Inside<TextBlock>(container).Text);

            // An element added elsewhere: the selected row and its element stay what they were.
            store.Items = store.Items.Insert(0, new ProbeItem(100, "new first"));
            host.Drain();
            Assert.Equal(1, collectionChanges);
            Assert.Same(row, list.SelectedItem);
            Assert.Same(container, list.ItemContainerGenerator.ContainerFromItem(row));
            Assert.Equal(41, list.Items.Count);
        });
    });

    // 3. A text box bound two-way keeps the text and the caret while the user types, whatever else changes.

    [Fact]
    public void AFocusedTwoWayTextBoxKeepsItsCaretAndText() => AppTest.Run(() =>
    {
        var store = new ProbeStore { Items = Items(2) };
        ViewHarness.Run(() => new ProbeView { Store = store }, null, host =>
        {
            var box = host.Find<TextBox>("TitleBox");
            _ = box.Focus();
            box.Text = "Hello world";
            box.CaretIndex = 5;
            // The write to the model refreshes the view, the box included.
            host.Drain();
            Assert.Equal("Hello world", store.Title);
            Assert.Equal("Hello world", box.Text);
            Assert.Equal(5, box.CaretIndex);

            // Something else changes in the model in the middle of typing.
            store.Items = store.Items.Add(new ProbeItem(3, "third"));
            host.Drain();
            Assert.Equal("Hello world", box.Text);
            Assert.Equal(5, box.CaretIndex);

            box.Select(2, 4);
            store.Items = store.Items.Add(new ProbeItem(4, "fourth"));
            ((ProbeView)host.View).Draft = "state";
            host.Drain();
            Assert.Equal(2, box.SelectionStart);
            Assert.Equal(4, box.SelectionLength);
            Assert.Equal("Hello world", box.Text);

            // A change of the text itself in the model still reaches the box.
            store.Title = "From the model";
            host.Drain();
            Assert.Equal("From the model", box.Text);
        });
    });

    [Fact]
    public void ATextBoxOnTheRealModelKeepsItsCaretAndText() => AppTest.Run(() =>
    {
        using var vault = new TestVault(new VaultDocument { Accounts = [TestVault.Account("Main"), TestVault.Account("Second")] });
        var model = vault.Model;
        ViewHarness.Run(() => new ModelProbeView(), model, host =>
        {
            var box = host.Find<TextBox>("SearchBox");
            _ = box.Focus();
            box.Text = "mai";
            box.CaretIndex = 1;
            host.Drain();
            Assert.Equal("mai", model.SearchText);
            Assert.Equal("1 of 2", host.Find<TextBlock>("ShownText").Text);
            Assert.Equal("mai", box.Text);
            Assert.Equal(1, box.CaretIndex);

            model.StatusMessage = "Copied";
            host.Drain();
            Assert.Equal("mai", box.Text);
            Assert.Equal(1, box.CaretIndex);
        });
    });

    // 4. The Guard clock ticks every second: only views that observe it are refreshed.

    [Fact]
    public void AClockTickRefreshesOnlyTheViewsThatObserveTheClock() => AppTest.Run(() =>
    {
        using var vault = new TestVault(new VaultDocument { Accounts = [TestVault.Account("Main", guard: true)] });
        var model = vault.Model;
        var clockView = new ModelProbeView(observesClock: true);
        var plainView = new ModelProbeView();
        ViewHarness.Run(() => new StackPanel { Children = { clockView, plainView } }, model, host =>
        {
            host.Drain();
            var clockBefore = clockView.Refreshes;
            var plainBefore = plainView.Refreshes;

            model.GuardClock.Update(59);
            host.Drain();
            Assert.Equal(clockBefore + 1, clockView.Refreshes);
            Assert.Equal(plainBefore, plainView.Refreshes);
            // A binding whose path goes through the clock follows it without help.
            Assert.Equal("1", Inside<StackPanel>(clockView).Children.OfType<TextBlock>().Single(t => t.Name == "SecondsText").Text);
            Assert.Equal("1", Inside<StackPanel>(plainView).Children.OfType<TextBlock>().Single(t => t.Name == "SecondsText").Text);

            model.GuardClock.Update(60);
            model.GuardClock.Update(60);
            host.Drain();
            Assert.Equal(clockBefore + 2, clockView.Refreshes);
            Assert.Equal(plainBefore, plainView.Refreshes);

            // A change of the model reaches both.
            model.StatusMessage = "Saved";
            host.Drain();
            Assert.Equal(clockBefore + 3, clockView.Refreshes);
            Assert.Equal(plainBefore + 1, plainView.Refreshes);
        });
    });
}
