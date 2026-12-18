using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using Vault.App.Design;

namespace Vault.App.Views;

// Port of `struct MainWindowView: View` in Sources/VaultApp/MainWindow.swift.
//
// What differs from the Mac, and why:
//
// - The toolbar. A Mac window carries toolbar items in its title bar; a Windows title bar holds no controls. The
//   items are a row of their own at the top of the window (ToolbarHeight). The row belongs to the window, not to
//   the panes: it is added to the height limits and it stretches while the panes are pinned.
// - The window. `.frame(minWidth:maxWidth:minHeight:)` with `.windowResizability(.contentSize)` makes the content's
//   limits the window's limits. WPF has no such link, so this view sets the limits of its window on every refresh
//   (ApplyWindowLimits). A Windows window has borders: the limits are the content's plus the frame's.
// - ⌥⌘D is Ctrl+Shift+D (Design/README.md).
// - The panes are made when their branch of Swift's `if` is taken and dropped when it is left, as SwiftUI does:
//   a locked vault has no account list, a compact window no sidebar and no details.
// - The menus hold MenuItems; CreateSteamAccountButton is CreateSteamAccountButton.CreateMenuItem there.
// - `~/Vault Accounts` is `%USERPROFILE%\Vault Accounts`.

/// <summary>The content of the main window: sidebar, account list and details, or the list alone when compact.</summary>
public partial class MainWindowView : VaultView
{
    /// <summary>The height of the toolbar row, which the Mac keeps in the title bar. Part of the window's height limits.</summary>
    internal const double ToolbarHeight = 38;

    internal const string AccountsFolderHelp =
        @"One folder per account in %USERPROFILE%\Vault Accounts. Files you put there are pulled into Vault automatically.";

    private bool showAdd;
    private bool showExport;
    private string exportLabel = "Export…";
    private string exportTitle = "Export…";
    private ListPane? listPane;
    private DetailsKind? detailsPane;
    private (bool Recovery, string ExportTitle, bool CanExport)? menuState;
    private Func<(int Count, string? Name)>? exportDrives;
    private (long Tick, int Count, string? Name)? exportProbe;

    public MainWindowView()
    {
        InitializeComponent();
        // .keyboardShortcut("d", modifiers: [.command, .option])
        KeyboardShortcut(Key.D, ModifierKeys.Control | ModifierKeys.Shift, () => Model.ToggleDetails());
        SheetWhen(() => ShowAdd, () => ShowAdd = false, () => new AddAccountSheet());
        SheetWhen(() => Model.PendingSDAStore, () => Model.PendingSDAStore = null, store => new SDAPasskeySheet(store));
        SheetWhen(() => Model.GuardSetupPresentation, () => Model.GuardSetupPresentation = null,
            presentation => new SteamGuardSetupView(Model.GuardSetup, presentation.Id));
        SheetWhen(() => ShowExport, () => ShowExport = false, () => new ExportSheet());
        SheetWhen(() => Model.ShowingRecovery, () => Model.ShowingRecovery = false, () => new VaultRecoverySheet());
        SheetWhen(() => Model.ShowingGroups, () => Model.ShowingGroups = false, () => new GroupsSheet());
        // A menu that was open while its items went out of date is filled again once it has closed.
        AddMenu.Closed += (_, _) => Invalidate();
        MoreMenu.Closed += (_, _) => Invalidate();
        // The view fills the window: its size changes when the window's frame does (another scaling on another
        // monitor, a change of the window's style), and the limits are the content's plus the frame's.
        SizeChanged += (_, _) => ApplyWindowLimits();
    }

    private enum ListPane
    {
        Locked,
        Customers,
        Accounts,
    }

    private enum DetailsKind
    {
        Customer,
        Account,
    }

    /// <summary>Swift: <c>@State private var showAdd</c>, which the account list's "Add account" also sets.</summary>
    public bool ShowAdd
    {
        get => showAdd;
        set => SetState(ref showAdd, value);
    }

    /// <summary>Swift: <c>@State private var showExport</c>.</summary>
    public bool ShowExport
    {
        get => showExport;
        set => SetState(ref showExport, value);
    }

    public string ToggleHelp => Model.ShowDetails ? "Compact view (Ctrl+Shift+D)" : "Show sidebar and details (Ctrl+Shift+D)";

    public string ToggleName => Model.ShowDetails ? "Compact view" : "Expanded view";

    /// <summary>The Export button's label: <c>drives.count == 1 ? "Export to \(name)" : "Export…"</c>.</summary>
    public string ExportLabel => exportLabel;

    /// <summary>Swift's <c>exportTitle</c>, the menu item of the compact window.</summary>
    public string ExportTitle => exportTitle;

    /// <summary>Swift: <c>.disabled(!model.unlocked || model.accounts.isEmpty)</c>.</summary>
    public bool CanExport => Model.Unlocked && Model.Accounts.Count != 0;

    // MARK: Appearing

    protected override void OnAppear()
    {
        // .background(WindowAccessor { model.attach(window: $0) })
        if (OwnerWindow is { } window) Model.Attach(window);
        ApplyWindowLimits();
        Model.WindowDidAppear();
    }

    protected override void OnDisappear() => Model.WindowDidDisappear();

    protected override void OnRefresh()
    {
        ReadExportTarget();
        SyncPanes();
        FillMenus();
        ApplyResizeLock();
        ApplyWindowLimits();
    }

    /// <summary>
    /// How many removable drives there are, and the name of the only one. Replaced by tests: the drives of
    /// the PC are no fixture.
    /// </summary>
    internal Func<(int Count, string? Name)>? ExportDrives
    {
        get => exportDrives;
        set
        {
            exportDrives = value;
            exportProbe = null;
            Invalidate();
        }
    }

    /// <summary>How long an answer about the drives is used. Swift asks on every body evaluation; here asking a drive
    /// whether it holds a medium can take a moment, and the view refreshes with every key typed in the search field.</summary>
    private const long ExportProbeLifetime = 2000;

    /// <summary>The label and the menu item come from one reading of the drives, so they always agree.</summary>
    private void ReadExportTarget()
    {
        var tick = Environment.TickCount64;
        if (exportProbe is not { } probe || tick - probe.Tick >= ExportProbeLifetime)
        {
            var (count, only) = exportDrives?.Invoke() ?? ReadDrives();
            probe = (tick, count, only);
            exportProbe = probe;
        }
        // let drives = model.externalVolumes; drives.count == 1 ? "Export to \(model.volumeName(drives[0]))" : "Export…"
        if (probe is { Count: 1, Name: { } name })
        {
            exportLabel = $"Export to {name}";
            exportTitle = $"Export to {name}…";
        }
        else
        {
            exportLabel = "Export…";
            exportTitle = "Export…";
        }
    }

    private (int Count, string? Name) ReadDrives()
    {
        var drives = Model.ExternalVolumes;
        return (drives.Count, drives.Count == 1 ? Model.VolumeName(drives[0]) : null);
    }

    // MARK: Panes

    /// <summary>Swift's <c>if</c> branches of the body: each pane exists exactly while its branch is taken.</summary>
    private void SyncPanes()
    {
        var model = Model;
        var expanded = model.ShowDetails;

        // if model.showDetails { SidebarView() }
        if (expanded != (SidebarHost.Content is SidebarView)) SidebarHost.Content = expanded ? new SidebarView() : null;

        // if !model.unlocked { LockedView() } else if model.customersFilter && model.showDetails { CustomerList() } else { AccountList(showAdd: $showAdd) }
        var list = !model.Unlocked ? ListPane.Locked : model.CustomersFilter && expanded ? ListPane.Customers : ListPane.Accounts;
        if (list != listPane)
        {
            listPane = list;
            ListHost.Content = list switch
            {
                ListPane.Locked => new LockedView(),
                ListPane.Customers => new CustomerList(),
                _ => NewAccountList(),
            };
        }

        // if !model.showDetails { Divider(); FooterBar() }
        if (expanded == (FooterHost.Content is FooterBar)) FooterHost.Content = expanded ? null : new FooterBar();

        // if model.showDetails { if model.unlocked && model.customersFilter { CustomerDetailsPane() } else { DetailsPane() } }
        DetailsKind? details = !expanded ? null : model.Unlocked && model.CustomersFilter ? DetailsKind.Customer : DetailsKind.Account;
        if (details != detailsPane)
        {
            detailsPane = details;
            DetailsHost.Content = details switch
            {
                DetailsKind.Customer => new CustomerDetailsPane(),
                DetailsKind.Account => new DetailsPane(),
                _ => null,
            };
        }
    }

    private AccountList NewAccountList()
    {
        var list = new AccountList();
        // AccountList(showAdd: $showAdd)
        _ = list.SetBinding(AccountList.ShowAddProperty, new Binding(nameof(ShowAdd)) { Source = this, Mode = BindingMode.TwoWay });
        return list;
    }

    /// <summary>
    /// <c>.frame(width: model.resizeLockWidth)</c> with <c>alignment: .topLeading</c>: while the window frame
    /// animates between modes, the panes keep their old width and stay at the top-left.
    /// </summary>
    private void ApplyResizeLock()
    {
        if (Model.ResizeLockWidth is { } width)
        {
            Panes.Width = width;
            Panes.HorizontalAlignment = HorizontalAlignment.Left;
        }
        else
        {
            Panes.ClearValue(WidthProperty);
            Panes.ClearValue(HorizontalAlignmentProperty);
        }
    }

    // MARK: Window limits

    /// <summary>
    /// <c>.frame(minWidth: VaultModel.windowWidth(expanded:), maxWidth: showDetails ? .infinity : Metrics.listWidth,
    /// minHeight: Metrics.contentHeight, maxHeight: .infinity)</c> as the limits of the window. Expanded mode
    /// stretches the details pane and the height; compact mode keeps the list width and only grows taller.
    /// While the frame animates the width has no limits (Windows clamps a resize to them). Only for the window
    /// whose content is this view.
    /// </summary>
    private void ApplyWindowLimits()
    {
        if (OwnerWindow is not { } window || !ReferenceEquals(window.Content, this)) return;
        if (AppWindows.ChromeOf(window) is not { } chrome) return;
        var expanded = Model.ShowDetails;
        var locked = Model.ResizeLockWidth is not null;
        var minWidth = locked ? 0 : VaultModel.WindowWidth(expanded) + chrome.Width;
        var maxWidth = locked || expanded ? double.PositiveInfinity : Metrics.ListWidth + chrome.Width;
        var minHeight = Metrics.ContentHeight + ToolbarHeight + chrome.Height;
        // The lower limit must never pass the upper one on the way.
        if (minWidth > window.MaxWidth)
        {
            window.MaxWidth = maxWidth;
            window.MinWidth = minWidth;
        }
        else
        {
            window.MinWidth = minWidth;
            window.MaxWidth = maxWidth;
        }
        window.MinHeight = minHeight;
        if (locked || window.WindowState != WindowState.Normal) return;
        // A window that is outside its new limits takes them at once (the pane changed without an animation).
        if (window.ActualWidth < minWidth - 0.5) window.Width = minWidth;
        else if (window.ActualWidth > maxWidth + 0.5) window.Width = maxWidth;
        if (window.ActualHeight < minHeight - 0.5) window.Height = minHeight;
    }

    // MARK: Toolbar

    private void ToggleDetailsClicked(object sender, RoutedEventArgs e) => Model.ToggleDetails();

    private void ExportClicked(object sender, RoutedEventArgs e) => ShowExport = true;

    /// <summary>
    /// The menus are filled when what they show changes, not when they open: a menu button opens only a menu
    /// that has items. A menu that is open is left alone until it has closed.
    /// </summary>
    private void FillMenus()
    {
        var state = (Model.RecoveryAvailable, exportTitle, CanExport);
        if (menuState == state || AddButton.IsMenuOpen || MoreButton.IsMenuOpen) return;
        menuState = state;
        AddMenu.Items.Clear();
        foreach (var item in BuildActionItems()) _ = AddMenu.Items.Add(item);
        MoreMenu.Items.Clear();
        foreach (var item in BuildMoreItems()) _ = MoreMenu.Items.Add(item);
    }

    /// <summary>Swift's <c>actionItems</c>: the "+" menu, and the lower part of the compact window's menu.</summary>
    internal IReadOnlyList<Control> BuildActionItems()
    {
        var model = Model;
        var items = new List<Control>
        {
            Item("ImportFromSdaMenuItem", "Import from SDA…", model.ImportFromSDA),
            Item("ImportFilesMenuItem", "Import files…", () => model.ImportFiles()),
        };
        if (model.RecoveryAvailable) items.Add(Item("RecoveryMenuItem", "Import .vaultexport / reset…", () => model.BeginRecovery()));
        items.Add(Item("AddAccountMenuItem", "Add account…", () => ShowAdd = true));
        items.Add(CreateSteamAccountButton.CreateMenuItem(this));
        items.Add(new Separator());
        var folder = Item("OpenAccountsFolderMenuItem", "Open accounts folder", model.OpenAccountsFolder);
        Ui.SetHelp(folder, AccountsFolderHelp);
        items.Add(folder);
        items.Add(new Separator());
        items.Add(Item("EditGroupsMenuItem", "Edit groups…", () => model.ShowingGroups = true));
        return items;
    }

    /// <summary>The compact window's one menu: <c>Button(exportTitle); Divider(); actionItems</c>.</summary>
    internal IReadOnlyList<Control> BuildMoreItems() =>
        [Item("ExportMenuItem", exportTitle, () => ShowExport = true, CanExport), new Separator(), .. BuildActionItems()];

    // A TextBlock header: a string header would make an underscore (a drive's name) an access key.
    private static MenuItem Item(string name, string title, Action action, bool enabled = true)
    {
        var item = new MenuItem { Name = name, Header = new TextBlock { Text = title }, IsEnabled = enabled };
        item.Click += (_, _) => action();
        return item;
    }

    // MARK: Dropped files

    /// <summary><c>.onDrop(of: [.fileURL], isTargeted: nil)</c>: only files are taken.</summary>
    private void FilesDraggedOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void FilesDropped(object sender, DragEventArgs e)
    {
        e.Effects = HandleDrop(e.Data) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    /// <summary>Swift: <c>model.importDropped(providers)</c>. False when the drop holds no file.</summary>
    internal bool HandleDrop(IDataObject data)
    {
        ArgumentNullException.ThrowIfNull(data);
        return data.GetDataPresent(DataFormats.FileDrop) && data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } paths
            && Model.ImportDropped(paths);
    }
}
