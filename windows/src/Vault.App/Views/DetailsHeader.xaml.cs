using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Vault.App.Design;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct DetailsHeader<Name: View>: View` in Sources/VaultApp/DetailsHeader.swift.
//
// The account header shown above the tabs on every details tab: logo tile, name, a grey
// "Group · <calendar> created date" line and a small toolbar (Confirmations, star, "…" menu).
// The name slot is editable on the Account information tab (AccountEditor owns that edit)
// and plain text elsewhere, with the same font and height so switching tabs doesn't shift.
// Privacy: the toolbar only opens the existing Confirmations window; nothing here checks Steam.
//
// NameContent is an element the caller makes. It is shown inside this view, so it inherits this view as its
// DataContext: a caller binds it to its own properties with an explicit source
// (RelativeSource AncestorType=v:AccountEditor, or ElementName).

/// <summary>The header of the details column: logo, name, Confirmations, star and the "…" menu.</summary>
public partial class DetailsHeader : VaultView
{
    public static readonly DependencyProperty AccountProperty = Parameter<DetailsHeader, Account>(nameof(Account));
    public static readonly DependencyProperty GroupIDProperty = Parameter<DetailsHeader, ValueBinding<Guid?>>(nameof(GroupID));
    public static readonly DependencyProperty ShowsToolbarProperty = Parameter<DetailsHeader, bool>(nameof(ShowsToolbar), true);
    public static readonly DependencyProperty NameContentProperty = Parameter<DetailsHeader, object>(nameof(NameContent));

    public DetailsHeader()
    {
        InitializeComponent();
    }

    public Account? Account
    {
        get => (Account?)GetValue(AccountProperty);
        set => SetValue(AccountProperty, value);
    }

    public ValueBinding<Guid?>? GroupID
    {
        get => (ValueBinding<Guid?>?)GetValue(GroupIDProperty);
        set => SetValue(GroupIDProperty, value);
    }

    public bool ShowsToolbar
    {
        get => (bool)GetValue(ShowsToolbarProperty);
        set => SetValue(ShowsToolbarProperty, value);
    }

    public object? NameContent
    {
        get => (object?)GetValue(NameContentProperty);
        set => SetValue(NameContentProperty, value);
    }

    // Swift: `groupID: Binding<UUID?>?` (the group picker in the "…" menu writes through it), `showsToolbar` (false for
    // archived accounts: no Confirmations, star or "…" menu) and the `name` view builder, here NameContent
    // (FrameworkElement.Name is taken).

    /// <summary>Stars only change through model.toggleFavorite, so they are read from the live account.</summary>
    public Account? Live => Account is { } account ? Model.Accounts.FirstOrDefault(a => a.Id == account.Id) ?? account : null;

    private Group? Group => Account is { } account ? Model.GroupFor(account) : null;

    /// <summary>The group color of the logo tile (Swift <c>Color(hex:)</c>); null, the ungrouped gray, without a group.</summary>
    public Brush? GroupFill => GroupBrushes.For(Group?.ColorHex);

    /// <summary>The group's logo; the tile shows it instead of the initials when the group has one that can be drawn.</summary>
    public ImageSource? GroupLogo => Group?.LogoSVG is { } svg ? GroupLogoCache.Image(svg) : null;

    public bool IsArchived => Account?.Archived == true;

    /// <summary>Swift: <c>Text("\(groupName) ·")</c>.</summary>
    public string GroupLine => $"{Model.Groups.FirstOrDefault(g => g.Id == Account?.GroupID)?.Name ?? "Ungrouped"} ·";

    public string CreatedText => Account is { } account ? AccountDateText.Abbreviated(account.CreatedAt) : "";

    public string? CreatedHelp => Account is { } account ? "Created " + AccountDateText.CompleteStandardTime(account.CreatedAt) : null;

    public int PendingCount => Live is { } live ? Model.PendingCount(live) : 0;

    /// <summary>ConfirmationsButton and FavoriteButton: <c>.disabled(!model.unlocked || account.archived)</c> (the live account).</summary>
    public bool ToolbarEnabled => Model.Unlocked && Live?.Archived == false;

    public bool ShowsArchivedTag => !ShowsToolbar && IsArchived;

    private void ConfirmationsClicked(object sender, RoutedEventArgs e)
    {
        if (Account is { } account) Model.OpenConfirmations(account.Id, Windows.OpenWindow);
    }

    private void FavoriteClicked(object sender, RoutedEventArgs e)
    {
        if (Account is { } account) Model.ToggleFavorite(account.Id);
    }

    /// <summary>Swift's <c>moreMenu</c>, built from the account and groups as they are when the menu opens.</summary>
    private void MoreMenuOpened(object sender, RoutedEventArgs e) => FillMoreMenu();

    internal void FillMoreMenu()
    {
        MoreMenu.Items.Clear();
        if (Account is not { } account) return;
        if (GroupID is { } groupID)
        {
            // Picker("Move to group", selection: groupID).pickerStyle(.menu): a submenu with a check on the current choice.
            var picker = new MenuItem { Name = "MoveToGroupMenuItem", Header = PlainHeader("Move to group") };
            var current = groupID.Value;
            _ = picker.Items.Add(GroupChoice(groupID, "Ungrouped", null, current));
            foreach (var group in Model.Groups) _ = picker.Items.Add(GroupChoice(groupID, group.Name, group.Id, current));
            _ = MoreMenu.Items.Add(picker);
        }
        var cargo = new MenuItem { Name = "CargoMenuItem", Header = PlainHeader("Cargo") };
        foreach (var item in CargoAccountActions.MenuItems(this, Model.Cargo, [account.Id])) _ = cargo.Items.Add(item);
        _ = MoreMenu.Items.Add(cargo);
        _ = MoreMenu.Items.Add(new Separator());
        var openFolder = new MenuItem { Name = "OpenFolderMenuItem", Header = PlainHeader("Open folder") };
        Ui.SetHelp(openFolder, "Open this account's folder in File Explorer. Anything you put there is imported into Vault automatically.");
        openFolder.Click += (_, _) =>
        {
            if (Account is { } shown) Model.OpenFolder(shown);
        };
        _ = MoreMenu.Items.Add(openFolder);
    }

    private static MenuItem GroupChoice(ValueBinding<Guid?> binding, string name, Guid? id, Guid? current)
    {
        var item = new MenuItem { Header = PlainHeader(name), IsCheckable = true, IsChecked = id == current };
        // A checkable item unchecks itself when clicked again; the picker keeps its choice.
        item.Click += (_, _) =>
        {
            item.IsChecked = true;
            binding.Value = id;
        };
        return item;
    }

    // A TextBlock, not a string: a string header would turn an underscore into an access key.
    private static TextBlock PlainHeader(string text) => new() { Text = text };
}
