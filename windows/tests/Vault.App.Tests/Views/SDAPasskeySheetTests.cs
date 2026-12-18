using System.Windows.Controls;
using Vault.App.Tests.Support;
using Vault.App.Views;
using Vault.Core;
using Xunit;
using static Vault.App.Tests.Views.SettingsTestSupport;

namespace Vault.App.Tests.Views;

[Collection(WpfCollection.Name)]
public sealed class SDAPasskeySheetTests
{
    private const string Passkey = "hunter2";

    [Fact]
    public void AsksForThePasskeyOfTheStore() => AppTest.Run(() =>
    {
        using var folder = new TempDirectory();
        var store = EncryptedSDAStore(folder.File("maFiles"), Passkey);
        using var vault = new TestVault();
        ViewHarness.RunInLightAndDark(() => new SDAPasskeySheet(store), vault.Model, host =>
        {
            Assert.Equal(
                $"Your SDA store is encrypted. Enter the passkey you use in SDA to unlock the 1 maFile in {store.Directory}. The passkey is only used to decrypt them and is not stored.",
                TextOf(host, "ExplanationText"));
            Assert.False(host.Find<Button>("ImportButton").IsEnabled);
            Assert.True(host.Find<Button>("ImportButton").IsDefault);
            Assert.True(host.Find<Button>("CancelButton").IsCancel);
            Assert.False(Shows(host, "ErrorText"));
            Assert.False(Shows(host, "WorkingSpinner"));
            Snap(host, "sda-passkey");
            TypeSecret(host, "PasskeyField", "x");
            Assert.True(host.Find<Button>("ImportButton").IsEnabled);
            TypeSecret(host, "PasskeyField", "");
        });
    });

    [Fact]
    public void AWrongPasskeyIsRefused() => AppTest.Run(() =>
    {
        using var folder = new TempDirectory();
        var store = EncryptedSDAStore(folder.File("maFiles"), Passkey);
        using var vault = new TestVault();
        ViewHarness.RunInLightAndDark(() => new SDAPasskeySheet(store), vault.Model, host =>
        {
            TypeSecret(host, "PasskeyField", "not it");
            host.Click("ImportButton");
            WaitFor(() => Shows(host, "ErrorText"), "the passkey to be refused");
            Assert.Equal("Wrong passkey.", TextOf(host, "ErrorText"));
            Assert.Empty(vault.Model.Accounts);
            Assert.True(host.Find<Button>("ImportButton").IsEnabled);
            Snap(host, "sda-wrong-passkey");
            TypeSecret(host, "PasskeyField", "");
        });
    });

    [Fact]
    public void TheRightPasskeyImportsAndCloses() => AppTest.Run(() =>
    {
        using var folder = new TempDirectory();
        var store = EncryptedSDAStore(folder.File("maFiles"), Passkey);
        using var vault = new TestVault();
        ViewHarness.Run(() => new ModelProbeView(), vault.Model, host =>
        {
            var sheet = ((VaultView)host.View).PresentSheet(new SDAPasskeySheet(store));
            host.Drain();
            TypeSecret(FindIn<PasswordBox>(sheet.Content, "PasskeyField"), Passkey);
            host.Click(FindIn<Button>(sheet.Content, "ImportButton"));
            WaitFor(() => sheet.IsClosed, "the import");
            Assert.Single(vault.Model.Accounts);
            Assert.False(string.IsNullOrEmpty(vault.Model.StatusMessage));
        });
    });

    [Fact]
    public void CancelClosesWithoutImporting() => AppTest.Run(() =>
    {
        using var folder = new TempDirectory();
        var store = EncryptedSDAStore(folder.File("maFiles"), Passkey);
        using var vault = new TestVault();
        ViewHarness.Run(() => new ModelProbeView(), vault.Model, host =>
        {
            var sheet = ((VaultView)host.View).PresentSheet(new SDAPasskeySheet(store));
            host.Drain();
            host.Click(FindIn<Button>(sheet.Content, "CancelButton"));
            WaitFor(() => sheet.IsClosed, "the sheet to close");
            Assert.Empty(vault.Model.Accounts);
        });
    });
}
