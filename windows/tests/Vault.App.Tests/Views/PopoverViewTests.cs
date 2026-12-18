using System.IO;
using System.Windows;
using System.Windows.Controls;
using Vault.App.Design;
using Vault.App.Tests.Support;
using Vault.App.Views;
using Vault.Core;
using Xunit;

namespace Vault.App.Tests.Views;

/// <summary>PopoverView: the panel of the system tray icon.</summary>
[Collection(WpfCollection.Name)]
public sealed class PopoverViewTests
{
    private const long Time = 1_781_000_020;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static PopoverView View(ViewHost host) => (PopoverView)host.View;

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

    /// <summary>The tray panel hides its window and keeps the view; shown again it is the same view.</summary>
    private static void SetPanelOpen(ViewHost host, bool open)
    {
        host.View.Visibility = open ? Visibility.Visible : Visibility.Hidden;
        host.Drain();
    }

    [Fact]
    public void ThePanelShowsTheCompactListAndTheFooterWithOpen() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        var model = vault.Model;
        model.GuardClock.Update(Time);
        ViewHarness.RunInLightAndDark(() => new PopoverView(), model, host =>
        {
            // Metrics.popoverSize
            Assert.Equal(320, Metrics.PopoverSize.Width);
            Assert.Equal(460, Metrics.PopoverSize.Height);
            Assert.Equal(320, host.View.ActualWidth);
            Assert.Equal(460, host.View.ActualHeight);

            var list = Assert.IsType<AccountList>(host.Find<ContentControl>("ListHost").Content);
            Assert.True(list.InPopover);
            Assert.False(list.AllowsReorder);
            Assert.False(list.PinsSectionHeaders);
            // The main window is expanded; the panel's list is compact all the same.
            Assert.True(model.ShowDetails);
            Assert.True(list.Compact);
            Assert.True(ShellFix.Shows(host.Find<GroupChips>("Chips")));
            Assert.True(ShellFix.Shows(host.Find<MenuButton>("ArchiveButton")));

            var footer = host.Find<FooterBar>("Footer");
            Assert.True(footer.ShowOpen);
            Assert.True(ShellFix.Shows(footer));
            // The footer sits at the bottom edge, the list takes the rest.
            Assert.Equal(460, footer.TranslatePoint(new Point(0, footer.ActualHeight), host.View).Y, 0.6);
            Assert.Equal(320, list.ActualWidth);

            host.AssertQuietRefresh(model.GuardClock);
            _ = host.SavePng(ShellFix.Pictures, "popover-many-accounts");
        });
    });

    [Fact]
    public void LockedAndEmptyPanels() => AppTest.Run(() =>
    {
        using (var locked = ShellFix.LockedVault())
        {
            ViewHarness.RunInLightAndDark(() => new PopoverView(), locked.Model, host =>
            {
                Assert.IsType<LockedView>(host.Find<ContentControl>("ListHost").Content);
                Assert.Empty(host.All<AccountList>());
                Assert.Equal(320, host.View.ActualWidth);
                Assert.Equal(460, host.View.ActualHeight);
                _ = host.SavePng(ShellFix.Pictures, "popover-locked");
            });
        }
        using var empty = ShellFix.Vault(new VaultDocument());
        ViewHarness.RunInLightAndDark(() => new PopoverView(), empty.Model, host =>
        {
            Assert.IsType<AccountList>(host.Find<ContentControl>("ListHost").Content);
            Assert.Equal("No accounts yet", host.Find<TextBlock>("EmptyText").Text);
            _ = host.SavePng(ShellFix.Pictures, "popover-empty-vault");
        });
    });

    [Fact]
    public void LockingSwapsTheListForTheLock() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        var model = vault.Model;
        ViewHarness.Run(() => new PopoverView(), model, host =>
        {
            var list = host.Find<ContentControl>("ListHost").Content;
            _ = Assert.IsType<AccountList>(list);
            // Nothing changed: the same list (its scroll position and search stay).
            model.NotifyChanged();
            host.Drain();
            Assert.Same(list, host.Find<ContentControl>("ListHost").Content);

            model.Lock();
            host.Drain();
            Assert.IsType<LockedView>(host.Find<ContentControl>("ListHost").Content);
            Assert.Empty(host.All<AccountList>());
        });
    });

    [Fact]
    public void SheetsAreUpOnlyWhileThePanelIsOpen() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        var model = vault.Model;
        ViewHarness.Run(() => new PopoverView(), model, host =>
        {
            // "Edit groups…" from the panel's list.
            model.ShowingGroups = true;
            host.Drain();
            Assert.NotNull(Sheet<GroupsSheet>(host));
            Assert.Same(host.Window, host.OpenWindows().Single().Owner);

            // The panel closes: its sheet goes, the model's flag stays (the main window may be showing the same sheet).
            SetPanelOpen(host, false);
            Assert.Empty(host.OpenWindows());
            Assert.True(model.ShowingGroups);
            // Asked for while the panel is closed (from the main window): nothing opens on the hidden panel.
            model.ShowingGroups = false;
            host.Drain();
            model.ShowingGroups = true;
            host.Drain();
            Assert.Empty(host.OpenWindows());

            // The panel opens again while the flag is up: the sheet is there, and closing it ends it for the model.
            SetPanelOpen(host, true);
            Assert.NotNull(Sheet<GroupsSheet>(host));
            CloseSheet<GroupsSheet>(host);
            Assert.False(model.ShowingGroups);
            Assert.Empty(host.OpenWindows());

            // Setting up Steam Guard: closed by its button, the setup is over for the model.
            model.GuardSetupPresentation = new SteamGuardSetupPresentation(ShellFix.Charlie);
            host.Drain();
            Assert.NotNull(Sheet<SteamGuardSetupView>(host));
            CloseSheet<SteamGuardSetupView>(host);
            Assert.Null(model.GuardSetupPresentation);
            Assert.Empty(host.OpenWindows());

            // The panel closes under the setup: the setup view closes its service when it goes (.onDisappear), which
            // ends the setup, as on the Mac when the menu bar window closes. It does not come back with the panel.
            model.GuardSetupPresentation = new SteamGuardSetupPresentation(ShellFix.Charlie);
            host.Drain();
            Assert.NotNull(Sheet<SteamGuardSetupView>(host));
            SetPanelOpen(host, false);
            Assert.Empty(host.OpenWindows());
            Assert.Null(model.GuardSetupPresentation);
            SetPanelOpen(host, true);
            Assert.Empty(host.OpenWindows());
        });
    });

    [Fact]
    public void AddAccountFromTheEmptyPanelIsForgottenWhenThePanelCloses() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault(new VaultDocument());
        var model = vault.Model;
        ViewHarness.Run(() => new PopoverView(), model, host =>
        {
            var view = View(host);
            host.Click("AddAccountButton");
            Assert.True(view.ShowAdd);
            Assert.NotNull(Sheet<AddAccountSheet>(host));
            CloseSheet<AddAccountSheet>(host);
            Assert.False(view.ShowAdd);

            // Left open when the panel closes: the next time the panel opens it starts without the sheet.
            host.Click("AddAccountButton");
            Assert.NotNull(Sheet<AddAccountSheet>(host));
            SetPanelOpen(host, false);
            Assert.Empty(host.OpenWindows());
            Assert.False(view.ShowAdd);
            SetPanelOpen(host, true);
            Assert.Empty(host.OpenWindows());
            Assert.False(host.All<AccountList>().Single().ShowAdd);
        });
    });

    [Fact]
    public void FilesDroppedOnThePanelAreImported() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        var model = vault.Model;
        using var folder = new TempDirectory();
        var file = folder.File("accounts.txt");
        File.WriteAllText(file, "Login: yankee_login\nPassword: yankee-pass");
        ViewHarness.Run(() => new PopoverView(), model, host =>
        {
            var view = View(host);
            Assert.True(view.AllowDrop);
            Assert.False(view.HandleDrop(new DataObject(DataFormats.UnicodeText, "yankee_login:yankee-pass")));
            Assert.Null(model.StatusMessage);
            Assert.True(view.HandleDrop(new DataObject(DataFormats.FileDrop, new[] { file })));
            StaTest.PumpUntil(() => model.StatusMessage is not null, Timeout, "the dropped file to be imported");
            Assert.Contains(model.Accounts, account => account.Login == "yankee_login");
        });
    });
}
