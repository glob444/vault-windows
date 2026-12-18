using System.IO;
using System.Windows.Controls;
using Vault.App.Tests.Support;
using Vault.App.Views;
using Vault.Core;
using Xunit;
using static Vault.App.Tests.Views.SettingsTestSupport;

namespace Vault.App.Tests.Views;

/// <summary>CargoSettingsPane, CargoAccountActions and CargoAccountStatus.</summary>
[Collection(WpfCollection.Name)]
public sealed class CargoSettingsTests
{
    private const double Width = 497; // The Settings content column.

    [Fact]
    public void UnpairedCreatesTheSigningKey() => AppTest.Run(() =>
    {
        using var folder = new TempDirectory();
        using var vault = new TestVault();
        var service = Cargo(vault.Model, folder.Path);
        ViewHarness.RunInLightAndDark(() => new CargoSettingsPane { Service = service }, vault.Model, host =>
        {
            Assert.False(Shows(host, "LockedText"));
            Assert.True(Shows(host, "CreateSigningKeyButton"));
            Assert.False(Shows(host, "PublishSigningKeyButton"));
            Assert.False(Shows(host, "PinnedFingerprintText"));
            Assert.False(host.Find<Button>("PinButton").IsEnabled);
            Assert.Equal(Path.Combine(folder.Path, "Cargo Handoff"), TextOf(host, "HandoffFolderText"));
            Snap(host, "cargo-unpaired");
        }, width: Width);
        ViewHarness.Run(() => new CargoSettingsPane { Service = service }, vault.Model, host =>
        {
            host.Click("CreateSigningKeyButton");
            Assert.NotNull(vault.Model.Document?.CargoPairing);
            Assert.True(Shows(host, "PublishSigningKeyButton"));
            Assert.False(Shows(host, "CreateSigningKeyButton"));
            Assert.False(string.IsNullOrEmpty(TextOf(host, "SignerFingerprintText")));
            Assert.True(host.Find<Button>("PinButton").IsEnabled);
            Assert.True(Directory.EnumerateFiles(Path.Combine(folder.Path, "Cargo Handoff"), "*", SearchOption.AllDirectories).Any());
        }, width: Width);
    });

    [Fact]
    public void PairedShowsBothFingerprints() => AppTest.Run(() =>
    {
        using var folder = new TempDirectory();
        using var vault = new TestVault(new VaultDocument { CargoPairing = Pairing(pinned: true) });
        var service = Cargo(vault.Model, folder.Path);
        ViewHarness.RunInLightAndDark(() => new CargoSettingsPane { Service = service }, vault.Model, host =>
        {
            Assert.True(Shows(host, "PinnedFingerprintText"));
            Assert.True(Shows(host, "SignerFingerprintText"));
            Assert.Equal("Re-pair with Cargo…", host.Find<Button>("PinButton").Content);
            // Swift shows the fingerprints in groups of four.
            Assert.Matches(@"^([0-9A-Fa-f]{4} ){7}[0-9A-Fa-f]{4}$", TextOf(host, "SignerFingerprintText"));
            Snap(host, "cargo-paired");
        }, width: Width);
    });

    [Fact]
    public void PinningShowsTheCandidateAndConfirmSavesIt() => AppTest.Run(() =>
    {
        using var folder = new TempDirectory();
        using var vault = new TestVault(new VaultDocument { CargoPairing = Pairing(pinned: false) });
        var key = RecipientKeyFile();
        var service = Cargo(vault.Model, folder.Path, () => key);
        ViewHarness.RunInLightAndDark(() => new CargoSettingsPane { Service = service }, vault.Model, host =>
        {
            Assert.Equal("Pin Cargo’s key…", host.Find<Button>("PinButton").Content);
            host.Click("PinButton");
            Assert.True(Shows(host, "CandidatePromptText"));
            Assert.Equal("Compare this fingerprint with the one shown in Cargo’s Access screen.", TextOf(host, "CandidatePromptText"));
            Assert.Equal("Matches Cargo", host.Find<Button>("ConfirmPinButton").Content);
            Snap(host, "cargo-candidate");
            host.Click("CancelPinButton");
            Assert.False(Shows(host, "CandidatePromptText"));
        }, width: Width);
        ViewHarness.Run(() => new CargoSettingsPane { Service = service }, vault.Model, host =>
        {
            host.Click("PinButton");
            host.Click("ConfirmPinButton");
            Assert.Equal(new CargoPublicKey(key, CargoPublicKeyRole.Recipient).Fingerprint, vault.Model.Document?.CargoPairing?.CargoFingerprint);
            Assert.True(Shows(host, "PinnedFingerprintText"));
            Assert.False(Shows(host, "CandidatePromptText"));
        }, width: Width);
    });

    [Fact]
    public void LeavingThePaneCancelsAPin() => AppTest.Run(() =>
    {
        using var folder = new TempDirectory();
        using var vault = new TestVault(new VaultDocument { CargoPairing = Pairing(pinned: false) });
        var key = RecipientKeyFile();
        var service = Cargo(vault.Model, folder.Path, () => key);
        ViewHarness.Run(() => new CargoSettingsPane { Service = service }, vault.Model, host =>
        {
            host.Click("PinButton");
            Assert.NotNull(service.Candidate);
        }, width: Width);
        Assert.Null(service.Candidate);
    });

    [Fact]
    public void AMissingCargoKeyShowsTheMessage() => AppTest.Run(() =>
    {
        using var folder = new TempDirectory();
        using var vault = new TestVault(new VaultDocument { CargoPairing = Pairing(pinned: false) });
        var service = Cargo(vault.Model, folder.Path);
        ViewHarness.RunInLightAndDark(() => new CargoSettingsPane { Service = service }, vault.Model, host =>
        {
            host.Click("PinButton");
            Assert.Equal("Couldn’t read Cargo’s public key. Create its pairing key in Access first.", TextOf(host, "CargoMessageText"));
            Snap(host, "cargo-pin-error");
        }, width: Width);
    });

    [Fact]
    public void LockedSaysSo() => AppTest.Run(() =>
    {
        using var folder = new TempDirectory();
        using var vault = new TestVault(locked: true);
        var service = Cargo(vault.Model, folder.Path);
        ViewHarness.RunInLightAndDark(() => new CargoSettingsPane { Service = service }, vault.Model, host =>
        {
            Assert.True(Shows(host, "LockedText"));
            Assert.False(Shows(host, "PinButton"));
            Snap(host, "cargo-locked");
        }, width: Width);
    });

    // MARK: Account actions and status

    // Padding, not a margin on the root: the picture is the root's ActualWidth × ActualHeight, which leaves a
    // root margin out and would cut the last line off.
    private static Border AccountRow(CargoGrantService service, Account account) => new()
    {
        Width = 452,
        Padding = new System.Windows.Thickness(16),
        Child = new StackPanel
        {
            Children =
            {
                new CargoAccountActions { Service = service, Ids = [account.Id] },
                new CargoAccountStatus { Service = service, Account = account, Margin = new System.Windows.Thickness(0, 8, 0, 0) },
            },
        },
    };

    [Fact]
    public void GrantWithoutPairingShowsWhy() => AppTest.Run(() =>
    {
        using var folder = new TempDirectory();
        var account = SteamAccount("Trader", 76561198000000011);
        using var vault = new TestVault(new VaultDocument { Accounts = [account] });
        var service = Cargo(vault.Model, folder.Path);
        ViewHarness.RunInLightAndDark(() => AccountRow(service, account), vault.Model, host =>
        {
            Assert.Equal("Grant to Cargo", host.Find<Button>("GrantButton").Content);
            Assert.Equal("Revoke from Cargo", host.Find<Button>("RevokeButton").Content);
            Assert.False(Shows(host, "GrantStatusText"));
            host.Click("GrantButton");
            Assert.Equal(CargoHandoffError.PairingRequired.Message, TextOf(host, "GrantMessageText"));
            Snap(host, "cargo-account-unpaired");
        });
    });

    [Fact]
    public void AGrantThatExpiresSoonWarnsAndRevokeRecordsIt() => AppTest.Run(() =>
    {
        using var folder = new TempDirectory();
        var grant = new CargoGrant
        {
            GrantID = Guid.NewGuid(),
            GrantedAt = DateTimeOffset.UtcNow.AddDays(-80),
            TokenExpiresAt = DateTimeOffset.UtcNow.AddDays(10),
        };
        var account = SteamAccount("Trader", 76561198000000012, grant);
        using var vault = new TestVault(new VaultDocument { Accounts = [account], CargoPairing = Pairing(pinned: true) });
        var service = Cargo(vault.Model, folder.Path);
        ViewHarness.RunInLightAndDark(() => AccountRow(service, vault.Model.Accounts[0]), vault.Model, host =>
        {
            Assert.Equal("Grant again to Cargo", host.Find<Button>("GrantButton").Content);
            Assert.Equal("Cargo · re-grant soon", TextOf(host, "GrantStatusText"));
            // The grant file is not in the test's handoff folder.
            Assert.Equal("Grant file missing; grant again.", TextOf(host, "GrantMessageText"));
            Snap(host, "cargo-account-granted");
        });
        ViewHarness.RunInLightAndDark(() => AccountRow(service, vault.Model.Accounts[0]), vault.Model, host =>
        {
            if (vault.Model.Accounts[0].CargoGrant?.RevokedAt is null) host.Click("RevokeButton");
            Assert.NotNull(vault.Model.Accounts[0].CargoGrant?.RevokedAt);
            // The parent passes the updated account down (AccountEditor binds Account to its state), as Swift re-renders.
            host.All<CargoAccountStatus>().Single().Account = vault.Model.Accounts[0];
            host.Drain();
            Assert.Equal("Cargo access revoked", TextOf(host, "GrantStatusText"));
            Assert.Equal("Revoked from Cargo; account and history kept.", TextOf(host, "GrantMessageText"));
            Snap(host, "cargo-account-revoked");
        });
    });

    [Fact]
    public void RevokedStatusFollowsTheAccount() => AppTest.Run(() =>
    {
        using var folder = new TempDirectory();
        var grant = new CargoGrant
        {
            GrantID = Guid.NewGuid(),
            GrantedAt = DateTimeOffset.UtcNow.AddDays(-5),
            TokenExpiresAt = DateTimeOffset.UtcNow.AddDays(100),
            RevokedAt = DateTimeOffset.UtcNow.AddDays(-1),
        };
        var granted = SteamAccount("Granted", 76561198000000013, grant with { RevokedAt = null });
        var revoked = SteamAccount("Revoked", 76561198000000014, grant);
        using var vault = new TestVault(new VaultDocument { Accounts = [granted, revoked], CargoPairing = Pairing(pinned: true) });
        var service = Cargo(vault.Model, folder.Path);
        ViewHarness.Run(() => new CargoAccountStatus { Service = service, Account = revoked }, vault.Model, host =>
            Assert.Equal("Cargo access revoked", TextOf(host, "GrantStatusText")));
        ViewHarness.Run(() => new CargoAccountStatus { Service = service, Account = granted }, vault.Model, host =>
            Assert.Equal("Granted to Cargo", TextOf(host, "GrantStatusText")));
    });

    [Fact]
    public void SeveralAccountsUseTheSelectionTitles() => AppTest.Run(() =>
    {
        using var folder = new TempDirectory();
        var first = SteamAccount("First", 76561198000000015);
        var second = SteamAccount("Second", 76561198000000016);
        using var vault = new TestVault(new VaultDocument { Accounts = [first, second] });
        var service = Cargo(vault.Model, folder.Path);
        ViewHarness.Run(() => new CargoAccountActions { Service = service, Ids = [first.Id, second.Id] }, vault.Model, host =>
        {
            Assert.Equal("Grant selected accounts to Cargo", host.Find<Button>("GrantButton").Content);
            Assert.Equal("Revoke selected accounts from Cargo", host.Find<Button>("RevokeButton").Content);
        });
    });

    [Fact]
    public void LockedDisablesTheActions() => AppTest.Run(() =>
    {
        using var folder = new TempDirectory();
        using var vault = new TestVault(locked: true);
        var service = Cargo(vault.Model, folder.Path);
        ViewHarness.Run(() => new CargoAccountActions { Service = service, Ids = [Guid.NewGuid()] }, vault.Model, host =>
        {
            Assert.False(host.Find<Button>("GrantButton").IsEnabled);
            Assert.False(host.Find<Button>("RevokeButton").IsEnabled);
        });
    });

    [Fact]
    public void MenuItemsGrantAndRevoke() => AppTest.Run(() =>
    {
        using var folder = new TempDirectory();
        var account = SteamAccount("Trader", 76561198000000017);
        using var vault = new TestVault(new VaultDocument { Accounts = [account] });
        var service = Cargo(vault.Model, folder.Path);
        ViewHarness.Run(() => new ModelProbeView(), vault.Model, host =>
        {
            var items = CargoAccountActions.MenuItems((VaultView)host.View, service, [account.Id]);
            var menu = new ContextMenu { PlacementTarget = host.View };
            foreach (var item in items) menu.Items.Add(item);
            menu.IsOpen = true;
            host.Drain();
            var grant = Assert.IsType<MenuItem>(items[0]);
            var revoke = Assert.IsType<MenuItem>(items[1]);
            Assert.Equal("CargoGrantMenuItem", grant.Name);
            Assert.Equal("CargoRevokeMenuItem", revoke.Name);
            Assert.Equal("Grant to Cargo", ((TextBlock)grant.Header).Text);
            Assert.Equal("Revoke from Cargo", ((TextBlock)revoke.Header).Text);
            Assert.True(grant.IsEnabled);
            grant.RaiseEvent(new System.Windows.RoutedEventArgs(MenuItem.ClickEvent));
            host.Drain();
            Assert.Equal(CargoHandoffError.PairingRequired.Message, service.Messages.Get(account.Id));
            menu.IsOpen = false;
        });
    });
}
