using System.Windows;
using System.Windows.Media;
using Vault.App.Design;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct GroupChips: View` and `private struct GroupChip` in Sources/VaultApp/GroupChips.swift.
// GroupChip (a plain button with RowHighlight-like fills, hover, .help and .accessibilityLabel) is the kit's
// ChipButton style with ui:Ui.IsSelected, AutomationProperties.Name and ui:Ui.Help.

/// <summary>The row of group chips above the account list in compact mode.</summary>
public partial class GroupChips : VaultView
{
    public GroupChips()
    {
        InitializeComponent();
        Chips = SyncedList(() => Model.Groups.Select(group => new ChipItem(group, Filter == new VaultModel.ListFilter.Group(group.Id))),
            item => item.Group.Id);
    }

    /// <summary>The chips of the groups, in the model's order.</summary>
    public KeyedList<Guid, ChipItem> Chips { get; }

    private VaultModel.ListFilter Filter => Model.CurrentListFilter;

    public bool AllSelected => Filter == new VaultModel.ListFilter.Group(null);

    public bool FavoritesSelected => Filter is VaultModel.ListFilter.Favorites;

    public bool UngroupedSelected => Filter is VaultModel.ListFilter.Ungrouped;

    /// <summary>Swift: <c>if model.favoritesCount > 0 || filter == .favorites</c>.</summary>
    public bool ShowsFavorites => Model.FavoritesCount > 0 || FavoritesSelected;

    /// <summary>Swift: <c>if model.ungroupedCount > 0 || filter == .ungrouped</c>.</summary>
    public bool ShowsUngrouped => Model.UngroupedCount > 0 || UngroupedSelected;

    private void AllClicked(object sender, RoutedEventArgs e) => Model.ShowList(new VaultModel.ListFilter.Group(null));

    private void FavoritesClicked(object sender, RoutedEventArgs e) => Model.ShowList(new VaultModel.ListFilter.Favorites());

    private void UngroupedClicked(object sender, RoutedEventArgs e) => Model.ShowList(new VaultModel.ListFilter.Ungrouped());

    private void GroupClicked(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is KeyedRow<Guid, ChipItem> row) Model.ShowList(new VaultModel.ListFilter.Group(row.Key));
    }

    /// <summary>One group chip: the group, whether it is the list shown, and its tile (Swift's <c>GroupTile(group:size: 14)</c>).</summary>
    public sealed record ChipItem(Group Group, bool Selected)
    {
        /// <summary>The tile's letter (Swift: the group name's first letter, upper-cased).</summary>
        public string Letter => GroupTile.LetterFor(Group.Name);

        /// <summary>The group's logo, from the cache (the same object on every read), or null.</summary>
        public ImageSource? Logo => Group.LogoSVG is { } svg ? GroupLogoCache.Image(svg) : null;
    }
}
