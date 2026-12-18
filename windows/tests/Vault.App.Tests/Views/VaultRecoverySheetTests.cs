using System.IO;
using System.Windows.Controls;
using Vault.App.Design;
using Vault.App.Tests.Support;
using Vault.App.Views;
using Vault.Core;
using Xunit;
using static Vault.App.Tests.Views.SettingsTestSupport;

namespace Vault.App.Tests.Views;

[Collection(WpfCollection.Name)]
public sealed class VaultRecoverySheetTests
{
    private const string Phrase = "correct horse battery";

    /// <summary>A sealed .vaultexport with two accounts (a low iteration count keeps the test quick).</summary>
    private static string WriteArchive(TempDirectory folder)
    {
        static ExportedAccount Exported(string name) => new()
        {
            DisplayName = name,
            Login = name.ToLowerInvariant(),
            Password = "pw",
            Archived = false,
            Fields = [],
            Notes = "",
            Attachments = [],
        };
        var bundle = new ExportBundle
        {
            ExportedAt = new DateTimeOffset(2026, 3, 14, 9, 30, 0, TimeSpan.Zero),
            Accounts = [Exported("Main"), Exported("Second")],
        };
        var path = folder.File("Vault 2026-03-14.vaultexport");
        File.WriteAllBytes(path, Exporter.SealArchive(bundle, Phrase, iterations: 1_000));
        return path;
    }

    /// <summary>A key store in memory: never the Credential Manager. Every call hands out a copy, as VaultRecovery erases what it gets.</summary>
    private static VaultRecoveryKeys FakeKeys()
    {
        byte[]? current = null;
        return new VaultRecoveryKeys(
            load: () => current is null ? null : (new SymmetricKey(current), KeyProtection.UserPresence),
            create: () =>
            {
                using var key = SymmetricKey.Generate();
                current = key.ToArray();
                return (new SymmetricKey(current), KeyProtection.UserPresence);
            },
            delete: () => current = null);
    }

    private static TestVault LockedVault(bool authenticates) =>
        new(locked: true, authenticate: _ => Task.FromResult(authenticates), recoveryKeys: FakeKeys(), recoveryPreflight: () => { });

    [Fact]
    public void RestoreReviewsAValidArchiveBeforeAnythingChanges() => AppTest.Run(() =>
    {
        using var folder = new TempDirectory();
        var archive = WriteArchive(folder);
        using var vault = LockedVault(authenticates: false);
        ViewHarness.RunInLightAndDark(() => new VaultRecoverySheet { OpenPanel = (_, options) =>
        {
            Assert.Equal("Restore Vault archive", options.Title);
            Assert.Equal([FileType.VaultArchive], options.Types);
            return [archive];
        } }, vault.Model, host =>
        {
            Assert.True(Shows(host, "RestoreContent"));
            Assert.False(Shows(host, "ResetContent"));
            Assert.Equal("Choose a .vaultexport file", TextOf(host, "ArchiveNameText"));
            Assert.False(host.Find<Button>("ApplyButton").IsEnabled);
            Assert.Equal("Restore archive", host.Find<Button>("ApplyButton").Content);
            Snap(host, "recovery-restore-start");

            host.Click("ChooseButton");
            Assert.Equal("Vault 2026-03-14.vaultexport", TextOf(host, "ArchiveNameText"));
            Assert.False(host.Find<Button>("ReadArchiveButton").IsEnabled);
            TypeSecret(host, "PassphraseField", Phrase);
            host.Click("ReadArchiveButton");
            WaitFor(() => Shows(host, "ArchiveSummaryText"), "the archive to be read");
            Assert.Equal("2 accounts · 0 attachments", TextOf(host, "ArchiveSummaryText"));
            Assert.StartsWith("Exported ", TextOf(host, "ArchiveExportedText"), StringComparison.Ordinal);
            Assert.False(Shows(host, "PassphraseField"));
            Assert.Equal("Type RESTORE to confirm. Windows will then ask you to authenticate.", TextOf(host, "ConfirmationPromptText"));
            Assert.False(host.Find<Button>("ApplyButton").IsEnabled);
            host.Type("ConfirmationField", "restore");
            Assert.False(host.Find<Button>("ApplyButton").IsEnabled);
            host.Type("ConfirmationField", "RESTORE");
            Assert.True(host.Find<Button>("ApplyButton").IsEnabled);
            Snap(host, "recovery-restore-review");

            // Authentication refused: nothing changes, the reason is shown.
            host.Click("ApplyButton");
            WaitFor(() => Shows(host, "ErrorText"), "the recovery to fail");
            Assert.Equal(VaultRecoveryError.AuthenticationRequired.Message, TextOf(host, "ErrorText"));
            Assert.True(Shows(host, "ArchiveSummaryText"));
            Assert.False(vault.Model.Unlocked);
            host.Find<TextBox>("ConfirmationField").Clear();
        });
        Assert.Null(vault.Model.RecoveryArchiveURL);
    });

    [Fact]
    public void AWrongPassphraseShowsTheError() => AppTest.Run(() =>
    {
        using var folder = new TempDirectory();
        var archive = WriteArchive(folder);
        using var vault = LockedVault(authenticates: false);
        // The unlock window hands over the chosen archive; the sheet forgets it when it closes, so once per run.
        ViewHarness.RunInLightAndDark(() =>
        {
            vault.Model.RecoveryArchiveURL = archive;
            return new VaultRecoverySheet();
        }, vault.Model, host =>
        {
            // The archive chosen in the unlock window is already there.
            Assert.Equal("Vault 2026-03-14.vaultexport", TextOf(host, "ArchiveNameText"));
            TypeSecret(host, "PassphraseField", "wrong passphrase");
            host.Click("ReadArchiveButton");
            WaitFor(() => Shows(host, "ErrorText"), "the archive to be refused");
            Assert.False(string.IsNullOrEmpty(TextOf(host, "ErrorText")));
            Assert.False(Shows(host, "ArchiveSummaryText"));
            Assert.False(Shows(host, "ConfirmationField"));
            // The passphrase is not kept after a try.
            Assert.Equal("", host.Find<PasswordBox>("PassphraseField").Password);
            Snap(host, "recovery-wrong-passphrase");
        });
    });

    [Fact]
    public void ResetAsksForTheWordAndCreatesANewVault() => AppTest.Run(() =>
    {
        List<VaultRecovery.Result> results = [];
        using var vault = LockedVault(authenticates: true);
        try
        {
            ViewHarness.RunInLightAndDark(() => new VaultRecoverySheet(initialReset: true), vault.Model, host =>
            {
                var sheet = (VaultRecoverySheet)host.View;
                Assert.True(Shows(host, "ResetContent"));
                Assert.False(Shows(host, "RestoreContent"));
                Assert.Equal("Reset and start new vault", host.Find<Button>("ApplyButton").Content);
                Assert.Equal("Type RESET to confirm. Windows will then ask you to authenticate.", TextOf(host, "ConfirmationPromptText"));
                host.Type("ConfirmationField", "RESE");
                Assert.False(host.Find<Button>("ApplyButton").IsEnabled);
                host.Type("ConfirmationField", "RESET");
                Assert.True(host.Find<Button>("ApplyButton").IsEnabled);
                Snap(host, "recovery-reset");

                host.Click("ApplyButton");
                WaitFor(() => sheet.Result is not null || Shows(host, "ErrorText"), "the reset");
                Assert.False(Shows(host, "ErrorText"), Shows(host, "ErrorText") ? TextOf(host, "ErrorText") : "");
                results.Add(sheet.Result!);
                Assert.Equal("New vault created", TextOf(host, "ResultTitleText"));
                Assert.True(Shows(host, "DoneButton"));
                Assert.True(host.Find<Button>("DoneButton").IsDefault);
                Assert.False(Shows(host, "ApplyButton"));
                Assert.Contains("The old master key was erased. Encrypted files that used it cannot be opened with the new key.",
                    host.All<TextBlock>().Where(block => block.IsVisible).Select(block => block.Text));
                Snap(host, "recovery-reset-done");
                Assert.Equal("New empty vault created. Unlock Vault to continue.", vault.Model.StatusMessage);
            });
        }
        finally
        {
            // The reset parks the old files next to the test's folder, under the temporary folder.
            foreach (var directory in results.SelectMany(result => result.PreservedDirectories))
            {
                if (!directory.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase) || !Directory.Exists(directory)) continue;
                try { Directory.Delete(directory, recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    });

    [Fact]
    public void SwitchingTheActionClearsWhatWasTyped() => AppTest.Run(() =>
    {
        using var vault = LockedVault(authenticates: false);
        ViewHarness.Run(() => new VaultRecoverySheet(initialReset: true), vault.Model, host =>
        {
            host.Type("ConfirmationField", "RESET");
            Pick(host, "ActionPicker", 0);
            Assert.True(Shows(host, "RestoreContent"));
            Assert.Equal("", ((VaultRecoverySheet)host.View).Confirmation);
            Assert.False(Shows(host, "ConfirmationField"));
            Pick(host, "ActionPicker", 1);
            Assert.Equal("", host.Find<TextBox>("ConfirmationField").Text);
        });
    });

    [Fact]
    public void CancelClosesTheSheetAndForgetsTheArchive() => AppTest.Run(() =>
    {
        using var folder = new TempDirectory();
        using var vault = LockedVault(authenticates: false);
        vault.Model.RecoveryArchiveURL = WriteArchive(folder);
        ViewHarness.Run(() => new ModelProbeView(), vault.Model, host =>
        {
            var sheet = ((VaultView)host.View).PresentSheet(new VaultRecoverySheet());
            host.Drain();
            Assert.True(sheet.IsOpen);
            var cancel = FindIn<Button>(sheet.Content, "CancelButton");
            Assert.True(cancel.IsCancel);
            Assert.False(FindIn<Button>(sheet.Content, "ApplyButton").IsDefault);
            host.Click(cancel);
            WaitFor(() => sheet.IsClosed, "the sheet to close");
            Assert.Null(vault.Model.RecoveryArchiveURL);
        });
    });
}
