using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Vault.App.Design;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct AccountSectionHeader: View` in Sources/VaultApp/Views.swift.
//
// Windows notes:
// - Swift keeps it a plain view "so the header can also be dragged"; a WPF button can be dragged, so it is a
//   button and the keyboard reaches it (Swift: .accessibilityAddTraits(.isButton), .accessibilityAction).
// - Option-click (fold or unfold every group) is Alt-click.
// - `drag.indicator == .into(section.id)` is the kit's DragReorder.IsDropInto on the header's slot.
// - The fold is not animated (withAnimation(.snappy)): the rows of the list appear and disappear at once.

/// <summary>A group's sticky title in the account list. Click folds it; Alt-click folds every group.</summary>
public partial class AccountSectionHeader : VaultView
{
    public static readonly DependencyProperty SectionProperty = Parameter<AccountSectionHeader, VaultModel.AccountSection>(nameof(Section));
    public static readonly DependencyProperty CollapsedProperty = Parameter<AccountSectionHeader, bool>(nameof(Collapsed), false);
    public static readonly DependencyProperty PinnedProperty = Parameter<AccountSectionHeader, bool>(nameof(Pinned), false);

    public AccountSectionHeader()
    {
        InitializeComponent();
    }

    public VaultModel.AccountSection? Section
    {
        get => (VaultModel.AccountSection?)GetValue(SectionProperty);
        set => SetValue(SectionProperty, value);
    }

    public bool Collapsed
    {
        get => (bool)GetValue(CollapsedProperty);
        set => SetValue(CollapsedProperty, value);
    }

    /// <summary>Whether the list pins its headers: the header then has the window's background, so rows do not show through.</summary>
    public bool Pinned
    {
        get => (bool)GetValue(PinnedProperty);
        set => SetValue(PinnedProperty, value);
    }

    /// <summary>Swift: <c>collapsed ? section.accounts.reduce(0) { $0 + model.pendingCount(for: $1) } : 0</c>.</summary>
    public int Pending => Collapsed && Section is { } section ? section.Accounts.Sum(Model.PendingCount) : 0;

    public int Count => Section?.Accounts.Count ?? 0;

    public string Letter => GroupTile.LetterFor(Section?.Group?.Name);

    public Brush? GroupFill => Section?.Group is { } group ? GroupBrushes.For(group.ColorHex) : null;

    public ImageSource? GroupLogo => Section?.Group?.LogoSVG is { } svg ? GroupLogoCache.Image(svg) : null;

    /// <summary>Swift: <c>.rotationEffect(.degrees(collapsed ? 0 : 90))</c>.</summary>
    public double ChevronRotation => Collapsed ? 0 : 90;

    /// <summary>Swift: <c>.opacity(model.isSearching ? 0 : 1)</c>.</summary>
    public double ChevronOpacity => Model.IsSearching ? 0 : 1;

    public string AccessibilityName => Section is { } section
        ? string.Create(CultureInfo.InvariantCulture, $"{section.Title}, {section.Accounts.Count} account{(section.Accounts.Count == 1 ? "" : "s")}")
        : "";

    public string AccessibilityValue => Collapsed ? "Collapsed" : "Expanded";

    private bool CanReorder => DragReorder.GetController(this) is not null && Model.CanReorder;

    /// <summary>Swift: <c>item: section.group.map { .group($0.id) }</c>: Ungrouped cannot be dragged. Null while reordering is not possible.</summary>
    public object? ReorderItem => CanReorder && Section?.Group is { } group ? new SidebarDrag.DragItem.Group(group.Id) : null;

    /// <summary>Swift: <c>key: section.id</c>. Null while reordering is not possible: the header then takes no drops.</summary>
    public string? ReorderKey => CanReorder ? Section?.Id : null;

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        // The list turned reordering on or off (allowsReorder).
        if (e.Property == DragReorder.ControllerProperty) Invalidate();
    }

    /// <summary>
    /// Swift's <c>.onTapGesture</c>. <paramref name="everyGroup"/> is
    /// <c>NSApp.currentEvent?.modifierFlags.contains(.option)</c>: Alt on Windows.
    /// </summary>
    internal void HandleTap(bool everyGroup)
    {
        if (Section is not { } section) return;
        if (everyGroup) Model.SetAllSectionsCollapsed(!Collapsed);
        else Model.ToggleSection(section.Id);
    }

    /// <summary>The items of the context menu, as it would open now.</summary>
    internal IReadOnlyList<Control> BuildMenu()
    {
        var model = Model;
        var items = new List<Control>
        {
            Item("CollapseAllMenuItem", "Collapse all", () => model.SetAllSectionsCollapsed(true),
                enabled: !(model.IsSearching || model.AllSectionsCollapsed)),
            Item("ExpandAllMenuItem", "Expand all", () => model.SetAllSectionsCollapsed(false),
                enabled: !(model.IsSearching || model.Preferences.CollapsedSections.Count == 0)),
            new Separator(),
        };
        if (Section?.Group is { } group)
        {
            var logo = new MenuItem { Name = "LogoMenuItem", Header = new TextBlock { Text = "Logo" } };
            foreach (var item in GroupLogoMenuItems.Create(this, group.LogoSVG, svg => model.SetGroupLogo(group.Id, svg))) _ = logo.Items.Add(item);
            items.Add(logo);
        }
        items.Add(Item("EditGroupsMenuItem", "Edit groups…", () => model.ShowingGroups = true));
        return items;
    }

    // A TextBlock header: a string header would make an underscore an access key.
    private static MenuItem Item(string name, string title, Action action, bool enabled = true)
    {
        var item = new MenuItem { Name = name, Header = new TextBlock { Text = title }, IsEnabled = enabled };
        item.Click += (_, _) => action();
        return item;
    }

    private void HeaderMenuOpening(object sender, ContextMenuEventArgs e)
    {
        HeaderMenu.Items.Clear();
        foreach (var item in BuildMenu()) _ = HeaderMenu.Items.Add(item);
    }

    private void HeaderClicked(object sender, RoutedEventArgs e) => HandleTap(Keyboard.Modifiers.HasFlag(ModifierKeys.Alt));
}
