using System.Windows;
using System.Windows.Data;

namespace Vault.App.Views;

// Port of `struct PopoverView: View` in Sources/VaultApp/Views.swift.
//
// What differs from the Mac, and why:
//
// - The panel is the tray icon's window (Platform/TrayPopup), which keeps this view between openings. SwiftUI
//   makes the view anew each time the menu bar window opens, so its sheets exist only while it is open. Here a
//   sheet is up only while the panel is on screen: without that, "Edit groups…" in the main window would also
//   open the sheet on the hidden panel. A sheet that the panel closes this way leaves the model's flag alone,
//   so the sheet of the main window stays.
// - The list is made when the vault unlocks and dropped when it locks, as SwiftUI's `if` does.

/// <summary>The content of the system tray popover.</summary>
public partial class PopoverView : VaultView
{
    private bool showAdd;
    private bool? showsList;

    public PopoverView()
    {
        InitializeComponent();
        SheetWhen(() => OnScreen && ShowAdd, () => ShowAdd = false, () => new AddAccountSheet());
        SheetWhen(() => OnScreen && Model.ShowingRecovery, () => Model.ShowingRecovery = false, () => new VaultRecoverySheet());
        SheetWhen(() => OnScreen && Model.ShowingGroups, () => Model.ShowingGroups = false, () => new GroupsSheet());
        SheetWhen(() => OnScreen ? Model.PendingSDAStore : null, () => Model.PendingSDAStore = null, store => new SDAPasskeySheet(store));
        SheetWhen(() => OnScreen ? Model.GuardSetupPresentation : null, () => Model.GuardSetupPresentation = null,
            presentation => new SteamGuardSetupView(Model.GuardSetup, presentation.Id));
        // The panel was opened or closed. Closed, the view forgets that "Add account" was asked for, as a view
        // that SwiftUI makes anew does (@State starts at false): the sheet does not come back with the panel.
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) showAdd = false;
            Invalidate();
        };
    }

    /// <summary>Swift: <c>@State private var showAdd</c>, which the account list's "Add account" also sets.</summary>
    public bool ShowAdd
    {
        get => showAdd;
        set => SetState(ref showAdd, value);
    }

    /// <summary>True while the panel shows this view.</summary>
    private bool OnScreen => IsVisible;

    protected override void OnRefresh()
    {
        // if model.unlocked { AccountList(showAdd: $showAdd, pinsSectionHeaders: false, allowsReorder: false, inPopover: true) } else { LockedView() }
        var unlocked = Model.Unlocked;
        if (showsList == unlocked) return;
        showsList = unlocked;
        ListHost.Content = unlocked ? NewAccountList() : new LockedView();
    }

    private AccountList NewAccountList()
    {
        var list = new AccountList { PinsSectionHeaders = false, AllowsReorder = false, InPopover = true };
        _ = list.SetBinding(AccountList.ShowAddProperty, new Binding(nameof(ShowAdd)) { Source = this, Mode = BindingMode.TwoWay });
        return list;
    }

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
