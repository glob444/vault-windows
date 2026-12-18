using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using Vault.App.Design;
using Vault.App.Platform;
using Vault.App.Tests.Support;
using Vault.App.Views;
using Vault.Core;
using Xunit;
using static Vault.App.Tests.Views.SettingsTestSupport;

namespace Vault.App.Tests.Views;

[Collection(WpfCollection.Name)]
public sealed class VaultSettingsViewTests
{
    private const string ExePath = @"C:\Program Files\Vault\Vault.exe";

    private static HistoryDocument OneChange(Guid accountID) => new()
    {
        Entries = [new HistoryEntry { AccountID = accountID, Kind = HistoryKind.Changed, Summary = "Changed password" }],
    };

    private static VaultSettingsView Settings(PlatformTestRegistry registry) =>
        new() { LoginItem = new LaunchAtLogin(registry.Root, "Vault", ExePath) };

    /// <summary>Picks a page in the sidebar list as UI Automation does (the list's item peer, SelectionItem.Select).</summary>
    private static void ShowPage(ViewHost host, VaultSettingsView.Page page)
    {
        var list = host.Find<ListBox>("PageList");
        Assert.True(list.IsVisible && list.IsEnabled);
        var peer = (ListBoxAutomationPeer)UIElementAutomationPeer.CreatePeerForElement(list);
        var item = peer.GetChildren()[(int)page];
        Assert.Equal(VaultSettingsView.Pages[(int)page].Title, item.GetName());
        ((ISelectionItemProvider)item.GetPattern(PatternInterface.SelectionItem)).Select();
        host.Drain();
    }

    [Fact]
    public void SecurityPageUnlockedShowsHistoryAndPreferences() => AppTest.Run(() =>
    {
        using var registry = new PlatformTestRegistry();
        var account = TestVault.Account("Main");
        using var vault = new TestVault(new VaultDocument { Accounts = [account] }, history: OneChange(account.Id));
        ViewHarness.RunInLightAndDark(() => Settings(registry), vault.Model, host =>
        {
            Assert.Equal("Security", TextOf(host, "PageTitleText"));
            Assert.Equal("Locking and copied values", TextOf(host, "PageSubtitleText"));
            Assert.StartsWith("History: 1 entries, 0 deleted accounts, ", TextOf(host, "HistoryLabel"), StringComparison.Ordinal);
            Assert.EndsWith(" MB", TextOf(host, "HistoryLabel"), StringComparison.Ordinal);
            Assert.True(host.Find<Button>("ClearHistoryButton").IsEnabled);
            Assert.Contains("Vault is unlocked", host.All<TextBlock>().Select(block => block.Text));
            Assert.True(Shows(host, "SecurityPage"));
            Assert.False(Shows(host, "GeneralPage"));
            Assert.Equal(540, host.View.ActualHeight, 0);
            Snap(host, "settings-security-unlocked");
        });
    });

    [Fact]
    public void SecurityPageLockedCannotClearHistory() => AppTest.Run(() =>
    {
        using var registry = new PlatformTestRegistry();
        using var vault = new TestVault(locked: true);
        ViewHarness.RunInLightAndDark(() => Settings(registry), vault.Model, host =>
        {
            Assert.Equal("Unlock Vault to manage history.", TextOf(host, "HistoryLabel"));
            Assert.False(host.Find<Button>("ClearHistoryButton").IsEnabled);
            Assert.Contains("Vault is locked", host.All<TextBlock>().Select(block => block.Text));
            Snap(host, "settings-security-locked");
        });
    });

    [Fact]
    public void SecurityControlsWriteThePreferences() => AppTest.Run(() =>
    {
        using var registry = new PlatformTestRegistry();
        using var vault = new TestVault();
        ViewHarness.Run(() => Settings(registry), vault.Model, host =>
        {
            var start = vault.Model.Preferences;
            Pick(host, "AutoLockPicker", VaultSettingsView.AutoLockChoices.Count - 1);
            Assert.Equal(VaultSettingsView.AutoLockChoices[^1].Value, vault.Model.Preferences.AutoLockSeconds);
            Pick(host, "ClipboardPicker", 0);
            Assert.Equal(VaultSettingsView.ClipboardChoices[0].Value, vault.Model.Preferences.ClearClipboardSeconds);
            Pick(host, "RetentionPicker", 0);
            Assert.Equal(VaultSettingsView.RetentionChoices[0].Value, vault.Model.Preferences.DeletedRetentionDays);
            host.Click("LockOnSleepSwitch");
            Assert.Equal(!start.LockOnSleep, vault.Model.Preferences.LockOnSleep);
            host.Click("ClearOnLockSwitch");
            Assert.Equal(!start.ClearClipboardOnLock, vault.Model.Preferences.ClearClipboardOnLock);
            // The pickers show what is stored.
            Assert.Equal(vault.Model.Preferences.AutoLockSeconds, host.Find<ComboBox>("AutoLockPicker").SelectedValue);
            vault.Model.Preferences = start;
        });
    });

    [Fact]
    public void PickerTitlesMatchSwift()
    {
        Assert.Equal("Never", VaultSettingsView.Duration(0));
        Assert.Equal("30 seconds", VaultSettingsView.Duration(30));
        Assert.Equal("1 minute", VaultSettingsView.Duration(60));
        Assert.Equal("5 minutes", VaultSettingsView.Duration(300));
        Assert.Equal(VaultPreferences.AutoLockOptions.Count, VaultSettingsView.AutoLockChoices.Count);
        Assert.Contains(VaultSettingsView.RetentionChoices, choice => choice.Title == "Never" && choice.Value == 0);
        Assert.Equal(["Security", "General", "Browser", "Network", "Cargo"], VaultSettingsView.Pages.Select(page => page.Title));
    }

    [Fact]
    public void GeneralPageTurnsLaunchAtLoginOnAndOffInTheRegistry() => AppTest.Run(() =>
    {
        using var registry = new PlatformTestRegistry();
        using var vault = new TestVault();
        ViewHarness.Run(() => Settings(registry), vault.Model, host =>
        {
            ShowPage(host, VaultSettingsView.Page.General);
            Assert.Equal("General", TextOf(host, "PageTitleText"));
            var item = new LaunchAtLogin(registry.Root, "Vault", ExePath);
            Assert.Equal(LaunchAtLoginStatus.NotRegistered, item.Status);
            Assert.False(host.Find<CheckBox>("LaunchAtLoginSwitch").IsChecked);
            Assert.Contains("Off", host.All<TextBlock>().Select(block => block.Text));

            host.Click("LaunchAtLoginSwitch");
            Assert.Equal(LaunchAtLoginStatus.Enabled, item.Status);
            Assert.True(host.Find<CheckBox>("LaunchAtLoginSwitch").IsChecked);
            Assert.Contains("Enabled for this Windows user.", host.All<TextBlock>().Select(block => block.Text));

            host.Click("LaunchAtLoginSwitch");
            Assert.Equal(LaunchAtLoginStatus.NotRegistered, item.Status);
            Assert.False(host.Find<CheckBox>("LaunchAtLoginSwitch").IsChecked);
        });
    });

    [Fact]
    public void GeneralPageShowsAnEntrySwitchedOffInWindowsSettings() => AppTest.Run(() =>
    {
        using var registry = new PlatformTestRegistry();
        var item = new LaunchAtLogin(registry.Root, "Vault", ExePath);
        item.Register();
        // Windows Settings > Apps > Startup writes this when the user switches the entry off.
        using (var approved = registry.Root.CreateSubKey(LaunchAtLogin.ApprovedKey, writable: true))
        {
            approved.SetValue("Vault", new byte[] { 3, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, Microsoft.Win32.RegistryValueKind.Binary);
        }
        Assert.Equal(LaunchAtLoginStatus.RequiresApproval, item.Status);
        using var vault = new TestVault();
        using var launcher = new RecordingLauncher();
        ViewHarness.RunInLightAndDark(() => Settings(registry), vault.Model, host =>
        {
            ShowPage(host, VaultSettingsView.Page.General);
            Assert.True(host.Find<CheckBox>("LaunchAtLoginSwitch").IsChecked);
            Assert.Contains("Waiting to be switched on in Windows Settings > Apps > Startup.", host.All<TextBlock>().Select(block => block.Text));
            Assert.True(Shows(host, "StartupAppsButton"));
            Snap(host, "settings-general-needs-approval");
            host.Click("StartupAppsButton");
            WaitFor(() => { lock (launcher.Opened) return launcher.Opened.Count > 0; }, "Windows Settings to be opened");
        });
        Assert.All(launcher.Opened, target => Assert.StartsWith("ms-settings:", target, StringComparison.Ordinal));
    });

    [Fact]
    public void GeneralPageInLightAndDark() => AppTest.Run(() =>
    {
        using var registry = new PlatformTestRegistry();
        using var vault = new TestVault();
        ViewHarness.RunInLightAndDark(() => Settings(registry), vault.Model, host =>
        {
            ShowPage(host, VaultSettingsView.Page.General);
            Assert.False(Shows(host, "StartupAppsButton"));
            Assert.False(Shows(host, "LoginErrorText"));
            Snap(host, "settings-general");
        });
    });

    [Fact]
    public void GeneralSwitchesWriteThePreferences() => AppTest.Run(() =>
    {
        using var registry = new PlatformTestRegistry();
        using var vault = new TestVault();
        ViewHarness.Run(() => Settings(registry), vault.Model, host =>
        {
            ShowPage(host, VaultSettingsView.Page.General);
            var start = vault.Model.Preferences;
            host.Click("KeepInDockSwitch");
            Assert.Equal(!start.KeepInDock, vault.Model.Preferences.KeepInDock);
            host.Click("HideCodesSwitch");
            Assert.Equal(!start.HideListCodes, vault.Model.Preferences.HideListCodes);
            host.Click("CopyOnClickSwitch");
            Assert.Equal(!start.CopyCodeOnClick, vault.Model.Preferences.CopyCodeOnClick);
            Pick(host, "AppearancePicker", 1);
            Assert.Equal(VaultPreferencesAppearance.Light, vault.Model.Preferences.Appearance);
            vault.Model.Preferences = start;
        });
    });

    [Fact]
    public void BrowserPageInLightAndDark() => AppTest.Run(() =>
    {
        using var registry = new PlatformTestRegistry();
        using var vault = new TestVault();
        ViewHarness.RunInLightAndDark(() => Settings(registry), vault.Model, host =>
        {
            ShowPage(host, VaultSettingsView.Page.Browser);
            Assert.Equal("Browser", TextOf(host, "PageTitleText"));
            Assert.True(Shows(host, "BrowserPage"));
            Assert.False(string.IsNullOrEmpty(TextOf(host, "BrowserNameText")));
            Snap(host, "settings-browser");
        });
    });

    [Fact]
    public void NetworkPageHostsTheProxyPaneAndIsTaller() => AppTest.Run(() =>
    {
        using var registry = new PlatformTestRegistry();
        using var vault = new TestVault(new VaultDocument { Accounts = [TestVault.Account("Main")] });
        vault.Model.ProxyLocations = OfflineLocations(vault.Model);
        ViewHarness.RunInLightAndDark(() => Settings(registry), vault.Model, host =>
        {
            ShowPage(host, VaultSettingsView.Page.Network);
            Assert.IsType<ProxySettingsPane>(host.Find<ContentControl>("PaneHost").Content);
            Assert.Equal(740, host.View.ActualHeight, 0);
            Assert.False(Shows(host, "SecurityPage"));
            Snap(host, "settings-network");
            ShowPage(host, VaultSettingsView.Page.Security);
            Assert.Null(host.Find<ContentControl>("PaneHost").Content);
            Assert.Equal(540, host.View.ActualHeight, 0);
        });
    });

    [Fact]
    public void CargoPageHostsTheCargoPane() => AppTest.Run(() =>
    {
        using var registry = new PlatformTestRegistry();
        using var vault = new TestVault();
        using var folder = new TempDirectory();
        vault.Model.Cargo = Cargo(vault.Model, folder.Path);
        ViewHarness.RunInLightAndDark(() => Settings(registry), vault.Model, host =>
        {
            ShowPage(host, VaultSettingsView.Page.Cargo);
            var pane = Assert.IsType<CargoSettingsPane>(host.Find<ContentControl>("PaneHost").Content);
            Assert.Same(vault.Model.Cargo, pane.Service);
            Snap(host, "settings-cargo");
        });
    });

    [Fact]
    public void ClearHistoryAsksThenClears() => AppTest.Run(() =>
    {
        using var registry = new PlatformTestRegistry();
        var account = TestVault.Account("Main");
        using var vault = new TestVault(new VaultDocument { Accounts = [account] }, history: OneChange(account.Id),
            authenticate: _ => Task.FromResult(true));
        ViewHarness.Run(() => Settings(registry), vault.Model, host =>
        {
            host.Click("ClearHistoryButton");
            WaitFor(() => SheetHost.Current(host.Window) is not null, "the clear-history alert");
            var alert = SheetHost.Current(host.Window)!;
            Assert.Contains("Clear change history?", Descendants(alert.Content).OfType<TextBlock>().Select(block => block.Text));
            host.Click(ButtonTitled(alert.Content, "Clear change history"));
            WaitFor(() => SheetHost.Current(host.Window) is null, "the alert to close");
            Assert.DoesNotContain(vault.Model.History?.Entries ?? [], entry => entry.Kind == HistoryKind.Changed);
            Assert.False(host.Find<Button>("ClearHistoryButton").IsEnabled);
        });
    });

    [Fact]
    public void ClearHistoryCancelledKeepsHistory() => AppTest.Run(() =>
    {
        using var registry = new PlatformTestRegistry();
        var account = TestVault.Account("Main");
        using var vault = new TestVault(new VaultDocument { Accounts = [account] }, history: OneChange(account.Id),
            authenticate: _ => Task.FromResult(true));
        ViewHarness.Run(() => Settings(registry), vault.Model, host =>
        {
            host.Click("ClearHistoryButton");
            WaitFor(() => SheetHost.Current(host.Window) is not null, "the clear-history alert");
            host.Click(ButtonTitled(SheetHost.Current(host.Window)!.Content, "Cancel"));
            WaitFor(() => SheetHost.Current(host.Window) is null, "the alert to close");
            Assert.Contains(vault.Model.History!.Entries, entry => entry.Kind == HistoryKind.Changed);
        });
    });

    [Fact]
    public void ClearHistoryRefusedAuthenticationShowsNoAlert() => AppTest.Run(() =>
    {
        using var registry = new PlatformTestRegistry();
        var account = TestVault.Account("Main");
        using var vault = new TestVault(new VaultDocument { Accounts = [account] }, history: OneChange(account.Id),
            authenticate: _ => Task.FromResult(false));
        ViewHarness.Run(() => Settings(registry), vault.Model, host =>
        {
            host.Click("ClearHistoryButton");
            for (var i = 0; i < 5; i++) host.Drain();
            Assert.Null(SheetHost.Current(host.Window));
            Assert.Contains(vault.Model.History!.Entries, entry => entry.Kind == HistoryKind.Changed);
        });
    });
}
