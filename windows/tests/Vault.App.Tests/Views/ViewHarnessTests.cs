using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Vault.App.Design;
using Vault.App.Tests.Support;
using Vault.App.Views;
using Vault.Core;

namespace Vault.App.Tests.Views;

/// <summary>The view harness itself: each automatic check must catch the mistake it is there for.</summary>
[Collection(WpfCollection.Name)]
public sealed class ViewHarnessTests
{
    private sealed class Numbers : ModelObject
    {
        private int count;
        private string name = "";

        public int Count
        {
            get => count;
            set => SetProperty(ref count, value);
        }

        public string Name
        {
            get => name;
            set => SetProperty(ref name, value);
        }
    }

    /// <summary>A view that hands a new list to its ItemsControl on every read: the mistake SyncedList prevents.</summary>
    private sealed class NoisyView : AppView
    {
        private readonly ProbeStore store;

        public NoisyView(ProbeStore store)
        {
            this.store = store;
            Observe(() => this.store);
            var list = new ItemsControl { Name = "List" };
            _ = list.SetBinding(ItemsControl.ItemsSourceProperty, new Binding(nameof(Items)));
            Content = list;
        }

        public List<ProbeItem> Items => [.. store.Items];
    }

    private static ProbeStore Store(int items = 2) => new()
    {
        Items = Enumerable.Range(1, items).Select(id => new ProbeItem(id, "item " + id)).ToValueList(),
    };

    [Fact]
    public void ABindingErrorFailsTheTest() => AppTest.Run(() =>
    {
        var text = new TextBlock();
        _ = text.SetBinding(TextBlock.TextProperty, new Binding("NoSuchProperty"));
        var error = Assert.Throws<InvalidOperationException>(() =>
            ViewHarness.Run(() => new Border { DataContext = new Numbers(), Child = text }, null));
        Assert.Contains("Binding:", error.Message);
        Assert.Contains("NoSuchProperty", error.Message);
    });

    [Fact]
    public void ATextBoxThatWritesOnLostFocusFailsTheTest() => AppTest.Run(() =>
    {
        var box = new TextBox { Name = "NameBox" };
        _ = box.SetBinding(TextBox.TextProperty, new Binding(nameof(Numbers.Name)));
        var error = Assert.Throws<InvalidOperationException>(() =>
            ViewHarness.Run(() => new Border { DataContext = new Numbers(), Child = box }, null));
        Assert.Contains("TextBox 'NameBox'", error.Message);
        Assert.Contains("UpdateSourceTrigger=PropertyChanged", error.Message);
    });

    [Fact]
    public void ATextBoxThatWritesToANumberFailsTheTest() => AppTest.Run(() =>
    {
        var box = new TextBox();
        _ = box.SetBinding(TextBox.TextProperty, new Binding(nameof(Numbers.Count)) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged });
        var error = Assert.Throws<InvalidOperationException>(() =>
            ViewHarness.Run(() => new Border { DataContext = new Numbers(), Child = box }, null));
        Assert.Contains("Numbers.Count", error.Message);
        Assert.Contains("Bind to a string property", error.Message);
    });

    [Fact]
    public void AOneWayTextBoxAndACorrectTwoWayTextBoxPass() => AppTest.Run(() =>
    {
        var shown = new TextBox { IsReadOnly = true };
        _ = shown.SetBinding(TextBox.TextProperty, new Binding(nameof(Numbers.Count)) { Mode = BindingMode.OneWay });
        var edited = new TextBox();
        _ = edited.SetBinding(TextBox.TextProperty, new Binding(nameof(Numbers.Name)) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged });
        ViewHarness.Run(() => new StackPanel { DataContext = new Numbers(), Children = { shown, edited } }, null);
    });

    [Fact]
    public void AListBoundStraightToAModelListFailsTheQuietRefreshCheck() => AppTest.Run(() =>
    {
        var error = Assert.Throws<InvalidOperationException>(() => ViewHarness.Run(() => new NoisyView(Store(3)), null));
        Assert.Contains("A refresh with nothing changed altered the view", error.Message);
        Assert.Contains("elements were rebuilt", error.Message);

        // The same view passes when the test says that it is meant to change by itself.
        ViewHarness.Run(() => new NoisyView(Store(3)), null, checkQuietRefresh: false);
    });

    [Fact]
    public void ClickAndTypeActAsTheUserDoes() => AppTest.Run(() =>
    {
        var store = Store();
        ViewHarness.Run(() => new ProbeView { Store = store }, null, host =>
        {
            host.Click("AddButton");
            Assert.Equal(3, store.Items.Count);

            host.Type("TitleBox", "typed");
            Assert.Equal("typed", store.Title);
            Assert.Equal(5, host.Find<TextBox>("TitleBox").CaretIndex);

            var button = host.Find<Button>("AddButton");
            button.IsEnabled = false;
            var disabled = Assert.Throws<InvalidOperationException>(() => host.Click("AddButton"));
            Assert.Contains("disabled", disabled.Message);
            button.IsEnabled = true;
            button.Visibility = Visibility.Collapsed;
            host.Drain();
            var hidden = Assert.Throws<InvalidOperationException>(() => host.Click("AddButton"));
            Assert.Contains("not visible", hidden.Message);
            button.Visibility = Visibility.Visible;
            Assert.Equal(3, store.Items.Count);

            var missing = Assert.Throws<InvalidOperationException>(() => host.Find<Button>("NoSuchButton"));
            Assert.Contains("AddButton", missing.Message);
            Assert.Null(host.TryFind<Button>("NoSuchButton"));
        });
    });

    [Fact]
    public void AViewIsShownAndDrawnWithBothPalettes() => AppTest.Run(() =>
    {
        var dark = new List<bool>();
        var views = new List<FrameworkElement>();
        ViewHarness.RunInLightAndDark(() =>
        {
            var view = new ProbeView { Store = Store() };
            views.Add(view);
            return view;
        }, null, host =>
        {
            dark.Add(AppTheme.IsDark);
            var bitmap = host.Render();
            Assert.True(bitmap.PixelWidth >= 200 && bitmap.PixelHeight >= 120, "the view has a size and can be drawn");
        });
        Assert.Equal([false, true], dark);
        Assert.Equal(2, views.Count);
        Assert.NotSame(views[0], views[1]);
        // The harness leaves the light palette behind, as StaTest starts with it.
        Assert.False(AppTheme.IsDark);
    });

    [Fact]
    public void TheHarnessPutsTheModelInScopeThroughARealAppWindow() => AppTest.Run(() =>
    {
        using var vault = new TestVault(new VaultDocument { Accounts = [TestVault.Account("Main")] });
        ViewHarness.Run(() => new ModelProbeView(), vault.Model, host =>
        {
            _ = Assert.IsType<VaultWindow>(host.Window);
            Assert.Same(vault.Model, host.Model);
            Assert.False(host.Window.IsActive);
            Assert.Empty(host.TakeBindingErrors());
            host.AssertQuietRefresh(vault.Model.GuardClock);
        });
    });
}
