using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Markup;
using Vault.App.Views;
using Vault.Core;

namespace Vault.App.Tests.Views;

// Small views and one observable object for the tests of the view layer. They are written the way a real
// view is written (parameters, state, SyncedList, bindings by name), only in code instead of XAML.

internal sealed record ProbeItem(int Id, string Name);

/// <summary>An observable object with a list, a text and a computed property that nothing announces by name.</summary>
internal sealed class ProbeStore : ModelObject
{
    private ValueList<ProbeItem> items = ValueList<ProbeItem>.Empty;
    private string title = "";

    public ValueList<ProbeItem> Items
    {
        get => items;
        set => SetProperty(ref items, value);
    }

    public string Title
    {
        get => title;
        set => SetProperty(ref title, value);
    }

    public string Summary => $"{Items.Count} items, title '{Title}'";
}

/// <summary>A view of a <see cref="ProbeStore"/>: a computed text, a two-way text box and a list.</summary>
internal sealed class ProbeView : AppView
{
    public static readonly DependencyProperty StoreProperty = Parameter<ProbeView, ProbeStore>(nameof(Store));
    public static readonly DependencyProperty PrefixProperty = Parameter<ProbeView, string>(nameof(Prefix), "");

    private string draft = "";

    public ProbeView()
    {
        Rows = SyncedList(() => Store?.Items ?? ValueList<ProbeItem>.Empty, item => item.Id);
        Observe(() => Store);
        OnChange(() => Store?.Title ?? "", (old, current) => TitleChanges.Add((old, current)));
        OnChange(() => Draft, (old, current) => DraftChanges.Add((old, current)), initial: true);

        var summary = new TextBlock { Name = "SummaryText" };
        _ = summary.SetBinding(TextBlock.TextProperty, new Binding(nameof(Summary)));
        var title = new TextBox { Name = "TitleBox", Width = 200 };
        _ = title.SetBinding(TextBox.TextProperty, new Binding("Store.Title") { Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged });
        var list = new ListBox { Name = "List", Height = 120, Width = 200 };
        _ = list.SetBinding(ItemsControl.ItemsSourceProperty, new Binding(nameof(Rows)));
        list.ItemTemplate = (DataTemplate)XamlReader.Parse(
            "<DataTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'><TextBlock Text='{Binding Value.Name}'/></DataTemplate>");
        var add = new Button { Name = "AddButton", Content = "Add" };
        add.Click += (_, _) =>
        {
            if (Store is { } store) store.Items = store.Items.Add(new ProbeItem(store.Items.Count + 1, "added"));
        };
        Content = new StackPanel { Children = { summary, title, list, add } };
    }

    public ProbeStore? Store
    {
        get => (ProbeStore?)GetValue(StoreProperty);
        set => SetValue(StoreProperty, value);
    }

    public string Prefix
    {
        get => (string)GetValue(PrefixProperty);
        set => SetValue(PrefixProperty, value);
    }

    /// <summary><c>@State</c>.</summary>
    public string Draft
    {
        get => draft;
        set => SetState(ref draft, value);
    }

    public KeyedList<int, ProbeItem> Rows { get; }

    /// <summary>A computed property of the view, as a Swift view has them.</summary>
    public string Summary => Prefix + (Store?.Summary ?? "no store") + Draft;

    public int Refreshes { get; private set; }

    public List<string> Lifetime { get; } = [];

    public List<(string Old, string New)> TitleChanges { get; } = [];

    public List<(string Old, string New)> DraftChanges { get; } = [];

    public VaultTask Start(Func<CancellationToken, Task> body) => StartTask(body);

    protected override void OnAppear() => Lifetime.Add("appear with " + Rows.Count + " rows");

    protected override void OnDisappear() => Lifetime.Add("disappear");

    protected override void OnRefresh() => Refreshes++;
}

/// <summary>A view of the real model, with or without the Guard clock.</summary>
internal sealed class ModelProbeView : VaultView
{
    public ModelProbeView(bool observesClock = false)
    {
        if (observesClock) Observe(() => Model.GuardClock);
        var shown = new TextBlock { Name = "ShownText" };
        _ = shown.SetBinding(TextBlock.TextProperty, new Binding(nameof(Shown)));
        var status = new TextBlock { Name = "StatusText" };
        _ = status.SetBinding(TextBlock.TextProperty, new Binding("Model.StatusMessage"));
        var seconds = new TextBlock { Name = "SecondsText" };
        _ = seconds.SetBinding(TextBlock.TextProperty, new Binding("Model.GuardClock.SecondsRemaining"));
        var search = new TextBox { Name = "SearchBox", Width = 200 };
        _ = search.SetBinding(TextBox.TextProperty, new Binding("Model.SearchText") { Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged });
        Content = new StackPanel { Children = { shown, status, seconds, search } };
    }

    public string Shown => $"{Model.FilteredAccounts.Count} of {Model.Accounts.Count}";

    public int Refreshes { get; private set; }

    public bool ShowsSheet
    {
        get;
        set => SetState(ref field, value);
    }

    public int SheetsMade { get; private set; }

    public int Dismissals { get; private set; }

    public FrameworkElement? SheetContent { get; private set; }

    public void EnableSheet() => SheetWhen(() => ShowsSheet, () =>
    {
        Dismissals++;
        ShowsSheet = false;
    }, () =>
    {
        SheetsMade++;
        SheetContent = new ModelProbeView { Width = 200, Height = 80 };
        return SheetContent;
    });

    public void CloseFromInside() => Dismiss();

    protected override void OnRefresh() => Refreshes++;
}
