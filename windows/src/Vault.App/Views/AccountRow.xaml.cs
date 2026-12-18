using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Vault.App.Design;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct AccountRow: View` in Sources/VaultApp/Views.swift.
//
// Windows notes:
// - The row is a button (the kit's RowButton), so the keyboard reaches it: Space and Enter do what a click does.
// - ⌘-click (add to or remove from the Cargo selection) is Ctrl-click.
// - The context menu is built each time it opens. The views Swift places in it are menu items here:
//   CargoAccountActions.MenuItems, BrowserLoginButton.MenuItem, BrowserMenu.MenuItem.
// - Drag reordering is the kit's DragReorder: the list above sets the controller (it is inherited), the row
//   offers itself as drag item and drop target while reordering is possible.

/// <summary>One account in the list: tile, name, login, confirmations pill and the Guard code.</summary>
public partial class AccountRow : VaultView
{
    public static readonly DependencyProperty AccountProperty = Parameter<AccountRow, Account>(nameof(Account));

    private bool pressedOnCode;

    public AccountRow()
    {
        InitializeComponent();
    }

    public Account? Account
    {
        get => (Account?)GetValue(AccountProperty);
        set => SetValue(AccountProperty, value);
    }

    /// <summary>Swift: <c>model.copiedID == account.id</c>.</summary>
    public bool Copied => Account is { } account && Model.CopiedID == account.Id;

    /// <summary>Swift: <c>model.selectedID == account.id || model.cargoSelection.contains(account.id)</c>.</summary>
    public bool IsSelected => Account is { } account && (Model.SelectedID == account.Id || Model.CargoSelection.Contains(account.Id));

    public bool IsArchived => Account?.Archived == true;

    public bool IsFavorite => Account?.IsFavorite == true;

    public string Initials => Account?.Initials ?? "";

    private Group? Group => Account is { } account ? Model.GroupFor(account) : null;

    /// <summary>The tile's color: the group's, or null for the gray of an account without a group.</summary>
    public Brush? GroupFill => Group is { } group ? GroupBrushes.For(group.ColorHex) : null;

    /// <summary>The group's logo when it has one that renders (Swift's AccountLogoTile), else null: the tile shows the initials.</summary>
    public ImageSource? GroupLogo => Group?.LogoSVG is { } svg ? GroupLogoCache.Image(svg) : null;

    /// <summary>Swift: <c>if !account.archived, let start = model.tradeHoldStarts[account.id]</c>.</summary>
    public DateTimeOffset? TradeHoldStart =>
        Account is { Archived: false } account && Model.TradeHoldStarts.TryGetValue(account.Id, out var start) ? start : null;

    public int PendingCount => Account is { } account ? Model.PendingCount(account) : 0;

    /// <summary>What a screen reader says for the row: the texts it shows (a SwiftUI row reads its children).</summary>
    public string AccessibilityName
    {
        get
        {
            if (Account is not { } account) return "";
            var name = account.DisplayName + ", " + account.Login;
            if (account.IsFavorite) name += ", Favorite";
            if (account.Archived) name += ", Archived";
            return name;
        }
    }

    /// <summary>Swift: <c>if enabled &amp;&amp; model.canReorder</c> (the list's allowsReorder arrives as the inherited controller).</summary>
    private bool CanReorder => DragReorder.GetController(this) is not null && Model.CanReorder;

    /// <summary>Swift: <c>SidebarReorderable(item: .account(account.id), …)</c>. Null while reordering is not possible.</summary>
    public object? ReorderItem => CanReorder && Account is { } account ? new SidebarDrag.DragItem.Account(account.Id) : null;

    /// <summary>Swift: <c>key: account.id.uuidString</c>. Null while reordering is not possible: the row then takes no drops.</summary>
    public string? ReorderKey => CanReorder && Account is { } account ? account.Id.UuidString() : null;

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        // The list turned reordering on or off (allowsReorder).
        if (e.Property == DragReorder.ControllerProperty) Invalidate();
    }

    /// <summary>
    /// Swift's <c>handleTap(copyCode:)</c>. <paramref name="commandDown"/> is
    /// <c>NSApp.currentEvent?.modifierFlags.contains(.command)</c>: Ctrl on Windows.
    /// </summary>
    internal void HandleTap(bool copyCode, bool commandDown)
    {
        if (Account is not { } account) return;
        if (account.Archived)
        {
            Model.CargoSelection = ValueSet<Guid>.Empty;
            Model.SelectedID = account.Id;
            return;
        }
        if (commandDown)
        {
            var selection = Model.CargoSelection;
            if (selection.Count == 0 && Model.SelectedID is { } selected) selection = selection.Insert(selected);
            selection = selection.Contains(account.Id) ? selection.Remove(account.Id) : selection.Insert(account.Id);
            Model.CargoSelection = selection;
            return;
        }
        Model.CargoSelection = ValueSet<Guid>.Empty;
        if (copyCode) Model.Copy(account);
        else Model.SelectedID = account.Id;
    }

    /// <summary>The items of the context menu, as it would open now. Empty without an account.</summary>
    internal IReadOnlyList<Control> BuildMenu()
    {
        if (Account is not { } account) return [];
        var model = Model;
        var id = account.Id;
        if (account.Archived) return [Item("RestoreMenuItem", "Restore", () => model.SetArchived(id, false))];

        var items = new List<Control>();
        // CargoAccountActions(service: model.cargo, ids: model.cargoSelection.contains(account.id) ? Array(model.cargoSelection) : [account.id])
        ValueList<Guid> ids = model.CargoSelection.Contains(id) ? model.CargoSelection.ToValueList() : [id];
        items.AddRange(CargoAccountActions.MenuItems(this, model.Cargo, ids));
        items.Add(new Separator());
        items.Add(BrowserLoginButton.MenuItem(model, account));
        items.Add(BrowserMenu.MenuItem(model, account));
        items.Add(new Separator());
        var openWindow = Windows.OpenWindow;
        items.Add(Item("OpenConfirmationsMenuItem", "Open confirmations", () => model.OpenConfirmations(id, openWindow)));
        items.Add(new Separator());
        items.Add(Item("CopyCodeMenuItem", "Copy code", () => model.Copy(account), enabled: account.HasGuard));
        // if account.hasGuard, model.tradeHoldStarts[account.id].flatMap({ TradeHold.remaining(from: $0, now: Date()) }) == nil
        var holdRunning = model.TradeHoldStarts.TryGetValue(id, out var start) && TradeHold.Remaining(start, DateTimeOffset.UtcNow) is not null;
        if (account.HasGuard && !holdRunning)
        {
            var title = string.Create(CultureInfo.InvariantCulture, $"Start {TradeHold.Days}-day trade hold");
            items.Add(Item("StartTradeHoldMenuItem", title, () => model.StartTradeHold(id)));
        }
        items.Add(Item("CopyLoginMenuItem", "Copy login", () => model.CopyText(account.Login)));
        items.Add(Item("CopyPasswordMenuItem", "Copy password", () => model.CopyText(account.Password), enabled: account.Password.Length != 0));
        items.Add(new Separator());
        items.Add(Item("OpenFolderMenuItem", "Open folder", () => model.OpenFolder(account)));
        items.Add(new Separator());
        items.Add(Item("ArchiveMenuItem", "Archive", () => model.SetArchived(id, true)));
        return items;
    }

    // A TextBlock header: a string header would make an underscore an access key.
    private static MenuItem Item(string name, string title, Action action, bool enabled = true)
    {
        var item = new MenuItem { Name = name, Header = new TextBlock { Text = title }, IsEnabled = enabled };
        item.Click += (_, _) => action();
        return item;
    }

    private void RowMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var items = BuildMenu();
        RowMenu.Items.Clear();
        foreach (var item in items) _ = RowMenu.Items.Add(item);
        // Nothing to show: no empty menu.
        if (items.Count == 0) e.Handled = true;
    }

    /// <summary>Remembers whether the press began on the code, for the click that follows.</summary>
    private void RowPressed(object sender, MouseButtonEventArgs e) =>
        pressedOnCode = e.OriginalSource is DependencyObject source && IsInside(source, CodeArea);

    /// <summary>A click from the keyboard is never a click on the code.</summary>
    private void RowKeyPressed(object sender, KeyEventArgs e) => pressedOnCode = false;

    /// <summary>
    /// Swift: <c>.onTapGesture { handleTap(copyCode: model.preferences.copyCodeOnClick) }</c> on the row and
    /// <c>.onTapGesture { handleTap(copyCode: true) }</c> on the code.
    /// </summary>
    private void RowClicked(object sender, RoutedEventArgs e)
    {
        // Click bubbles: a click on the confirmations pill inside the row is the pill's alone.
        if (!ReferenceEquals(e.OriginalSource, RowButton)) return;
        var onCode = pressedOnCode && !IsArchived;
        pressedOnCode = false;
        HandleTap(onCode || Model.Preferences.CopyCodeOnClick, Keyboard.Modifiers.HasFlag(ModifierKeys.Control));
    }

    private void PillClicked(object sender, RoutedEventArgs e)
    {
        // The pill is a button of its own (Swift: a Button inside the row takes the tap, the row's gesture does not run).
        e.Handled = true;
        if (Account is { } account) Model.OpenConfirmations(account.Id, Windows.OpenWindow);
    }

    private static bool IsInside(DependencyObject element, DependencyObject ancestor)
    {
        for (DependencyObject? current = element; current is not null; current = ParentOf(current))
        {
            if (ReferenceEquals(current, ancestor)) return true;
        }
        return false;
    }

    private static DependencyObject? ParentOf(DependencyObject element) =>
        element is Visual or System.Windows.Media.Media3D.Visual3D
            ? VisualTreeHelper.GetParent(element) ?? LogicalTreeHelper.GetParent(element)
            : LogicalTreeHelper.GetParent(element);
}

/// <summary>
/// <c>HStack { Text(name).lineLimit(1); star; badge }</c>: the first child gets the width the others leave and
/// cuts its text; the others keep their size and follow it directly (a WPF StackPanel would never cut the
/// text, a DockPanel would push the others to the far edge).
/// </summary>
public sealed class LeadingTextPanel : Panel
{
    protected override Size MeasureOverride(Size availableSize)
    {
        var children = InternalChildren;
        double trailing = 0;
        double height = 0;
        for (var i = 1; i < children.Count; i++)
        {
            children[i].Measure(new Size(double.PositiveInfinity, availableSize.Height));
            trailing += children[i].DesiredSize.Width;
            height = Math.Max(height, children[i].DesiredSize.Height);
        }
        double leading = 0;
        if (children.Count > 0)
        {
            var room = double.IsInfinity(availableSize.Width) ? double.PositiveInfinity : Math.Max(0, availableSize.Width - trailing);
            children[0].Measure(new Size(room, availableSize.Height));
            leading = children[0].DesiredSize.Width;
            height = Math.Max(height, children[0].DesiredSize.Height);
        }
        var width = leading + trailing;
        return new Size(double.IsInfinity(availableSize.Width) ? width : Math.Min(width, availableSize.Width), height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var children = InternalChildren;
        double trailing = 0;
        for (var i = 1; i < children.Count; i++) trailing += children[i].DesiredSize.Width;
        double x = 0;
        for (var i = 0; i < children.Count; i++)
        {
            var width = i == 0 ? Math.Min(children[0].DesiredSize.Width, Math.Max(0, finalSize.Width - trailing)) : children[i].DesiredSize.Width;
            children[i].Arrange(new Rect(x, 0, width, finalSize.Height));
            x += width;
        }
        return finalSize;
    }
}
