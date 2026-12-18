using System.Windows.Controls;
using Vault.App.Tests.Support;
using Vault.App.Views;
using Vault.Core;
using Xunit;
using static Vault.App.Tests.Views.SettingsTestSupport;

namespace Vault.App.Tests.Views;

[Collection(WpfCollection.Name)]
public sealed class ProxySettingsPaneTests
{
    private const double Width = 497; // The Settings content column: 690 - 144 - 1 - 2 × 24.

    [Fact]
    public void GlobalWithoutProxiesIsADirectConnection() => AppTest.Run(() =>
    {
        using var vault = new TestVault(new VaultDocument { Accounts = [TestVault.Account("Main")] });
        vault.Model.ProxyLocations = OfflineLocations(vault.Model);
        ViewHarness.RunInLightAndDark(() => new ProxySettingsPane(), vault.Model, host =>
        {
            Assert.Equal("Global connection", TextOf(host, "HeroTitleText"));
            Assert.Equal("Direct connection", TextOf(host, "StatusLabel"));
            Assert.Equal("Direct", TextOf(host, "MiddleNodeText"));
            Assert.False(host.Find<CheckBox>("GlobalProxySwitch").IsChecked);
            Assert.False(Shows(host, "RoutePicker"));
            Assert.False(Shows(host, "OverridesLabel"));
            Assert.False(host.Find<Button>("ApplyButton").IsEnabled);
            Assert.False(host.Find<Button>("TestButton").IsEnabled);
            Assert.False(Shows(host, "FeedbackRow"));
            Assert.False(Shows(host, "LockedCard"));
            Snap(host, "proxy-global-direct");
        }, width: Width, height: 1100);
    });

    [Fact]
    public void GlobalWithManyProxiesShowsOverridesAndTheExit() => AppTest.Run(() =>
    {
        var accounts = Enumerable.Range(1, 6).Select(i => TestVault.Account($"Bot {i}")).ToList();
        var endpoint = Endpoint();
        var settings = new ProxySettings
        {
            Enabled = true,
            Endpoint = endpoint,
            Accounts = new Dictionary<string, AccountProxyRule>
            {
                [accounts[0].Id.UuidString()] = new() { Mode = AccountProxyRuleMode.Direct },
                [accounts[1].Id.UuidString()] = new() { Mode = AccountProxyRuleMode.Custom, Endpoint = Endpoint("second.example.net", "2080") },
                [accounts[2].Id.UuidString()] = new() { Mode = AccountProxyRuleMode.Custom, Endpoint = Endpoint("third.example.net", "3080") },
            }.ToValueDictionary(),
        };
        using var vault = new TestVault(new VaultDocument { Accounts = [.. accounts], ProxySettings = settings });
        vault.Model.ProxyLocations = OfflineLocations(vault.Model, endpoint);
        ViewHarness.RunInLightAndDark(() => new ProxySettingsPane(), vault.Model, host =>
        {
            Assert.Equal("Proxy required", TextOf(host, "StatusLabel"));
            Assert.Equal("Proxy", TextOf(host, "MiddleNodeText"));
            Assert.True(host.Find<CheckBox>("GlobalProxySwitch").IsChecked);
            Assert.True(Shows(host, "OverridesLabel"));
            Assert.Equal("proxy.example.net", host.Find<TextBox>("HostField").Text);
            Assert.Equal("1080", host.Find<TextBox>("PortField").Text);
            Assert.Equal("relay", host.Find<TextBox>("UsernameField").Text);
            Assert.True(host.Find<Button>("TestButton").IsEnabled);
            Assert.Contains(host.All<TextBlock>(), block => block.IsVisible && block.Text.StartsWith("Exits in ", StringComparison.Ordinal));
            Snap(host, "proxy-global-many");
        }, width: Width, height: 1300);
    });

    [Fact]
    public void TypingMarksTheDraftDirtyAndRevertRestores() => AppTest.Run(() =>
    {
        using var vault = new TestVault();
        vault.Model.ProxyLocations = OfflineLocations(vault.Model);
        ViewHarness.Run(() => new ProxySettingsPane(), vault.Model, host =>
        {
            var pane = (ProxySettingsPane)host.View;
            host.Type("HostField", "edited.example.net");
            host.Type("PortField", "8080");
            TypeSecret(host, "PasswordField", "s3cret");
            Assert.Equal("Unsaved changes", TextOf(host, "StatusLabel"));
            Assert.Equal("edited.example.net", pane.Draft.Endpoint.Host);
            Assert.Equal("8080", pane.Draft.Endpoint.Port);
            Assert.Equal("s3cret", pane.Draft.Endpoint.Password);
            Assert.True(host.Find<Button>("ApplyButton").IsEnabled);
            Assert.True(host.Find<Button>("RevertButton").IsEnabled);
            Snap(host, "proxy-global-dirty");
            host.Click("RevertButton");
            Assert.Equal("", pane.Draft.Endpoint.Host);
            Assert.Equal("", host.Find<TextBox>("HostField").Text);
            Assert.Equal("", host.Find<PasswordBox>("PasswordField").Password);
            Assert.Equal("Direct connection", TextOf(host, "StatusLabel"));
            Assert.Equal(new ProxySettings(), vault.Model.ProxySettings);
        }, width: Width, height: 1100);
    });

    [Fact]
    public void AnInvalidProxyShowsTheErrorAndSavesNothing() => AppTest.Run(() =>
    {
        using var vault = new TestVault(new VaultDocument { Accounts = [TestVault.Account("Main")] });
        vault.Model.ProxyLocations = OfflineLocations(vault.Model);
        ViewHarness.RunInLightAndDark(() => new ProxySettingsPane(), vault.Model, host =>
        {
            host.Click("GlobalProxySwitch");
            host.Type("PortField", "not a port");
            host.Click("ApplyButton");
            Assert.True(Shows(host, "FeedbackRow"));
            Assert.Equal(ProxyError.InvalidEndpoint.Message, TextOf(host, "FeedbackText"));
            Assert.False(vault.Model.ProxySettings.Enabled);
            Assert.Equal("Unsaved changes", TextOf(host, "StatusLabel"));
            Snap(host, "proxy-error");
            host.Click("RevertButton");
        }, width: Width, height: 1100);
    });

    [Fact]
    public void AccountRouteModesWriteTheAccountRule() => AppTest.Run(() =>
    {
        var account = TestVault.Account("Main");
        using var vault = new TestVault(new VaultDocument { Accounts = [account] });
        vault.Model.ProxyLocations = OfflineLocations(vault.Model);
        ViewHarness.RunInLightAndDark(() => new ProxySettingsPane { AccountID = account.Id }, vault.Model, host =>
        {
            var pane = (ProxySettingsPane)host.View;
            Assert.Equal("Account connection", TextOf(host, "HeroTitleText"));
            Assert.True(Shows(host, "RoutePicker"));
            Assert.False(Shows(host, "GlobalProxySwitch"));
            Assert.False(Shows(host, "OwnPortsSwitch"));
            Assert.False(Shows(host, "HostField"));

            Pick(host, "RoutePicker", 2);
            Assert.Equal(AccountProxyRuleMode.Custom, pane.Draft.Rule(account.Id).Mode);
            Assert.True(Shows(host, "HostField"));
            host.Type("HostField", "account.example.net");
            host.Type("PortField", "9050");
            Assert.Equal("account.example.net", pane.Draft.Rule(account.Id).Endpoint.Host);
            Assert.Equal("9050", pane.Draft.Rule(account.Id).Endpoint.Port);
            Assert.Equal("Proxy", TextOf(host, "MiddleNodeText"));
            Snap(host, "proxy-account-custom");

            Pick(host, "RoutePicker", 1);
            Assert.Equal(AccountProxyRuleMode.Direct, pane.Draft.Rule(account.Id).Mode);
            Assert.False(Shows(host, "HostField"));
            Assert.Equal("Direct", TextOf(host, "MiddleNodeText"));
            Snap(host, "proxy-account-direct");
            host.Click("RevertButton");
            Assert.Equal(AccountProxyRuleMode.Inherit, pane.Draft.Rule(account.Id).Mode);
        }, width: Width, height: 1000);
    });

    [Fact]
    public void OwnPortsEditTheRange() => AppTest.Run(() =>
    {
        using var vault = new TestVault(new VaultDocument { Accounts = [TestVault.Account("Main")] });
        vault.Model.ProxyLocations = OfflineLocations(vault.Model);
        ViewHarness.Run(() => new ProxySettingsPane(), vault.Model, host =>
        {
            var pane = (ProxySettingsPane)host.View;
            Assert.False(Shows(host, "FirstPortField"));
            host.Click("OwnPortsSwitch");
            Assert.NotNull(pane.Draft.AccountPorts);
            Assert.Equal("10000", host.Find<TextBox>("FirstPortField").Text);
            Assert.Equal("20000", host.Find<TextBox>("LastPortField").Text);
            host.Type("LastPortField", "10500");
            Assert.Equal(10500, pane.Draft.AccountPorts!.Last);
            // Swift keeps digits only, at most five, and reads nothing as 0 (shown as an empty field).
            host.Type("FirstPortField", "12a");
            Assert.Equal(12, pane.Draft.AccountPorts!.First);
            host.Type("FirstPortField", "1234567");
            Assert.Equal(12345, pane.Draft.AccountPorts!.First);
            host.Type("FirstPortField", "abc");
            Assert.Equal(0, pane.Draft.AccountPorts!.First);
            host.Type("FirstPortField", "10000");
            Snap(host, "proxy-own-ports");
            host.Click("OwnPortsSwitch");
            Assert.Null(pane.Draft.AccountPorts);
        }, width: Width, height: 1200);
    });

    [Fact]
    public void AnExitThatCannotBeFoundSaysSo() => AppTest.Run(() =>
    {
        var settings = new ProxySettings { Enabled = true, Endpoint = Endpoint() };
        using var vault = new TestVault(new VaultDocument { ProxySettings = settings });
        vault.Model.ProxyLocations = OfflineLocations(vault.Model);
        ViewHarness.RunInLightAndDark(() => new ProxySettingsPane(), vault.Model, host =>
        {
            WaitFor(() => Shows(host, "FailedText"), "the exit check to fail");
            Assert.Equal("Could not find where this proxy exits. Browsers use this PC’s time and language.", TextOf(host, "FailedText"));
            Assert.True(Shows(host, "CheckAgainButton"));
            Snap(host, "proxy-exit-failed");
        }, width: Width, height: 1100);
    });

    [Fact]
    public void LockedShowsTheUnlockCard() => AppTest.Run(() =>
    {
        using var vault = new TestVault(locked: true);
        vault.Model.ProxyLocations = OfflineLocations(vault.Model);
        ViewHarness.RunInLightAndDark(() => new ProxySettingsPane(), vault.Model, host =>
        {
            Assert.True(Shows(host, "LockedCard"));
            Assert.True(Shows(host, "UnlockButton"));
            Assert.False(Shows(host, "HostField"));
            Assert.False(Shows(host, "OwnPortsSwitch"));
            Snap(host, "proxy-locked");
        }, width: Width, height: 900);
    });

    [Fact]
    public void ApplySavesTheRoute() => AppTest.Run(() =>
    {
        using var vault = new TestVault(new VaultDocument { Accounts = [TestVault.Account("Main")] });
        vault.Model.ProxyLocations = OfflineLocations(vault.Model);
        ViewHarness.Run(() => new ProxySettingsPane(), vault.Model, host =>
        {
            host.Click("GlobalProxySwitch");
            host.Type("HostField", "saved.example.net");
            host.Type("PortField", "1080");
            host.Click("ApplyButton");
            Assert.True(vault.Model.ProxySettings.Enabled);
            Assert.Equal("saved.example.net", vault.Model.ProxySettings.Endpoint.Host);
            Assert.Equal("1080", vault.Model.ProxySettings.Endpoint.Port);
            Assert.Equal("Proxy required", TextOf(host, "StatusLabel"));
            Assert.False(host.Find<Button>("ApplyButton").IsEnabled);
        }, width: Width, height: 1100);
    });
}
