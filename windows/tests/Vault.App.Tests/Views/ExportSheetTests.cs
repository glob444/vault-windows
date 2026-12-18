using System.IO;
using System.Windows.Controls;
using Vault.App.Tests.Support;
using Vault.App.Views;
using Vault.Core;
using Xunit;
using static Vault.App.Tests.Views.SettingsTestSupport;

namespace Vault.App.Tests.Views;

[Collection(WpfCollection.Name)]
public sealed class ExportSheetTests
{
    private static VaultDocument Document(out Account selected)
    {
        var group = new Group { Name = "Traders", ColorHex = "#5E5CE6" };
        selected = SteamAccount("Trader One", 76561198000000021) with { GroupID = group.Id };
        return new VaultDocument
        {
            Groups = [group],
            Accounts = [selected, SteamAccount("Trader Two", 76561198000000022) with { GroupID = group.Id }, TestVault.Account("Spare")],
        };
    }

    /// <summary>An export sheet that exports into <paramref name="folder"/>, never to a real drive.</summary>
    private static ExportSheet Sheet(TempDirectory folder) => new() { OpenPanel = (_, options) =>
    {
        Assert.True(options.CanChooseDirectories);
        Assert.False(options.CanChooseFiles);
        Assert.Equal("Export here", options.OkLabel);
        return [folder.Path];
    } };

    private static CheckBox FieldBox(ViewHost host, QuickExportField field) =>
        host.All<CheckBox>().Single(box => box.DataContext is KeyedRow<QuickExportField, ExportFieldOption> row && row.Key == field);

    [Fact]
    public void QuickInfoShowsTheFieldsOfTheSelectedAccount() => AppTest.Run(() =>
    {
        using var folder = new TempDirectory();
        using var vault = new TestVault(Document(out var selected));
        vault.Model.SelectedID = selected.Id;
        ViewHarness.RunInLightAndDark(() => Sheet(folder), vault.Model, host =>
        {
            var sheet = (ExportSheet)host.View;
            // With an account selected the sheet starts on it.
            Assert.Equal("selected", sheet.Scope);
            Assert.Equal("Selected: Trader One", ((KeyedRow<string, ExportScopeOption>)host.Find<ComboBox>("ScopePicker").SelectedItem).Value.Title);
            Assert.Equal(["All (3)", "Selected: Trader One", "Traders (2)"],
                sheet.ScopeRows.Select(row => row.Value.Title));
            Assert.True(Shows(host, "QuickFields"));
            Assert.False(Shows(host, "PassphraseField"));
            Assert.True(FieldBox(host, QuickExportField.Login).IsChecked);
            Assert.True(FieldBox(host, QuickExportField.Password).IsChecked);
            Assert.False(FieldBox(host, QuickExportField.SteamID).IsChecked);
            Assert.Equal("Saved", sheet.FieldRows.Single(row => row.Key == QuickExportField.Login).Value.Availability);
            Assert.Equal("Only checked fields in a text file per account. Selected maFiles include the complete saved Steam Guard data.",
                TextOf(host, "QuickNoteText"));
            Assert.True(Shows(host, "CopySelectedButton"));
            host.Click("ChooseButton");
            Assert.True(host.Find<Button>("ExportButton").IsEnabled);
            Snap(host, "export-quick");
        });
    });

    [Fact]
    public void FieldsFollowTheBoxesAndThePresets() => AppTest.Run(() =>
    {
        using var folder = new TempDirectory();
        using var vault = new TestVault(Document(out _));
        ViewHarness.Run(() => Sheet(folder), vault.Model, host =>
        {
            var sheet = (ExportSheet)host.View;
            Assert.Equal("all", sheet.Scope);
            Assert.Equal("Saved for 2 of 3 accounts", sheet.FieldRows.Single(row => row.Key == QuickExportField.SteamID).Value.Availability);
            host.Click(FieldBox(host, QuickExportField.SteamID));
            Assert.Contains(QuickExportField.SteamID, sheet.Fields);
            Assert.True(FieldBox(host, QuickExportField.SteamID).IsChecked);
            host.Click(FieldBox(host, QuickExportField.Password));
            Assert.DoesNotContain(QuickExportField.Password, sheet.Fields);

            host.Click("ClearFieldsButton");
            Assert.Empty(sheet.Fields);
            host.Click("ChooseButton");
            Assert.False(host.Find<Button>("ExportButton").IsEnabled);
            Assert.False(host.Find<Button>("CopySelectedButton").IsEnabled);
            host.Click("AllFieldsButton");
            Assert.Equal(SwiftEnum.AllCases<QuickExportField>().Count, sheet.Fields.Count);

            host.Click("LoginPresetButton");
            Assert.Equal([QuickExportField.Login, QuickExportField.Password, QuickExportField.SteamID], sheet.Fields.Order());
            host.Click("SteamGuardPresetButton");
            Assert.Equal(5, sheet.Fields.Count);
            Assert.Contains(QuickExportField.RevocationCode, sheet.Fields);
            host.Click("SteamDetailsPresetButton");
            Assert.Equal(7, sheet.Fields.Count);
            host.Click("BotSetupPresetButton");
            Assert.Equal(10, sheet.Fields.Count);
            host.Click("MaFilesPresetButton");
            Assert.Equal([QuickExportField.MaFile], sheet.Fields);
            Assert.Equal("Separate maFiles containing each account’s complete saved Steam Guard data.", TextOf(host, "QuickNoteText"));
            Snap(host, "export-quick-mafiles");
        });
    });

    [Fact]
    public void FullFolderExportsAndRevealsTheResult() => AppTest.Run(() =>
    {
        using var folder = new TempDirectory();
        using var vault = new TestVault(Document(out _));
        using var launcher = new RecordingLauncher();
        ViewHarness.RunInLightAndDark(() => Sheet(folder), vault.Model, host =>
        {
            Pick(host, "ModePicker", 1);
            Assert.False(Shows(host, "QuickFields"));
            Assert.False(Shows(host, "CopySelectedButton"));
            Assert.Equal("Complete account details and maFiles in a readable folder. Not encrypted.", TextOf(host, "FormatNoteText"));
            Assert.True(Shows(host, "IncludeAttachmentsToggle"));
            Assert.False(Shows(host, "PassphraseField"));
            host.Click("ChooseButton");
            Snap(host, "export-full");
            host.Click("ExportButton");
            Assert.True(Shows(host, "ResultText"));
            Assert.StartsWith("Saved ", TextOf(host, "ResultText"), StringComparison.Ordinal);
            Assert.False(((ExportSheet)host.View).Failed);
            Snap(host, "export-full-saved");
            WaitFor(() => { lock (launcher.Selected) return launcher.Selected.Count > 0; }, "File Explorer to be asked");
            // Changing the mode clears the result, as in Swift.
            Pick(host, "ModePicker", 0);
            Assert.False(Shows(host, "ResultText"));
        });
        Assert.All(launcher.Selected, path => Assert.StartsWith(folder.Path, path, StringComparison.OrdinalIgnoreCase));
    });

    [Fact]
    public void EncryptedArchiveNeedsTwoMatchingPassphrases() => AppTest.Run(() =>
    {
        using var folder = new TempDirectory();
        using var vault = new TestVault(Document(out _));
        ViewHarness.RunInLightAndDark(() => Sheet(folder), vault.Model, host =>
        {
            Pick(host, "ModePicker", 2);
            Assert.Equal("One .vaultexport file protected by a passphrase.", TextOf(host, "FormatNoteText"));
            Assert.True(Shows(host, "PassphraseField"));
            Assert.True(Shows(host, "RepeatPassphraseField"));
            host.Click("ChooseButton");
            Assert.False(host.Find<Button>("ExportButton").IsEnabled);
            TypeSecret(host, "PassphraseField", "export phrase");
            TypeSecret(host, "RepeatPassphraseField", "export phras");
            Assert.False(host.Find<Button>("ExportButton").IsEnabled);
            Snap(host, "export-encrypted-mismatch");
            TypeSecret(host, "RepeatPassphraseField", "export phrase");
            Assert.True(host.Find<Button>("ExportButton").IsEnabled);
            Snap(host, "export-encrypted");
        });
    });

    [Fact]
    public void EncryptedArchiveIsWrittenWithThePassphrase() => AppTest.Run(() =>
    {
        using var folder = new TempDirectory();
        using var vault = new TestVault(Document(out _));
        using var launcher = new RecordingLauncher();
        ViewHarness.Run(() => Sheet(folder), vault.Model, host =>
        {
            Pick(host, "ModePicker", 2);
            host.Click("ChooseButton");
            TypeSecret(host, "PassphraseField", "export phrase");
            TypeSecret(host, "RepeatPassphraseField", "export phrase");
            host.Click("ExportButton");
            Assert.StartsWith("Saved ", TextOf(host, "ResultText"), StringComparison.Ordinal);
            var archive = Assert.Single(Directory.GetFiles(folder.Path, "*.vaultexport"));
            Assert.Equal(3, ArchiveRestore.Open(File.ReadAllBytes(archive), "export phrase").Document.Accounts.Count);
        });
    });

    [Fact]
    public void WithoutADestinationNothingExports() => AppTest.Run(() =>
    {
        using var folder = new TempDirectory();
        using var vault = new TestVault(Document(out _));
        ViewHarness.Run(() => Sheet(folder), vault.Model, host =>
        {
            if (vault.Model.ExternalVolumes.IsEmpty)
            {
                Assert.Equal("Choose a folder or drive", TextOf(host, "DestinationLabel"));
                Assert.False(host.Find<Button>("ExportButton").IsEnabled);
                Assert.False(Shows(host, "DriveList"));
            }
            host.Click("ChooseButton");
            Assert.Equal(folder.Path, ((ExportSheet)host.View).Destination);
        });
    });

    [Fact]
    public void CopySelectedCopiesTheCheckedFields() => AppTest.Run(() =>
    {
        using var folder = new TempDirectory();
        using var vault = new TestVault(Document(out var selected));
        vault.Model.SelectedID = selected.Id;
        ViewHarness.Run(() => Sheet(folder), vault.Model, host =>
        {
            host.Click("CopySelectedButton");
            Assert.Equal("Copied selected items", TextOf(host, "ResultText"));
            Assert.Contains(selected.Login, vault.Pasteboard.ReadString() ?? "");
        });
    });

    [Fact]
    public void CancelClosesTheSheet() => AppTest.Run(() =>
    {
        using var folder = new TempDirectory();
        using var vault = new TestVault(Document(out _));
        ViewHarness.Run(() => new ModelProbeView(), vault.Model, host =>
        {
            var sheet = ((VaultView)host.View).PresentSheet(Sheet(folder));
            host.Drain();
            var cancel = FindIn<Button>(sheet.Content, "CancelButton");
            Assert.True(cancel.IsCancel);
            Assert.True(FindIn<Button>(sheet.Content, "ExportButton").IsDefault);
            host.Click(cancel);
            WaitFor(() => sheet.IsClosed, "the sheet to close");
        });
    });
}
