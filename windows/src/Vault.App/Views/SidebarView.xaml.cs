using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Vault.App.Design;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct SidebarView: View` in Sources/VaultApp/SidebarView.swift. Its private pieces: SidebarEntry and
// SidebarSymbolTile are SidebarEntry.xaml; SidebarBackground is the kit's SidebarBackgroundBrush.

/// <summary>
/// Expanded mode's left column: All accounts, Favorites, Customer ledger, the groups, Archive, Recently deleted,
/// settings and lock. Reads only local counts. It never contacts Steam and shows no confirmation counts.
/// </summary>
public partial class SidebarView : VaultView
{
    public SidebarView()
    {
        InitializeComponent();
        GroupEntries = SyncedList(
            () => Model.Groups.Select(group => new GroupEntry(group, Model.AccountCount(group.Id), Filter == new VaultModel.ListFilter.Group(group.Id))),
            entry => entry.Group.Id);
    }

    /// <summary>Swift: <c>ForEach(model.groups, id: \.id)</c>.</summary>
    public KeyedList<Guid, GroupEntry> GroupEntries { get; }

    private VaultModel.ListFilter Filter => Model.CurrentListFilter;

    /// <summary>Swift: <c>model.accountCount(inGroup: nil)</c>.</summary>
    public int AllCount => Model.AccountCount(null);

    public bool AllSelected => Filter == new VaultModel.ListFilter.Group(null);

    public bool FavoritesSelected => Filter is VaultModel.ListFilter.Favorites;

    public bool CustomersSelected => Filter is VaultModel.ListFilter.Customers;

    public bool UngroupedSelected => Filter is VaultModel.ListFilter.Ungrouped;

    public bool ArchivedSelected => Filter is VaultModel.ListFilter.Archived;

    public bool DeletedSelected => Filter is VaultModel.ListFilter.Deleted;

    /// <summary>Swift: <c>if loose > 0 || model.listFilter == .ungrouped</c>.</summary>
    public bool ShowsUngrouped => Model.UngroupedCount > 0 || UngroupedSelected;

    public int DeletedCount => Model.DeletedEntries.Count;

    public string LockSymbol => Model.Unlocked ? "lock" : "lock.open";

    public string LockTitle => Model.Unlocked ? "Lock" : "Unlock";

    public string LockName => Model.Unlocked ? "Lock Vault" : "Unlock Vault";

    /// <summary>The items of a group entry's context menu, as it would open now.</summary>
    internal IReadOnlyList<Control> BuildGroupMenu(Group group)
    {
        ArgumentNullException.ThrowIfNull(group);
        var model = Model;
        var logo = new MenuItem { Name = "LogoMenuItem", Header = new TextBlock { Text = "Logo" } };
        foreach (var item in GroupLogoMenuItems.Create(this, group.LogoSVG, svg => model.SetGroupLogo(group.Id, svg))) _ = logo.Items.Add(item);
        var edit = new MenuItem { Name = "EditGroupsMenuItem", Header = new TextBlock { Text = "Edit groups…" } };
        edit.Click += (_, _) => model.ShowingGroups = true;
        return [logo, edit];
    }

    private void AllAccountsClicked(object sender, RoutedEventArgs e) => Model.ShowList(new VaultModel.ListFilter.Group(null));

    private void FavoritesClicked(object sender, RoutedEventArgs e) => Model.ShowList(new VaultModel.ListFilter.Favorites());

    private void CustomersClicked(object sender, RoutedEventArgs e) => Model.ShowList(new VaultModel.ListFilter.Customers());

    private void UngroupedClicked(object sender, RoutedEventArgs e) => Model.ShowList(new VaultModel.ListFilter.Ungrouped());

    private void ArchiveClicked(object sender, RoutedEventArgs e) => Model.ShowList(new VaultModel.ListFilter.Archived());

    private void DeletedClicked(object sender, RoutedEventArgs e) => Model.ShowList(new VaultModel.ListFilter.Deleted());

    private void GroupClicked(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is KeyedRow<Guid, GroupEntry> row) Model.ShowList(new VaultModel.ListFilter.Group(row.Key));
    }

    private void GroupMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var entry = (SidebarEntry)sender;
        // .contextMenu { … }.disabled(locked): no menu while locked.
        if (!Model.Unlocked || entry.DataContext is not KeyedRow<Guid, GroupEntry> row || entry.ContextMenu is not { } menu)
        {
            e.Handled = true;
            return;
        }
        menu.Items.Clear();
        foreach (var item in BuildGroupMenu(row.Value.Group)) _ = menu.Items.Add(item);
    }

    /// <summary>The context menu of "Ungrouped", as it would open now: <c>Button("Edit groups…")</c>.</summary>
    internal IReadOnlyList<Control> BuildUngroupedMenu()
    {
        var model = Model;
        var edit = new MenuItem { Name = "UngroupedEditGroupsMenuItem", Header = new TextBlock { Text = "Edit groups…" } };
        edit.Click += (_, _) => model.ShowingGroups = true;
        return [edit];
    }

    private void UngroupedMenuOpening(object sender, ContextMenuEventArgs e)
    {
        // .contextMenu { … }.disabled(locked): no menu while locked.
        if (!Model.Unlocked || ((SidebarEntry)sender).ContextMenu is not { } menu)
        {
            e.Handled = true;
            return;
        }
        menu.Items.Clear();
        foreach (var item in BuildUngroupedMenu()) _ = menu.Items.Add(item);
    }

    /// <summary>Swift's <c>SettingsLink</c>.</summary>
    private void SettingsClicked(object sender, RoutedEventArgs e) => Windows.OpenSettings();

    private void LockClicked(object sender, RoutedEventArgs e)
    {
        if (Model.Unlocked) Model.Lock();
        else Model.Unlock();
    }

    /// <summary>One group of the sidebar: the group, its account count, whether its list is showing, and its tile.</summary>
    public sealed record GroupEntry(Group Group, int Count, bool Selected)
    {
        public string Letter => GroupTile.LetterFor(Group.Name);

        public Brush Fill => GroupBrushes.For(Group.ColorHex);

        /// <summary>The group's logo, from the cache (the same object on every read), or null.</summary>
        public ImageSource? Logo => Group.LogoSVG is { } svg ? GroupLogoCache.Image(svg) : null;
    }
}
