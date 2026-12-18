using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Vault.App.Design;
using Vault.App.Tests.Support;
using Vault.App.Views;
using Vault.Core;
using Xunit;

namespace Vault.App.Tests.Views;

/// <summary>MainWindowView: the panes of each state, the toolbar and its menus, the sheets, the window's limits.</summary>
[Collection(WpfCollection.Name)]
public sealed class MainWindowViewTests
{
    /// <summary>Sidebar 190, list 300, details 500 and two dividers.</summary>
    private const double Wide = 992;

    private const double Narrow = 300;

    /// <summary>Metrics.ContentHeight and the toolbar row.</summary>
    private const double High = 598;

    private const long Time = 1_781_000_020;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static MainWindowView View(ViewHost host) => (MainWindowView)host.View;

    private static T? Sheet<T>(ViewHost host)
        where T : FrameworkElement =>
        host.OpenWindows().SelectMany(window => ShellFix.Descendants(window).OfType<T>()).FirstOrDefault();

    /// <summary>Closes the sheet as its Cancel and Done buttons do (<c>dismiss()</c>). A sheet's window does not close by itself.</summary>
    private static void CloseSheet<T>(ViewHost host)
        where T : FrameworkElement
    {
        var content = Sheet<T>(host) ?? throw new InvalidOperationException($"No {typeof(T).Name} sheet is up.");
        Assert.True(SheetHost.Close(content));
        host.Drain();
    }

    private static Size Chrome(ViewHost host) => AppWindows.ChromeOf(host.Window) ?? throw new InvalidOperationException("The window is not laid out.");

    private static void AssertSize(ViewHost host, double width, double height)
    {
        host.Drain();
        // A frame is a whole number of pixels: up to one unit off on a scaled display.
        Assert.InRange(host.View.ActualWidth, width - 1, width + 1);
        Assert.InRange(host.View.ActualHeight, height - 1, height + 1);
    }

    private static void AssertLimits(ViewHost host, bool expanded)
    {
        var chrome = Chrome(host);
        Assert.Equal((expanded ? Wide : Narrow) + chrome.Width, host.Window.MinWidth, 0.01);
        if (expanded) Assert.Equal(double.PositiveInfinity, host.Window.MaxWidth);
        else Assert.Equal(Narrow + chrome.Width, host.Window.MaxWidth, 0.01);
        Assert.Equal(High + chrome.Height, host.Window.MinHeight, 0.01);
        Assert.Equal(double.PositiveInfinity, host.Window.MaxHeight);
    }

    private static TestVault ManyAccounts(VaultRecoveryKeys? recoveryKeys = null)
    {
        var vault = ShellFix.Vault(recoveryKeys: recoveryKeys);
        vault.Model.GuardClock.Update(Time);
        return vault;
    }

    // MARK: Expanded

    [Fact]
    public void ExpandedWindowHasSidebarListAndDetails() => AppTest.Run(() =>
    {
        using var vault = ManyAccounts();
        var model = vault.Model;
        model.SelectedID = ShellFix.Alpha;
        ViewHarness.RunInLightAndDark(() => new MainWindowView(), model, host =>
        {
            var view = View(host);
            view.ExportDrives = () => (0, null);
            host.Drain();
            Assert.Equal(Wide, VaultModel.WindowWidth(expanded: true));
            Assert.Equal(High, AppWindows.MainContentMinimum(expanded: true).Height);
            // The window is exactly as large as the panes and the toolbar need, whatever its frame.
            AssertSize(host, Wide, High);
            AssertLimits(host, expanded: true);
            Assert.Same(host.Window, model.MainWindow);

            Assert.Equal(38, host.Find<Border>("Toolbar").ActualHeight);
            Assert.IsType<SidebarView>(host.Find<ContentControl>("SidebarHost").Content);
            Assert.Equal(190, host.Find<ContentControl>("SidebarHost").ActualWidth);
            Assert.IsType<AccountList>(host.Find<ContentControl>("ListHost").Content);
            Assert.Equal(300, host.Find<Grid>("ListColumn").ActualWidth);
            Assert.Equal(560, host.Find<Grid>("ListColumn").ActualHeight);
            // Settings, lock and status are in the sidebar: no footer under the list.
            Assert.Null(host.Find<ContentControl>("FooterHost").Content);
            Assert.False(host.Find<ContentControl>("FooterHost").IsVisible);
            Assert.Empty(host.All<FooterBar>());
            Assert.IsType<DetailsPane>(host.Find<ContentControl>("DetailsHost").Content);
            Assert.InRange(host.Find<Border>("DetailsColumn").ActualWidth, 499, 501);
            // The list in the expanded window has its title, no chips.
            Assert.False(host.All<AccountList>().Single().Compact);

            var toggle = host.Find<Button>("ToggleDetailsButton");
            Assert.Equal("Compact view", AutomationProperties.GetName(toggle));
            Assert.Equal("Compact view (Ctrl+Shift+D)", Ui.GetHelp(toggle));
            Assert.Equal("sidebar.left", Ui.GetIcon(toggle));

            var export = host.Find<Button>("ExportButton");
            Assert.True(ShellFix.Shows(export));
            Assert.True(export.IsEnabled);
            Assert.Equal("externaldrive", Ui.GetIcon(export));
            Assert.Equal("Copy account information to a drive or folder", Ui.GetHelp(export));
            Assert.Equal("Export…", host.Find<TextBlock>("ExportLabelText").Text);

            var add = host.Find<MenuButton>("AddButton");
            Assert.True(ShellFix.Shows(add));
            Assert.True(add.IsEnabled);
            Assert.Equal("Add", AutomationProperties.GetName(add));
            Assert.Equal("plus", Ui.GetIcon(add));
            Assert.Equal(view.BuildActionItems().Select(item => item.Name), add.Menu!.Items.Cast<Control>().Select(item => item.Name));
            Assert.False(host.Find<MenuButton>("MoreButton").IsVisible);

            // The toolbar's items do not run into each other.
            var toggleRight = toggle.TranslatePoint(new Point(toggle.ActualWidth, 0), view).X;
            Assert.True(toggleRight < export.TranslatePoint(default, view).X);
            Assert.InRange(add.TranslatePoint(new Point(add.ActualWidth, 0), view).X, Wide - 9, Wide - 7);

            host.AssertQuietRefresh(model.GuardClock);
            _ = host.SavePng(ShellFix.Pictures, "window-expanded-many-accounts");
        }, width: Wide, height: High);
    });

    [Fact]
    public void TheExportButtonNamesTheOnlyRemovableDrive() => AppTest.Run(() =>
    {
        using var vault = ManyAccounts();
        var model = vault.Model;
        ViewHarness.Run(() => new MainWindowView(), model, host =>
        {
            var view = View(host);
            view.ExportDrives = () => (1, "KINGSTON_16");
            host.Drain();
            Assert.Equal("Export to KINGSTON_16", host.Find<TextBlock>("ExportLabelText").Text);
            Assert.Equal("Export to KINGSTON_16", view.ExportLabel);
            Assert.Equal("Export to KINGSTON_16…", view.ExportTitle);
            // The compact window's menu says the same, and an underscore in the name stays one.
            Assert.Equal("Export to KINGSTON_16…", ShellFix.Title(ShellFix.Item(host.Find<MenuButton>("MoreButton").Menu!.Items.Cast<object>(), "ExportMenuItem")));
            _ = host.SavePng(ShellFix.Pictures, "window-toolbar-export-to-drive", host.Find<Border>("Toolbar"));
            // The menus as they open: "+" in the expanded window, the one menu of the compact window.
            _ = ShellFix.SaveMenuPng(view.BuildActionItems(), "menu-add");
            _ = ShellFix.SaveMenuPng(view.BuildMoreItems(), "menu-more-export-to-drive");

            // Two drives: which one is for the sheet to ask.
            view.ExportDrives = () => (2, null);
            host.Drain();
            Assert.Equal("Export…", host.Find<TextBlock>("ExportLabelText").Text);
            Assert.Equal("Export…", ShellFix.Title(ShellFix.Item(host.Find<MenuButton>("MoreButton").Menu!.Items.Cast<object>(), "ExportMenuItem")));

            // Without the test's answer the view asks the PC, and says what the model says.
            view.ExportDrives = null;
            host.Drain();
            var drives = model.ExternalVolumes;
            Assert.Equal(drives.Count == 1 ? $"Export to {model.VolumeName(drives[0])}" : "Export…", view.ExportLabel);
        }, width: Wide, height: High);
    });

    [Fact]
    public void LockedExpandedWindowShowsTheLockInTheListColumn() => AppTest.Run(() =>
    {
        using var vault = ShellFix.LockedVault();
        var model = vault.Model;
        ViewHarness.RunInLightAndDark(() => new MainWindowView(), model, host =>
        {
            AssertSize(host, Wide, High);
            Assert.IsType<SidebarView>(host.Find<ContentControl>("SidebarHost").Content);
            Assert.IsType<LockedView>(host.Find<ContentControl>("ListHost").Content);
            Assert.Empty(host.All<AccountList>());
            Assert.IsType<DetailsPane>(host.Find<ContentControl>("DetailsHost").Content);
            // Nothing to export, nothing to add to.
            Assert.False(host.Find<Button>("ExportButton").IsEnabled);
            Assert.False(host.Find<MenuButton>("AddButton").IsEnabled);
            // The window can still change its shape.
            Assert.True(host.Find<Button>("ToggleDetailsButton").IsEnabled);
            _ = host.SavePng(ShellFix.Pictures, "window-expanded-locked");
        }, width: Wide, height: High);
    });

    [Fact]
    public void EmptyVaultInTheExpandedWindow() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault(new VaultDocument());
        var model = vault.Model;
        ViewHarness.RunInLightAndDark(() => new MainWindowView(), model, host =>
        {
            View(host).ExportDrives = () => (0, null);
            host.Drain();
            Assert.IsType<AccountList>(host.Find<ContentControl>("ListHost").Content);
            Assert.Equal("No accounts yet", host.Find<TextBlock>("EmptyText").Text);
            // Nothing to export yet; adding is what there is to do.
            Assert.False(host.Find<Button>("ExportButton").IsEnabled);
            Assert.True(host.Find<MenuButton>("AddButton").IsEnabled);
            Assert.False(ShellFix.Item(View(host).BuildMoreItems(), "ExportMenuItem").IsEnabled);
            _ = host.SavePng(ShellFix.Pictures, "window-expanded-empty-vault");

            // "Add account…" in the empty list opens the window's sheet.
            host.Click("AddAccountButton");
            Assert.True(View(host).ShowAdd);
            Assert.NotNull(Sheet<AddAccountSheet>(host));
            CloseSheet<AddAccountSheet>(host);
            Assert.False(View(host).ShowAdd);
            Assert.False(host.All<AccountList>().Single().ShowAdd);
            Assert.Empty(host.OpenWindows());
        }, width: Wide, height: High);
    });

    [Fact]
    public void TheListsTheSidebarPicksFillTheListColumn() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault(history: new HistoryDocument
        {
            Entries = [ShellFix.Deleted(ShellFix.Account(ShellFix.Id(50), "Juliet Gone")), ShellFix.Deleted(ShellFix.Account(ShellFix.Id(51), "Kilo Gone"), daysAgo: 3)],
        });
        var model = vault.Model;
        model.GuardClock.Update(Time);
        model.CustomerLedger = new CustomerLedger { Customers = [new Customer { Name = "Ada" }, new Customer { Name = "Grace" }, new Customer { Name = "Linus" }] };
        ViewHarness.RunInLightAndDark(() => new MainWindowView(), model, host =>
        {
            View(host).ExportDrives = () => (0, null);
            SidebarEntry Entry(string title) => host.All<SidebarEntry>().First(entry => entry.Title == title && entry.IsVisible);
            void Pick(string title) => host.Click(ShellFix.In<Button>(Entry(title), "EntryButton"));

            Pick("Archive");
            Assert.True(model.ArchivedFilter);
            Assert.Equal("Archived", host.Find<TextBlock>("BackBarTitleText").Text);
            Assert.IsType<DetailsPane>(host.Find<ContentControl>("DetailsHost").Content);
            _ = host.SavePng(ShellFix.Pictures, "window-expanded-archived");

            Pick("Recently deleted");
            Assert.True(model.DeletedFilter);
            Assert.Equal(2, host.All<DeletedAccountRow>().Count(row => row.IsVisible));
            _ = host.SavePng(ShellFix.Pictures, "window-expanded-deleted");

            // The ledger takes the list column and the details column.
            Pick("Customer ledger");
            Assert.True(model.CustomersFilter);
            Assert.IsType<CustomerList>(host.Find<ContentControl>("ListHost").Content);
            Assert.IsType<CustomerDetailsPane>(host.Find<ContentControl>("DetailsHost").Content);
            Assert.Empty(host.All<AccountList>());
            Assert.Empty(host.All<DetailsPane>());
            _ = host.SavePng(ShellFix.Pictures, "window-expanded-customers");

            Pick("Trading");
            Assert.IsType<AccountList>(host.Find<ContentControl>("ListHost").Content);
            Assert.IsType<DetailsPane>(host.Find<ContentControl>("DetailsHost").Content);
            Assert.Empty(host.All<CustomerList>());
            Assert.Equal("Trading", host.Find<TextBlock>("TitleNameText").Text);
            _ = host.SavePng(ShellFix.Pictures, "window-expanded-group");

            Pick("All accounts");
            host.Type("SearchField", "no such account");
            Assert.Equal("Nothing matches", host.Find<TextBlock>("EmptyText").Text);
            _ = host.SavePng(ShellFix.Pictures, "window-expanded-search-no-result");
            host.Type("SearchField", "");
            Assert.Equal(new VaultModel.ListFilter.Group(null), model.CurrentListFilter);
        }, width: Wide, height: High);
    });

    [Fact]
    public void LockingSwapsTheListForTheLockAndKeepsTheLedgerOutOfSight() => AppTest.Run(() =>
    {
        using var vault = ManyAccounts();
        var model = vault.Model;
        ViewHarness.Run(() => new MainWindowView(), model, host =>
        {
            model.ShowList(new VaultModel.ListFilter.Customers());
            host.Drain();
            Assert.IsType<CustomerDetailsPane>(host.Find<ContentControl>("DetailsHost").Content);
            var list = host.Find<ContentControl>("ListHost").Content;

            // Nothing changed: the panes stay the same objects (their state lives in them).
            model.NotifyChanged();
            host.Drain();
            Assert.Same(list, host.Find<ContentControl>("ListHost").Content);

            model.Lock();
            host.Drain();
            Assert.False(model.Unlocked);
            Assert.IsType<LockedView>(host.Find<ContentControl>("ListHost").Content);
            // `if model.unlocked && model.customersFilter { CustomerDetailsPane() } else { DetailsPane() }`
            Assert.IsType<DetailsPane>(host.Find<ContentControl>("DetailsHost").Content);
            Assert.Empty(host.All<CustomerList>());
            Assert.Empty(host.All<CustomerDetailsPane>());
            Assert.False(host.Find<Button>("ExportButton").IsEnabled);
            Assert.False(host.Find<MenuButton>("AddButton").IsEnabled);
        }, width: Wide, height: High);
    });

    // MARK: Compact

    [Fact]
    public void CompactWindowIsTheListWithItsFooter() => AppTest.Run(() =>
    {
        using var vault = ManyAccounts();
        var model = vault.Model;
        model.ShowDetails = false;
        ViewHarness.RunInLightAndDark(() => new MainWindowView(), model, host =>
        {
            var view = View(host);
            view.ExportDrives = () => (0, null);
            host.Drain();
            Assert.Equal(Narrow, VaultModel.WindowWidth(expanded: false));
            AssertSize(host, Narrow, High);
            AssertLimits(host, expanded: false);

            Assert.Null(host.Find<ContentControl>("SidebarHost").Content);
            Assert.False(host.Find<ContentControl>("SidebarHost").IsVisible);
            Assert.Empty(host.All<SidebarView>());
            Assert.IsType<AccountList>(host.Find<ContentControl>("ListHost").Content);
            Assert.True(host.All<AccountList>().Single().Compact);
            Assert.True(ShellFix.Shows(host.Find<GroupChips>("Chips")));
            Assert.IsType<FooterBar>(host.Find<ContentControl>("FooterHost").Content);
            Assert.True(ShellFix.Shows(host.All<FooterBar>().Single()));
            Assert.False(host.All<FooterBar>().Single().ShowOpen);
            Assert.Null(host.Find<ContentControl>("DetailsHost").Content);
            Assert.False(host.Find<Border>("DetailsColumn").IsVisible);
            Assert.Empty(host.All<DetailsPane>());
            Assert.Equal(300, host.Find<Grid>("ListColumn").ActualWidth);

            var toggle = host.Find<Button>("ToggleDetailsButton");
            Assert.Equal("Expanded view", AutomationProperties.GetName(toggle));
            Assert.Equal("Show sidebar and details (Ctrl+Shift+D)", Ui.GetHelp(toggle));
            // One menu for everything: the narrow window fits one item.
            Assert.False(host.Find<Button>("ExportButton").IsVisible);
            Assert.False(host.Find<MenuButton>("AddButton").IsVisible);
            var more = host.Find<MenuButton>("MoreButton");
            Assert.True(ShellFix.Shows(more));
            Assert.True(more.IsEnabled);
            Assert.Equal("More", AutomationProperties.GetName(more));
            Assert.Equal("ellipsis.circle", Ui.GetIcon(more));
            Assert.Equal(view.BuildMoreItems().Select(item => item.Name), more.Menu!.Items.Cast<Control>().Select(item => item.Name));
            Assert.InRange(more.TranslatePoint(new Point(more.ActualWidth, 0), view).X, Narrow - 9, Narrow - 7);

            // The ledger needs the details column: in the compact window its filter shows the account list.
            model.ShowList(new VaultModel.ListFilter.Customers());
            host.Drain();
            Assert.IsType<AccountList>(host.Find<ContentControl>("ListHost").Content);
            Assert.Empty(host.All<CustomerList>());
            model.ShowList(new VaultModel.ListFilter.Group(null));
            host.Drain();

            host.AssertQuietRefresh(model.GuardClock);
            _ = host.SavePng(ShellFix.Pictures, "window-compact-many-accounts");
        }, width: Narrow, height: High);
    });

    [Fact]
    public void CompactWindowLockedAndEmpty() => AppTest.Run(() =>
    {
        using (var locked = ShellFix.LockedVault())
        {
            locked.Model.ShowDetails = false;
            ViewHarness.RunInLightAndDark(() => new MainWindowView(), locked.Model, host =>
            {
                AssertSize(host, Narrow, High);
                Assert.IsType<LockedView>(host.Find<ContentControl>("ListHost").Content);
                Assert.IsType<FooterBar>(host.Find<ContentControl>("FooterHost").Content);
                Assert.False(host.Find<MenuButton>("MoreButton").IsEnabled);
                _ = host.SavePng(ShellFix.Pictures, "window-compact-locked");
            }, width: Narrow, height: High);
        }
        using var empty = ShellFix.Vault(new VaultDocument());
        empty.Model.ShowDetails = false;
        ViewHarness.RunInLightAndDark(() => new MainWindowView(), empty.Model, host =>
        {
            View(host).ExportDrives = () => (0, null);
            host.Drain();
            Assert.Equal("No accounts yet", host.Find<TextBlock>("EmptyText").Text);
            Assert.True(host.Find<MenuButton>("MoreButton").IsEnabled);
            Assert.False(ShellFix.Item(host.Find<MenuButton>("MoreButton").Menu!.Items.Cast<object>(), "ExportMenuItem").IsEnabled);
            _ = host.SavePng(ShellFix.Pictures, "window-compact-empty-vault");
        }, width: Narrow, height: High);
    });

    // MARK: Menus and sheets

    [Fact]
    public void TheMenusListTheActions() => AppTest.Run(() =>
    {
        using var vault = ManyAccounts();
        var model = vault.Model;
        ViewHarness.Run(() => new MainWindowView(), model, host =>
        {
            var view = View(host);
            view.ExportDrives = () => (0, null);
            host.Drain();
            var items = view.BuildActionItems();
            Assert.Equal(
            [
                "ImportFromSdaMenuItem", "ImportFilesMenuItem", "AddAccountMenuItem", "CreateSteamAccountMenuItem", "",
                "OpenAccountsFolderMenuItem", "", "EditGroupsMenuItem",
            ], items.Select(item => item.Name));
            Assert.Equal("Import from SDA…", ShellFix.Title(ShellFix.Item(items, "ImportFromSdaMenuItem")));
            Assert.Equal("Import files…", ShellFix.Title(ShellFix.Item(items, "ImportFilesMenuItem")));
            Assert.Equal("Add account…", ShellFix.Title(ShellFix.Item(items, "AddAccountMenuItem")));
            Assert.Equal("Open accounts folder", ShellFix.Title(ShellFix.Item(items, "OpenAccountsFolderMenuItem")));
            Assert.Equal("Edit groups…", ShellFix.Title(ShellFix.Item(items, "EditGroupsMenuItem")));
            Assert.Equal(@"One folder per account in %USERPROFILE%\Vault Accounts. Files you put there are pulled into Vault automatically.",
                Ui.GetHelp(ShellFix.Item(items, "OpenAccountsFolderMenuItem")));
            Assert.All(items.OfType<MenuItem>().Where(item => item.Name != "CreateSteamAccountMenuItem"), item => Assert.True(item.IsEnabled, item.Name));
            // This vault cannot be recovered from an archive (the test app), so the menu does not offer it.
            Assert.False(model.RecoveryAvailable);
            Assert.False(ShellFix.Has(items, "RecoveryMenuItem"));

            // The compact window's menu: Export first, then the same.
            var more = view.BuildMoreItems();
            Assert.Equal(["ExportMenuItem", "", .. items.Select(item => item.Name)], more.Select(item => item.Name));
            Assert.Equal("Export…", ShellFix.Title(ShellFix.Item(more, "ExportMenuItem")));
            Assert.True(ShellFix.Item(more, "ExportMenuItem").IsEnabled);
        }, width: Wide, height: High);
    });

    [Fact]
    public void TheMenuOffersRecoveryWhereItIsAvailable() => AppTest.Run(() =>
    {
        byte[]? current = null;
        var keys = new VaultRecoveryKeys(
            load: () => current is null ? null : (new SymmetricKey(current), KeyProtection.UserPresence),
            create: () =>
            {
                using var key = SymmetricKey.Generate();
                current = key.ToArray();
                return (new SymmetricKey(current), KeyProtection.UserPresence);
            },
            delete: () => current = null);
        using var vault = ManyAccounts(keys);
        var model = vault.Model;
        ViewHarness.Run(() => new MainWindowView(), model, host =>
        {
            var view = View(host);
            Assert.True(model.RecoveryAvailable);
            var items = view.BuildActionItems();
            Assert.Equal(
            [
                "ImportFromSdaMenuItem", "ImportFilesMenuItem", "RecoveryMenuItem", "AddAccountMenuItem", "CreateSteamAccountMenuItem", "",
                "OpenAccountsFolderMenuItem", "", "EditGroupsMenuItem",
            ], items.Select(item => item.Name));
            Assert.Equal("Import .vaultexport / reset…", ShellFix.Title(ShellFix.Item(items, "RecoveryMenuItem")));
            Assert.True(ShellFix.Has(host.Find<MenuButton>("AddButton").Menu!.Items.Cast<object>(), "RecoveryMenuItem"));

            // Recovery locks the vault and puts its sheet over the window.
            ShellFix.Choose(ShellFix.Item(items, "RecoveryMenuItem"));
            host.Drain();
            Assert.True(model.ShowingRecovery);
            Assert.False(model.Unlocked);
            Assert.NotNull(Sheet<VaultRecoverySheet>(host));
            Assert.IsType<LockedView>(host.Find<ContentControl>("ListHost").Content);
            CloseSheet<VaultRecoverySheet>(host);
            Assert.False(model.ShowingRecovery);
            Assert.Empty(host.OpenWindows());
        }, width: Wide, height: High);
    });

    [Fact]
    public void ToolbarAndMenusOpenTheirSheets() => AppTest.Run(() =>
    {
        using var vault = ManyAccounts();
        var model = vault.Model;
        ViewHarness.Run(() => new MainWindowView(), model, host =>
        {
            var view = View(host);
            Assert.Empty(host.OpenWindows());

            // "+" > Add account…
            ShellFix.Choose(ShellFix.Item(host.Find<MenuButton>("AddButton").Menu!.Items.Cast<object>(), "AddAccountMenuItem"));
            host.Drain();
            Assert.True(view.ShowAdd);
            Assert.NotNull(Sheet<AddAccountSheet>(host));
            Assert.Same(host.Window, host.OpenWindows().Single().Owner);
            // The list's own flag follows the window's.
            Assert.True(host.All<AccountList>().Single().ShowAdd);
            CloseSheet<AddAccountSheet>(host);
            Assert.False(view.ShowAdd);
            Assert.Empty(host.OpenWindows());

            // Export
            host.Click("ExportButton");
            Assert.True(view.ShowExport);
            Assert.NotNull(Sheet<ExportSheet>(host));
            CloseSheet<ExportSheet>(host);
            Assert.False(view.ShowExport);
            // … and from the compact window's menu.
            ShellFix.Choose(ShellFix.Item(view.BuildMoreItems(), "ExportMenuItem"));
            host.Drain();
            Assert.True(view.ShowExport);
            Assert.NotNull(Sheet<ExportSheet>(host));
            CloseSheet<ExportSheet>(host);
            Assert.Empty(host.OpenWindows());

            // Edit groups…: the model's flag, which the sidebar and the list's headers set too.
            ShellFix.Choose(ShellFix.Item(view.BuildActionItems(), "EditGroupsMenuItem"));
            host.Drain();
            Assert.True(model.ShowingGroups);
            Assert.NotNull(Sheet<GroupsSheet>(host));
            // The model takes the sheet away (the vault locked, the work is done).
            model.ShowingGroups = false;
            host.Drain();
            Assert.Empty(host.OpenWindows());
            // The user closes it.
            model.ShowingGroups = true;
            host.Drain();
            CloseSheet<GroupsSheet>(host);
            Assert.False(model.ShowingGroups);

            // Setting up Steam Guard for an account.
            model.GuardSetupPresentation = new SteamGuardSetupPresentation(ShellFix.Charlie);
            host.Drain();
            Assert.NotNull(Sheet<SteamGuardSetupView>(host));
            CloseSheet<SteamGuardSetupView>(host);
            Assert.Null(model.GuardSetupPresentation);
            Assert.Empty(host.OpenWindows());
        }, width: Wide, height: High);
    });

    // MARK: Compact and back

    [Fact]
    public void TheToggleResizesTheWindowAndSwapsThePanes() => AppTest.Run(() =>
    {
        const string expandedWidthKey = "VaultExpandedWindowWidth";
        var animations = Motion.AnimationsEnabledProvider;
        Motion.AnimationsEnabledProvider = () => false;
        using var vault = ManyAccounts();
        var model = vault.Model;
        try
        {
            ViewHarness.Run(() => new MainWindowView(), model, host =>
            {
                var panes = host.Find<Grid>("Panes");
                AssertSize(host, Wide, High);
                Assert.True(double.IsNaN(panes.Width));

                // While the frame moves the panes keep their width at the left and the window has no width limits.
                (double Width, HorizontalAlignment Alignment, double Min, double Max)? during = null;
                void Watch() => _ = host.View.Dispatcher.BeginInvoke(DispatcherPriority.Render,
                    new Action(() => during = (panes.Width, panes.HorizontalAlignment, host.Window.MinWidth, host.Window.MaxWidth)));

                host.Find<Button>("ToggleDetailsButton").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                Assert.True(model.ShowDetails);
                Assert.NotNull(model.ResizeLockWidth);
                Watch();
                StaTest.PumpUntil(() => model.ResizeLockWidth is null, Timeout, "the window to reach the compact width");
                host.Drain();
                Assert.NotNull(during);
                Assert.InRange(during.Value.Width, Wide - 1, Wide + 1);
                Assert.Equal(HorizontalAlignment.Left, during.Value.Alignment);
                Assert.Equal(0, during.Value.Min);
                Assert.Equal(double.PositiveInfinity, during.Value.Max);

                Assert.False(model.ShowDetails);
                Assert.True(double.IsNaN(panes.Width));
                Assert.Equal(HorizontalAlignment.Stretch, panes.HorizontalAlignment);
                AssertSize(host, Narrow, High);
                AssertLimits(host, expanded: false);
                Assert.Empty(host.All<SidebarView>());
                Assert.Empty(host.All<DetailsPane>());
                Assert.Single(host.All<FooterBar>());
                Assert.True(host.Find<MenuButton>("MoreButton").IsVisible);
                Assert.Equal("Expanded view", AutomationProperties.GetName(host.Find<Button>("ToggleDetailsButton")));

                // The compact window keeps the list width: it cannot be made wider, only taller.
                host.Window.Width += 200;
                host.Window.Height += 80;
                AssertSize(host, Narrow, High + 80);
                host.Window.Height -= 80;
                AssertSize(host, Narrow, High);

                // Ctrl+Shift+D is the same toggle.
                var binding = Assert.Single(host.Window.InputBindings.OfType<KeyBinding>(), candidate => candidate.Key == Key.D);
                Assert.Equal(ModifierKeys.Control | ModifierKeys.Shift, binding.Modifiers);
                Assert.True(binding.Command.CanExecute(null));
                during = null;
                binding.Command.Execute(null);
                Assert.False(model.ShowDetails);
                Watch();
                StaTest.PumpUntil(() => model.ResizeLockWidth is null, Timeout, "the window to reach the expanded width");
                host.Drain();
                Assert.NotNull(during);
                Assert.InRange(during.Value.Width, Narrow - 1, Narrow + 1);
                Assert.Equal(0, during.Value.Min);
                Assert.Equal(double.PositiveInfinity, during.Value.Max);
                Assert.True(model.ShowDetails);
                AssertSize(host, Wide, High);
                AssertLimits(host, expanded: true);
                Assert.Single(host.All<SidebarView>());
                Assert.Single(host.All<DetailsPane>());
                Assert.Empty(host.All<FooterBar>());

                // The expanded window gives its extra width to the details and cannot go under its minimum.
                host.Window.Width += 150;
                host.Window.Height += 60;
                AssertSize(host, Wide + 150, High + 60);
                Assert.Equal(190, host.Find<ContentControl>("SidebarHost").ActualWidth);
                Assert.Equal(300, host.Find<Grid>("ListColumn").ActualWidth);
                Assert.InRange(host.Find<Border>("DetailsColumn").ActualWidth, 649, 651);
                Assert.Equal(560 + 60, host.Find<Grid>("ListColumn").ActualHeight, 1.0);
                host.Window.Width -= 400;
                host.Window.Height -= 300;
                AssertSize(host, Wide, High);
            }, width: Wide, height: High);
        }
        finally
        {
            Motion.AnimationsEnabledProvider = animations;
            UserDefaults.Standard.RemoveObject(expandedWidthKey);
        }
    });

    [Fact]
    public void TheShortcutLivesOnlyWhileTheViewIsOnScreen() => AppTest.Run(() =>
    {
        using var vault = ManyAccounts();
        ViewHarness.Run(() => new MainWindowView(), vault.Model, host =>
        {
            _ = Assert.Single(host.Window.InputBindings.OfType<KeyBinding>(), binding => binding.Key == Key.D);
            host.Window.Content = new Border();
            host.Drain();
            Assert.DoesNotContain(host.Window.InputBindings.OfType<KeyBinding>(), binding => binding.Key == Key.D);
        }, width: Wide, height: High);
    });

    // MARK: Appearing

    [Fact]
    public void TheWindowTellsTheModelWhenItComesAndGoes() => AppTest.Run(() =>
    {
        using var vault = ManyAccounts();
        var model = vault.Model;
        var windows = new ShellWindows();
        model.Windows = windows;
        try
        {
            ViewHarness.Run(() => new MainWindowView(), model, host =>
            {
                Assert.Same(host.Window, model.MainWindow);
                // windowDidAppear: Vault comes to the front.
                Assert.Equal(1, windows.Activations);
                // A window with other content is not sized by this view.
                host.Window.Content = new Border();
                host.Drain();
            }, windows, width: Wide, height: High);
        }
        finally
        {
            model.Windows = NoAppWindows.Instance;
        }
    });

    // MARK: Dropped files

    [Fact]
    public void DroppedFilesAreImportedAndOtherDropsAreNot() => AppTest.Run(() =>
    {
        using var vault = ManyAccounts();
        var model = vault.Model;
        using var folder = new TempDirectory();
        var file = folder.File("accounts.txt");
        File.WriteAllText(file, "Login: zulu_login\nPassword: zulu-pass");
        ViewHarness.Run(() => new MainWindowView(), model, host =>
        {
            var view = View(host);
            Assert.True(view.AllowDrop);
            // Text, or a drop without files, is not for Vault.
            Assert.False(view.HandleDrop(new DataObject(DataFormats.UnicodeText, "zulu_login:zulu-pass")));
            Assert.False(view.HandleDrop(new DataObject(DataFormats.FileDrop, Array.Empty<string>())));
            Assert.Null(model.StatusMessage);
            Assert.Equal(9, model.Accounts.Count);

            Assert.True(view.HandleDrop(new DataObject(DataFormats.FileDrop, new[] { file })));
            StaTest.PumpUntil(() => model.StatusMessage is not null, Timeout, "the dropped file to be imported");
            Assert.Equal(10, model.Accounts.Count);
            Assert.Contains(model.Accounts, account => account.Login == "zulu_login");

            // Locked: the drop is taken and answered.
            model.Lock();
            host.Drain();
            model.StatusMessage = null;
            Assert.True(view.HandleDrop(new DataObject(DataFormats.FileDrop, new[] { file })));
            StaTest.PumpUntil(() => model.StatusMessage is not null, Timeout, "the drop on a locked vault to be answered");
            Assert.Equal("Unlock Vault before importing", model.StatusMessage);
        }, width: Wide, height: High);
    });
}
