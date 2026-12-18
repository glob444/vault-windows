using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Vault.App.Design;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct AccountList: View` and `struct EmptyState: View` in Sources/VaultApp/Views.swift, and of
// `struct SidebarDropDelegate` in Sources/VaultApp/SidebarDrag.swift (Resolve, Perform, EngineConfirmation).
//
// Windows notes:
// - The three lists Swift builds (sections, plain, deleted) are one virtualized list of rows of several kinds
//   (WPF's LazyVStack), so a large vault costs only the rows on screen.
// - Pinned section headers: a second header laid over the top of the list, because a virtualized row cannot
//   stay on screen after it scrolled out.
// - withAnimation(.snappy) around folding and moving is not ported: rows appear and move at once.
// - Drag reordering is the kit's DragReorder; `SidebarDrag` mirrors its state and holds the pending engine move.

/// <summary>A row of the account list: a section header, an account, a section footer, a deleted account or padding.</summary>
public abstract record AccountListRow(string Key);

public sealed record AccountListHeaderRow(VaultModel.AccountSection Section, bool Collapsed) : AccountListRow("header:" + Section.Id);

/// <param name="Account">The account.</param>
/// <param name="SectionId">The section the row is in, or null in a list without sections.</param>
public sealed record AccountListAccountRow(Account Account, string? SectionId) : AccountListRow("account:" + Account.Id.ToString("D"));

public sealed record AccountListFooterRow(string SectionId) : AccountListRow("footer:" + SectionId);

public sealed record AccountListDeletedRow(HistoryEntry Entry) : AccountListRow("deleted:" + Entry.Id.ToString("D"));

public sealed record AccountListPadRow(string Name) : AccountListRow("pad:" + Name);

/// <summary>The account list with its search field, sections and rows; also the content of the tray popover.</summary>
public partial class AccountList : VaultView
{
    public static readonly DependencyProperty ShowAddProperty = Parameter<AccountList, bool>(nameof(ShowAdd), false, twoWay: true);
    public static readonly DependencyProperty PinsSectionHeadersProperty = Parameter<AccountList, bool>(nameof(PinsSectionHeaders), true);
    public static readonly DependencyProperty AllowsReorderProperty = Parameter<AccountList, bool>(nameof(AllowsReorder), true);
    public static readonly DependencyProperty InPopoverProperty = Parameter<AccountList, bool>(nameof(InPopover), false);

    /// <summary>The height of a section header's slot (26 and twice 2 of padding).</summary>
    private const double HeaderHeight = 30;

    private readonly DragReorder reorder = new();
    private readonly Dictionary<VaultPreferencesAccountSort, MenuItem> sortItems = [];
    private ScrollViewer? scroller;
    private VaultModel.AccountSection? pinnedSection;
    private bool pinUpdateQueued;
    private ListKind? kind;

    public AccountList()
    {
        InitializeComponent();
        reorder.Resolve = Resolve;
        reorder.PropertyChanged += ReorderChanged;
        Rows = SyncedList(BuildRows, row => row.Key);
        Observe(() => Drag);
        BuildSortMenu();
        // .alert("Move to a group with engine access?", isPresented: drag.pendingEngineMove != nil, presenting: drag.pendingEngineMove)
        OnChange(() => Drag.PendingEngineMove, (_, move) =>
        {
            if (move is not null) ConfirmEngineMove(move);
        }, initial: true);
        // Swift builds a ScrollView of its own for each kind of list, so a change of kind starts at the top.
        OnChange(() => Kind, () => scroller?.ScrollToTop());
    }

    public bool ShowAdd
    {
        get => (bool)GetValue(ShowAddProperty);
        set => SetValue(ShowAddProperty, value);
    }

    /// <summary>The tray popover turns this off (in Swift it sits on a translucent background, where a pinned header would show as a slab).</summary>
    public bool PinsSectionHeaders
    {
        get => (bool)GetValue(PinsSectionHeadersProperty);
        set => SetValue(PinsSectionHeadersProperty, value);
    }

    /// <summary>Drag to reorder accounts and groups. The tray popover turns it off.</summary>
    public bool AllowsReorder
    {
        get => (bool)GetValue(AllowsReorderProperty);
        set => SetValue(AllowsReorderProperty, value);
    }

    /// <summary>The tray popover has no sidebar, so it gets the compact header (chips, Archived menu) whatever the main window's mode is.</summary>
    public bool InPopover
    {
        get => (bool)GetValue(InPopoverProperty);
        set => SetValue(InPopoverProperty, value);
    }

    /// <summary>Swift's <c>@StateObject private var drag = SidebarDrag()</c>.</summary>
    public SidebarDrag Drag { get; } = new();

    /// <summary>The rows of the list, of whichever kind is showing.</summary>
    public KeyedList<string, AccountListRow> Rows { get; }

    /// <summary>The kit's drag controller, for the rows and headers below; null when the list does not allow reordering.</summary>
    public DragReorder? ReorderController => AllowsReorder ? reorder : null;

    /// <summary>No sidebar next to the list: compact main window or the popover.</summary>
    public bool Compact => InPopover || !Model.ShowDetails;

    // MARK: Header

    private bool Folded => Model.AllSectionsCollapsed;

    /// <summary>Swift: <c>if model.showsSectionHeaders &amp;&amp; !model.deletedFilter</c>.</summary>
    public bool ShowsFoldAll => Model.ShowsSectionHeaders && !Model.DeletedFilter;

    public string FoldSymbol => Folded ? "rectangle.expand.vertical" : "rectangle.compress.vertical";

    public string FoldTitle => Folded ? "Expand all groups" : "Collapse all groups";

    public string SortHelp => "Sort: " + Model.Preferences.AccountSort.Label();

    public string ArchiveSymbol => Model.ArchivedFilter || Model.DeletedFilter ? "archivebox.fill" : "archivebox";

    public string ArchivedMenuTitle => string.Create(CultureInfo.InvariantCulture, $"Archived ({Model.ArchivedCount})");

    public string DeletedMenuTitle => string.Create(CultureInfo.InvariantCulture, $"Deleted ({Model.DeletedEntries.Count})");

    // MARK: Under the header

    public bool ShowsBackBar => Model.ArchivedFilter || Model.DeletedFilter;

    public string BackBarTitle => Model.DeletedFilter ? "Deleted" : "Archived";

    public bool ShowsChips => !ShowsBackBar && Compact;

    public bool ShowsTitle => !ShowsBackBar && !Compact;

    /// <summary>Swift's <c>listTitle</c>: the group the sidebar picked, if the list is a group's.</summary>
    private Group? TitleGroup =>
        Model.CurrentListFilter is VaultModel.ListFilter.Group { Id: { } id } ? Model.Groups.FirstOrDefault(group => group.Id == id) : null;

    public string TitleName => TitleGroup is { } group ? group.Name
        : Model.CurrentListFilter is VaultModel.ListFilter.Favorites ? "Favorites"
        : Model.CurrentListFilter is VaultModel.ListFilter.Ungrouped ? "Ungrouped"
        : "All accounts";

    public int TitleCount => Model.FilteredAccounts.Count;

    public bool TitleShowsTile => TitleGroup is not null || Model.CurrentListFilter is VaultModel.ListFilter.Ungrouped;

    public bool TitleShowsStar => !TitleShowsTile && Model.CurrentListFilter is VaultModel.ListFilter.Favorites;

    public bool TitleShowsStack => !TitleShowsTile && !TitleShowsStar;

    public string TitleLetter => GroupTile.LetterFor(TitleGroup?.Name);

    public Brush? TitleFill => TitleGroup is { } group ? GroupBrushes.For(group.ColorHex) : null;

    public ImageSource? TitleLogo => TitleGroup?.LogoSVG is { } svg ? GroupLogoCache.Image(svg) : null;

    public string TitleAccessibilityName =>
        string.Create(CultureInfo.InvariantCulture, $"{TitleName}, {TitleCount} account{(TitleCount == 1 ? "" : "s")}");

    // MARK: The list

    private enum ListKind { NoDeleted, Deleted, Empty, Sections, Plain }

    /// <summary>
    /// Which of Swift's branches shows. Kept for the length of a refresh (several bindings ask, and each answer
    /// filters and sorts the accounts); <see cref="BuildRows"/>, the first step of every refresh, works it out anew.
    /// </summary>
    private ListKind Kind => kind ??= CurrentKind();

    private ListKind CurrentKind()
    {
        if (Model.DeletedFilter) return Model.FilteredDeletedEntries.Count == 0 ? ListKind.NoDeleted : ListKind.Deleted;
        if (Model.FilteredAccounts.Count == 0) return ListKind.Empty;
        return Model.AccountSections.Any(section => section.Group is not null) ? ListKind.Sections : ListKind.Plain;
    }

    public bool ShowsNoDeleted => Kind == ListKind.NoDeleted;

    public bool ShowsEmptyState => Kind == ListKind.Empty;

    public bool ShowsRows => Kind is ListKind.Deleted or ListKind.Sections or ListKind.Plain;

    /// <summary>Swift: <c>model.accounts.isEmpty</c>: nothing in the vault, rather than nothing that matches.</summary>
    public bool VaultIsEmpty => Model.Accounts.Count == 0;

    public string EmptySymbol => VaultIsEmpty ? "tray" : "magnifyingglass";

    public string EmptyTitle => VaultIsEmpty ? "No accounts yet" : "Nothing matches";

    public bool ShowsImportFromSda => VaultIsEmpty && Model.SdaStoreDetected;

    private IEnumerable<AccountListRow> BuildRows()
    {
        var model = Model;
        var rows = new List<AccountListRow>();
        kind = null;
        switch (Kind)
        {
            case ListKind.Deleted:
                rows.Add(new AccountListPadRow("top"));
                rows.AddRange(model.FilteredDeletedEntries.Select(entry => new AccountListDeletedRow(entry)));
                rows.Add(new AccountListPadRow("bottom"));
                break;
            case ListKind.Sections:
                foreach (var section in model.AccountSections)
                {
                    var collapsed = model.IsCollapsed(section);
                    rows.Add(new AccountListHeaderRow(section, collapsed));
                    if (!collapsed) rows.AddRange(section.Accounts.Select(account => new AccountListAccountRow(account, section.Id)));
                    rows.Add(new AccountListFooterRow(section.Id));
                }
                break;
            case ListKind.Plain:
                rows.Add(new AccountListPadRow("top"));
                rows.AddRange(model.FilteredAccounts.Select(account => new AccountListAccountRow(account, null)));
                rows.Add(new AccountListPadRow("bottom"));
                break;
            case ListKind.NoDeleted:
            case ListKind.Empty:
            default:
                break;
        }
        return rows;
    }

    // MARK: Pinned header

    /// <summary>The section whose header is laid over the top of the list now, or null.</summary>
    public VaultModel.AccountSection? PinnedSection => pinnedSection;

    public bool PinnedCollapsed => pinnedSection is { } section && Model.IsCollapsed(section);

    public bool ShowsPinnedHeader => pinnedSection is not null;

    protected override void OnRefresh()
    {
        foreach (var (sort, item) in sortItems) item.IsChecked = Model.Preferences.AccountSort == sort;
        reorder.IsEnabled = AllowsReorder && Model.CanReorder;
        QueuePinnedHeaderUpdate();
    }

    /// <summary>After the layout that follows a refresh: the rows are where they will be drawn.</summary>
    private void QueuePinnedHeaderUpdate()
    {
        if (pinUpdateQueued) return;
        pinUpdateQueued = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            pinUpdateQueued = false;
            UpdatePinnedHeader();
        }));
    }

    /// <summary>
    /// SwiftUI's pinned section header: the header of the section that lies across the top edge of the list is
    /// shown there, and the next section's header pushes it out as it arrives.
    /// </summary>
    internal void UpdatePinnedHeader()
    {
        VaultModel.AccountSection? section = null;
        double shift = 0;
        if (IsLive && PinsSectionHeaders && scroller is { } viewer && RowList.IsVisible && Kind == ListKind.Sections)
        {
            AccountListRow? top = null;
            var topEdge = 0.0;
            var nextHeader = double.PositiveInfinity;
            foreach (var container in RealizedRows(viewer))
            {
                if (container.DataContext is not KeyedRow<string, AccountListRow> row || container.ActualHeight <= 0) continue;
                var y = container.TranslatePoint(default, viewer).Y;
                if (y <= 0 && y + container.ActualHeight > 0)
                {
                    top = row.Value;
                    topEdge = y;
                }
                else if (y > 0 && row.Value is AccountListHeaderRow)
                {
                    nextHeader = Math.Min(nextHeader, y);
                }
            }
            var id = top switch
            {
                // A header that is exactly in its place needs no second one on top of it.
                AccountListHeaderRow when topEdge >= 0 => null,
                AccountListHeaderRow header => header.Section.Id,
                AccountListAccountRow account => account.SectionId,
                AccountListFooterRow footer => footer.SectionId,
                _ => null,
            };
            if (id is not null) section = Model.AccountSections.FirstOrDefault(candidate => candidate.Id == id);
            if (section is not null) shift = Math.Min(0, nextHeader - HeaderHeight);
        }
        if (PinnedHeader.RenderTransform is not TranslateTransform translate || translate.IsFrozen)
        {
            translate = new TranslateTransform();
            PinnedHeader.RenderTransform = translate;
        }
        translate.Y = shift;
        _ = SetState(ref pinnedSection, section);
    }

    private static IEnumerable<FrameworkElement> RealizedRows(ScrollViewer viewer)
    {
        if (FindPanel(viewer) is not { } panel) yield break;
        foreach (var child in panel.Children)
        {
            if (child is FrameworkElement element) yield return element;
        }
    }

    private static VirtualizingStackPanel? FindPanel(DependencyObject parent)
    {
        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is VirtualizingStackPanel panel) return panel;
            if (FindPanel(child) is { } found) return found;
        }
        return null;
    }

    private void RowScrollerLoaded(object sender, RoutedEventArgs e)
    {
        scroller = (ScrollViewer)sender;
        QueuePinnedHeaderUpdate();
    }

    private void RowsScrolled(object sender, ScrollChangedEventArgs e)
    {
        scroller = (ScrollViewer)sender;
        UpdatePinnedHeader();
    }

    private void ListAreaSizeChanged(object sender, SizeChangedEventArgs e) => QueuePinnedHeaderUpdate();

    // MARK: Actions

    /// <summary>Swift: <c>model.setAllSectionsCollapsed(!folded)</c>.</summary>
    private void FoldAllClicked(object sender, RoutedEventArgs e) => Model.SetAllSectionsCollapsed(!Folded);

    private void ShowArchivedClicked(object sender, RoutedEventArgs e) => Model.ShowList(new VaultModel.ListFilter.Archived());

    private void ShowDeletedClicked(object sender, RoutedEventArgs e) => Model.ShowList(new VaultModel.ListFilter.Deleted());

    private void AllAccountsClicked(object sender, RoutedEventArgs e) => Model.ShowList(new VaultModel.ListFilter.Group(null));

    private void ImportFromSdaClicked(object sender, RoutedEventArgs e) => Model.ImportFromSDA();

    private void ImportFilesClicked(object sender, RoutedEventArgs e) => Model.ImportFiles();

    /// <summary>Swift: <c>showAdd = true</c>. A current value, so the binding the parent set stays and carries it back.</summary>
    private void AddAccountClicked(object sender, RoutedEventArgs e) => SetCurrentValue(ShowAddProperty, true);

    /// <summary>
    /// <c>Picker("Sort by", selection: $model.preferences.accountSort) { ForEach(AccountSort.allCases) … }.pickerStyle(.inline)</c>:
    /// its title as a heading, then one item per order with a check mark on the current one.
    /// </summary>
    private void BuildSortMenu()
    {
        _ = SortMenu.Items.Add(new MenuItem { Name = "SortHeadingMenuItem", Header = new TextBlock { Text = "Sort by" }, IsEnabled = false });
        foreach (var sort in Enum.GetValues<VaultPreferencesAccountSort>())
        {
            var item = new MenuItem { Name = "Sort" + sort + "MenuItem", Header = new TextBlock { Text = sort.Label() } };
            item.Click += (_, _) => Model.Preferences = Model.Preferences with { AccountSort = sort };
            sortItems[sort] = item;
            _ = SortMenu.Items.Add(item);
        }
    }

    // MARK: Drag to reorder (SidebarDropDelegate)

    /// <summary>Keeps <see cref="Drag"/> in step with the kit's controller, which does the dragging.</summary>
    private void ReorderChanged(object? sender, PropertyChangedEventArgs e)
    {
        Drag.Item = reorder.Item as SidebarDrag.DragItem;
        Drag.Indicator = reorder.Indicator is { } indicator
            ? indicator.Placement switch
            {
                DropPlacement.Before => new SidebarDrag.DropIndicator.Before(indicator.Key),
                DropPlacement.After => new SidebarDrag.DropIndicator.After(indicator.Key),
                _ => new SidebarDrag.DropIndicator.Into(indicator.Key),
            }
            : null;
    }

    /// <summary>Swift's <c>SidebarDropDelegate.resolve(_:)</c>: where the dragged item would land on this target, and what the drop does.</summary>
    internal DropResolution? Resolve(DropQuery query)
    {
        if (!AllowsReorder || !Model.CanReorder) return null;
        var after = query.After;
        switch (query.Item, query.Target)
        {
            case (SidebarDrag.DragItem.Account(var id), Account row):
            {
                if (id == row.Id) return null;
                var key = row.Id.UuidString();
                var target = new VaultModel.AccountDropTarget.Account(row.Id, after);
                return new DropResolution(new DropIndicator(after ? DropPlacement.After : DropPlacement.Before, key), () => DropAccount(id, target));
            }
            case (SidebarDrag.DragItem.Account(var id), VaultModel.AccountSection section):
            {
                var target = new VaultModel.AccountDropTarget.Section(section.Group?.Id);
                return new DropResolution(new DropIndicator(DropPlacement.Into, section.Id), () => DropAccount(id, target));
            }
            case (SidebarDrag.DragItem.Group(var id), VaultModel.AccountSection section):
            {
                if (section.Group?.Id == id) return null;
                // Ungrouped always stays last, so a group dropped on it goes just above it.
                if (section.Group is not { } group)
                    return new DropResolution(new DropIndicator(DropPlacement.Before, section.Id), () => Model.MoveGroup(id, null, false));
                return new DropResolution(new DropIndicator(after ? DropPlacement.After : DropPlacement.Before, section.Id),
                    () => Model.MoveGroup(id, group.Id, after));
            }
            default:
                // A group dragged over an account, or something that is not ours.
                return null;
        }
    }

    /// <summary>Swift's <c>performDrop</c> for an account: a move into a group with engine access is confirmed first.</summary>
    private void DropAccount(Guid id, VaultModel.AccountDropTarget target)
    {
        if (EngineConfirmation(id, target) is { } pending) Drag.PendingEngineMove = pending;
        else Model.MoveAccount(id, target);
    }

    /// <summary>Accounts in a group with engine access can be read by the engine, so gaining that access is confirmed.</summary>
    internal SidebarDrag.PendingMove? EngineConfirmation(Guid id, VaultModel.AccountDropTarget target)
    {
        if (Model.Accounts.FirstOrDefault(candidate => candidate.Id == id) is not { } account) return null;
        var destinationID = Model.DestinationGroup(target);
        if (Model.Groups.FirstOrDefault(group => group.Id == destinationID) is not { } destination) return null;
        if (!destination.GrantsEngineAccess || Model.GroupFor(account)?.GrantsEngineAccess == true) return null;
        return new SidebarDrag.PendingMove(id, target, account.DisplayName, destination.Name);
    }

    /// <summary>The alert of a pending engine move. However it closes, the pending move is over.</summary>
    private void ConfirmEngineMove(SidebarDrag.PendingMove move)
    {
        // The button's action runs after the alert closed, when this view may be gone: it keeps the model.
        var model = Model;
        var owner = OwnerWindow;
        _ = StartTask(async cancellation =>
        {
            try
            {
                _ = await Alerts.Show(owner, "Move to a group with engine access?",
                    $"{move.AccountName} will join {move.GroupName}. The Manager can use accounts in this group.",
                    [new AlertButton("Move", AlertRole.Normal, () => model.MoveAccount(move.AccountID, move.Target)), AlertButton.Cancel()],
                    cancellation);
            }
            finally
            {
                if (ReferenceEquals(Drag.PendingEngineMove, move)) Drag.PendingEngineMove = null;
            }
        });
    }
}
