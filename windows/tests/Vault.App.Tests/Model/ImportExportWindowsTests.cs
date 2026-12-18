using System.IO;
using System.Text;
using Vault.App.Tests.Support;
using Vault.Core;

namespace Vault.App.Tests.Model;

/// <summary>Import and export on Windows beyond the Swift tests (those are in VaultModelTests and HistoryTests).</summary>
[Collection(WpfCollection.Name)]
public sealed class ImportExportWindowsTests
{
    private static VaultRecoveryKeys UnusedRecoveryKeys() => new(
        load: () => throw new InvalidOperationException("The test must not load a key."),
        create: () => throw new InvalidOperationException("The test must not create a key."),
        delete: () => throw new InvalidOperationException("The test must not delete a key."));

    /// <summary>
    /// A chosen folder is walked to the bottom. Hidden files (a dot in front, or the hidden flag of Windows)
    /// and everything in hidden folders are left out; a picture in a folder with exactly one account becomes
    /// that account's attachment; the files stay where they are.
    /// </summary>
    [Fact]
    public void AChosenFolderIsWalkedWithoutItsHiddenItems() => AppTest.Run(() =>
    {
        using var files = new TempDirectory();
        using var vault = new TestVault();
        var model = vault.Model;
        var one = Path.Combine(files.Path, "one");
        var two = Path.Combine(files.Path, "two", "deeper");
        var alice = ModelTestFiles.Write(one, "alice.txt", "Login: alice\nPassword: alice-pw");
        var picture = ModelTestFiles.Write(one, "photo.PNG", [0x89, 0x50, 0x4E, 0x47, 1, 2]);
        var bob = ModelTestFiles.Write(two, "bob.txt", "Login: bob\nPassword: bob-pw");
        var dotted = ModelTestFiles.Write(one, ".ghost.txt", "Login: ghost\nPassword: x");
        var flagged = ModelTestFiles.Write(two, "phantom.txt", "Login: phantom\nPassword: x");
        File.SetAttributes(flagged, File.GetAttributes(flagged) | FileAttributes.Hidden);
        var hiddenFolder = Path.Combine(files.Path, "three");
        var inHidden = ModelTestFiles.Write(hiddenFolder, "spectre.txt", "Login: spectre\nPassword: x");
        File.SetAttributes(hiddenFolder, File.GetAttributes(hiddenFolder) | FileAttributes.Hidden);

        var summary = model.ImportFiles([files.Path, Path.Combine(files.Path, "absent.maFile")]);

        Assert.Equal(2, summary.Imported);
        Assert.Equal(["absent.maFile"], summary.Failed);
        // Folders in the order they were met; a folder's own files before the folders in it.
        Assert.Equal(["alice", "bob"], model.Accounts.Select(account => account.Login));
        Assert.Equal(["alice-pw", "bob-pw"], model.Accounts.Select(account => account.Password));
        var attachment = Assert.Single(model.Accounts[0].Attachments);
        Assert.Equal(("photo.PNG", "photo", 6L), (attachment.Filename, attachment.Label, attachment.ByteCount));
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2 }, vault.Store.LoadAttachment(attachment.Id, model.Key!));
        Assert.Empty(model.Accounts[1].Attachments);
        // An import reads; it never removes or changes what it was given.
        foreach (var kept in (string[])[alice, picture, bob, dotted, flagged, inHidden]) Assert.True(File.Exists(kept), kept);
        Assert.Equal(["alice", "bob"], vault.Store.Load(model.Key!).Accounts.Select(account => account.Login));
        _ = model.FlushAllHistory();
    });

    /// <summary>A file chosen by itself is read even when its name starts with a dot only if it is not hidden by name, as in Swift.</summary>
    [Fact]
    public void AChosenFileWithADotInFrontIsLeftOut() => AppTest.Run(() =>
    {
        using var files = new TempDirectory();
        using var vault = new TestVault();
        var dotted = ModelTestFiles.Write(files.Path, ".ghost.txt", "Login: ghost\nPassword: x");

        var summary = vault.Model.ImportFiles([dotted]);

        Assert.Equal(new ImportSummary(), summary);
        Assert.Empty(vault.Model.Accounts);
    });

    /// <summary>Notepad and PowerShell write UTF-16 and byte-order marks; the importer reads them (Vault.Core), and the model adds nothing of its own.</summary>
    [Fact]
    public void FilesWrittenByWindowsProgramsAreImported() => AppTest.Run(() =>
    {
        using var files = new TempDirectory();
        using var vault = new TestVault();
        var utf16 = ModelTestFiles.Write(files.Path, "carol.txt",
            [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes("Login: carol\r\nPassword: carol-pw\r\n")]);
        var marked = ModelTestFiles.Write(files.Path, "dave.txt",
            [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes("Login: dave\r\nPassword: dave-pw\r\n")]);

        var summary = vault.Model.ImportFiles([utf16, marked]);

        Assert.Equal(2, summary.Imported);
        Assert.Empty(summary.Failed);
        Assert.Equal(new HashSet<(string, string)> { ("carol", "carol-pw"), ("dave", "dave-pw") },
            vault.Model.Accounts.Select(account => (account.Login, account.Password)).ToHashSet());
        _ = vault.Model.FlushAllHistory();
    });

    /// <summary>A file another program has open for writing can still be read; one it holds for itself alone is reported, not skipped silently.</summary>
    [Fact]
    public void AFileInUseIsReadWhenItsOwnerAllowsIt() => AppTest.Run(() =>
    {
        using var files = new TempDirectory();
        using var vault = new TestVault();
        var model = vault.Model;
        var shared = ModelTestFiles.Write(files.Path, "alice.txt", "Login: alice\nPassword: alice-pw");
        var held = ModelTestFiles.Write(files.Path, "bob.txt", "Login: bob\nPassword: bob-pw");

        ImportSummary summary;
        using (new FileStream(shared, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        using (new FileStream(held, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            summary = model.ImportFiles([shared, held]);
        }

        Assert.Equal(1, summary.Imported);
        Assert.Equal(["bob.txt"], summary.Failed);
        Assert.Equal("Imported 1, failed: bob.txt", summary.Text);
        Assert.Equal(["alice"], model.Accounts.Select(account => account.Login));
        _ = model.FlushAllHistory();
    });

    [Fact]
    public void DroppedFilesAreImportedOnceTheDropHasReturned() => AppTest.Run(() =>
    {
        using var files = new TempDirectory();
        using var vault = new TestVault();
        var model = vault.Model;
        var alice = ModelTestFiles.Write(files.Path, "alice.txt", "Login: alice\nPassword: alice-pw");

        // Nothing in the drop is a file.
        Assert.False(model.ImportDropped([]));

        Assert.True(model.ImportDropped([alice]));
        // Swift starts a Task: the drop returns before anything is read.
        Assert.Empty(model.Accounts);
        AppTest.Drain();
        Assert.Equal(["alice"], model.Accounts.Select(account => account.Login));
        Assert.Equal("Imported 1", model.StatusMessage);
        Assert.True(File.Exists(alice));

        model.Lock();
        Assert.True(model.ImportDropped([alice]));
        AppTest.Drain();
        Assert.Equal("Unlock Vault before importing", model.StatusMessage);
    });

    [Fact]
    public void ADroppedArchiveGoesToRecoveryAndIsNeverImportedAsAccounts() => AppTest.Run(() =>
    {
        using var files = new TempDirectory();
        var archive = ModelTestFiles.Write(files.Path, "Backup.VaultExport", "Login: alice\nPassword: alice-pw");
        var sheet = ModelTestFiles.Write(files.Path, "bob.txt", "Login: bob\nPassword: bob-pw");

        // The test app without recovery keys (Swift: recoveryAvailable is false).
        using (var vault = new TestVault())
        {
            Assert.True(vault.Model.ImportDropped([archive]));
            AppTest.Drain();
            Assert.Equal("Archive recovery is available in the production Vault app.", vault.Model.ErrorMessage);
            Assert.False(vault.Model.ShowingRecovery);
            Assert.Empty(vault.Model.Accounts);
        }

        using (var vault = new TestVault(recoveryKeys: UnusedRecoveryKeys()))
        {
            var model = vault.Model;
            Assert.True(model.ImportDropped([sheet, archive]));
            AppTest.Drain();
            Assert.Equal("Choose one .vaultexport archive by itself to restore Vault.", model.ErrorMessage);
            Assert.False(model.ShowingRecovery);
            Assert.Empty(model.Accounts);

            Assert.True(model.ImportDropped([archive]));
            AppTest.Drain();
            Assert.True(model.ShowingRecovery);
            Assert.Equal(archive, model.RecoveryArchiveURL);
            Assert.Empty(model.Accounts);
        }
    });

    [Fact]
    public void MaFileDataOfTheSdaImporterIsAddedOncePerLogin() => AppTest.Run(() =>
    {
        using var vault = new TestVault(new VaultDocument { Accounts = [new Account { DisplayName = "Old", Login = " Alice " }] });
        var model = vault.Model;
        byte[] MaFile(string login) => Encoding.UTF8.GetBytes(
            $$"""{"account_name":"{{login}}","shared_secret":"AQEBAQEBAQEBAQEBAQEBAQEBAQE=","identity_secret":"AgICAgICAgICAgICAgICAgICAgI=","steamid":76561198000000001}""");

        var summary = model.ImportMaFileData(
            [("alice.maFile", MaFile("alice")), ("bob.maFile", MaFile("bob")), ("broken.maFile", "not json"u8.ToArray())],
            new ImportSummary { Failed = ["earlier.maFile"] });

        Assert.Equal((1, 0, 1), (summary.Imported, summary.Updated, summary.Skipped));
        Assert.Equal(["earlier.maFile", "broken.maFile"], summary.Failed);
        Assert.Equal([" Alice ", "bob"], model.Accounts.Select(account => account.Login));
        var bob = model.Accounts[1];
        Assert.Equal("76561198000000001", bob.SteamID);
        Assert.Equal("AQEBAQEBAQEBAQEBAQEBAQEBAQE=", bob.GuardSecrets?.SharedSecret);
        Assert.NotNull(model.SelectedID);
        Assert.Equal(["Account imported"], model.History?.Entries.Select(entry => entry.Summary));
        Assert.Equal([" Alice ", "bob"], vault.Store.Load(model.Key!).Accounts.Select(account => account.Login));
    });

    /// <summary>An SDA folder: every entry that opens is imported, the others are named; a wrong passkey opens none and leaves the vault as it was.</summary>
    [Fact]
    public void AnSdaStoreIsImportedEntryByEntry() => AppTest.Run(() =>
    {
        using var files = new TempDirectory();
        using var vault = new TestVault();
        var model = vault.Model;
        static byte[] MaFile(string login) => Encoding.UTF8.GetBytes(
            $$"""{"account_name":"{{login}}","shared_secret":"AQEBAQEBAQEBAQEBAQEBAQEBAQE=","identity_secret":"AgICAgICAgICAgICAgICAgICAgI="}""");

        var plain = Path.Combine(files.Path, "plain");
        _ = ModelTestFiles.Write(plain, "alice.maFile", MaFile("alice"));
        _ = ModelTestFiles.Write(plain, "manifest.json", VaultJson.Encode(new SDAManifest(false,
            [new SDAManifest.Entry("alice.maFile"), new SDAManifest.Entry("absent.maFile")])));
        var summary = model.ImportSDAStore(new SDAStore(plain), passkey: null);
        Assert.Equal((1, 0), (summary.Imported, summary.Skipped));
        Assert.Equal(["absent.maFile"], summary.Failed);
        Assert.Equal(["alice"], model.Accounts.Select(account => account.Login));

        byte[] salt = [1, 2, 3, 4, 5, 6, 7, 8];
        var iv = new byte[16];
        var sealedFolder = Path.Combine(files.Path, "sealed");
        _ = ModelTestFiles.Write(sealedFolder, "bob.maFile",
            Encoding.UTF8.GetBytes(Convert.ToBase64String(SDACrypto.Encrypt(MaFile("bob"), "passkey", salt, iv))));
        _ = ModelTestFiles.Write(sealedFolder, "manifest.json", VaultJson.Encode(new SDAManifest(true,
            [new SDAManifest.Entry("bob.maFile", encryptionIV: Convert.ToBase64String(iv), encryptionSalt: Convert.ToBase64String(salt))])));
        var store = new SDAStore(sealedFolder);
        Assert.True(store.IsEncrypted);
        var before = File.ReadAllBytes(vault.Store.DocumentURL);

        var wrong = model.ImportSDAStore(store, "not the passkey");
        Assert.Equal(0, wrong.Imported);
        Assert.Equal(["bob.maFile"], wrong.Failed);
        Assert.Equal(before, File.ReadAllBytes(vault.Store.DocumentURL));
        Assert.Equal(["alice"], model.Accounts.Select(account => account.Login));

        var right = model.ImportSDAStore(store, "passkey");
        Assert.Equal(1, right.Imported);
        Assert.Empty(right.Failed);
        Assert.Equal(["alice", "bob"], vault.Store.Load(model.Key!).Accounts.Select(account => account.Login));
        // The two folders are as they were: an import only reads.
        Assert.True(File.Exists(Path.Combine(plain, "alice.maFile")));
        Assert.True(File.Exists(Path.Combine(sealedFolder, "bob.maFile")));
    });

    /// <summary>
    /// A drop on a vault that already holds groups and accounts: the new account joins the group with engine
    /// access (Swift: <c>runners</c>), the accounts that were there are untouched, and the vault is on disk.
    /// </summary>
    [Fact]
    public void ADropOnAFilledVaultAddsTheAccountToTheRunners() => AppTest.Run(() =>
    {
        using var files = new TempDirectory();
        var trading = Guid.NewGuid();
        var runners = Guid.NewGuid();
        var held = new Account { DisplayName = "Alpha Trader", Login = "alpha_trader", Password = "fixture-password", GroupID = trading, GuardSecrets = TestVault.GuardSecrets() };
        var archived = new Account { DisplayName = "India Old", Login = "india_old", Password = "fixture-password", GroupID = trading, Archived = true };
        using var vault = new TestVault(new VaultDocument
        {
            Groups =
            [
                new Group { Id = trading, Name = "Trading", ColorHex = "#5E5CE6" },
                new Group { Id = runners, Name = "Runners", ColorHex = "#1F3A5F", GrantsEngineAccess = true },
            ],
            Accounts = [held, archived],
        });
        var model = vault.Model;
        var file = ModelTestFiles.Write(files.Path, "accounts.txt", "Login: yankee_login\nPassword: yankee-pass", settled: false);

        Assert.True(model.ImportDropped([file]));
        AppTest.Drain();

        Assert.Equal("Imported 1", model.StatusMessage);
        Assert.Null(model.ErrorMessage);
        Assert.Equal(["alpha_trader", "india_old", "yankee_login"], model.Accounts.Select(account => account.Login));
        var added = model.Accounts[2];
        Assert.Equal(runners, added.GroupID);
        Assert.Equal("yankee-pass", added.Password);
        Assert.Equal(held, model.Accounts[0]);
        Assert.Equal(archived, model.Accounts[1]);
        Assert.Equal(model.Accounts.Select(account => (account.Id, account.Login, account.Password, account.GroupID)),
            vault.Store.Load(model.Key!).Accounts.Select(account => (account.Id, account.Login, account.Password, account.GroupID)));
    });

    [Fact]
    public void AnExportNeedsAnUnlockedVaultAndNamesTheDriveItWentTo() => AppTest.Run(() =>
    {
        using var destination = new TempDirectory();
        var alice = new Account { DisplayName = "Alice", Login = "alice", Password = "alice-pw" };
        using var vault = new TestVault(new VaultDocument { Accounts = [alice] });
        var model = vault.Model;

        var (url, error) = model.Export([alice], destination.Path, new ExportFormat.ReadableFolder(), includeAttachments: false);

        Assert.Null(error);
        Assert.NotNull(url);
        Assert.True(Directory.Exists(url) || File.Exists(url));
        Assert.StartsWith(destination.Path + Path.DirectorySeparatorChar, url, StringComparison.OrdinalIgnoreCase);
        Assert.Equal($"Exported 1 to {model.VolumeName(destination.Path)}", model.StatusMessage);

        // An exporter error comes back; it is not thrown and not put in the status line.
        model.StatusMessage = "unchanged";
        var (noUrl, refused) = model.Export([alice], destination.Path, new ExportFormat.EncryptedArchive(""), includeAttachments: false);
        Assert.Null(noUrl);
        Assert.Equal(ExportError.EmptyPassphrase, refused);
        Assert.Equal("unchanged", model.StatusMessage);

        model.Lock();
        var (lockedUrl, lockedError) = model.Export([alice], destination.Path, new ExportFormat.ReadableFolder(), includeAttachments: false);
        Assert.Null(lockedUrl);
        Assert.Equal(ExportError.NothingToExport, lockedError);
    });

    [Fact]
    public void AVolumeIsNamedByItsLabelItsRootOrItsLastName() => AppTest.Run(() =>
    {
        using var folder = new TempDirectory();
        using var vault = new TestVault();
        var model = vault.Model;

        // A folder is named after the drive it is on: the label, or the root when the drive has none.
        var root = Path.GetPathRoot(folder.Path)!;
        var label = new DriveInfo(root).VolumeLabel;
        Assert.Equal(label.Length != 0 ? label : root, model.VolumeName(folder.Path));
        Assert.Equal(model.VolumeName(root), model.VolumeName(Path.Combine(folder.Path, "not there", "x.txt")));

        // A network share has no label to ask for: its last name (no request is sent anywhere for this).
        Assert.Equal("export", model.VolumeName(@"\\vault-test.invalid\share\export"));
        Assert.Equal("export", model.VolumeName(@"\\vault-test.invalid\share\export\"));

        // A drive letter nothing is mounted on.
        var used = DriveInfo.GetDrives().Select(drive => char.ToUpperInvariant(drive.Name[0])).ToHashSet();
        var free = Enumerable.Range('D', 'Z' - 'D' + 1).Select(letter => (char)letter).FirstOrDefault(letter => !used.Contains(letter));
        if (free != default)
        {
            Assert.Equal("stick", model.VolumeName($@"{free}:\stick"));
            Assert.Equal($@"{free}:\", model.VolumeName($@"{free}:\"));
        }
    });

    /// <summary>Whatever is plugged into the PC that runs the tests: only removable drives that hold a medium are offered, by their root folder.</summary>
    [Fact]
    public void ExternalVolumesAreRootsOfRemovableDrivesThatAreReady() => AppTest.Run(() =>
    {
        using var vault = new TestVault();
        var volumes = vault.Model.ExternalVolumes;

        foreach (var volume in volumes)
        {
            Assert.Equal(Path.GetPathRoot(volume), volume);
            Assert.Equal(DriveKind.Removable, PlatformSystem.GetDriveKind(volume));
            Assert.True(new DriveInfo(volume).IsReady);
            Assert.NotEqual("", vault.Model.VolumeName(volume));
        }
        Assert.Equal(volumes.Count, volumes.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        // The disk Windows itself is on is never offered as a flash drive, unless Windows really runs from one.
        var system = Path.GetPathRoot(Environment.SystemDirectory)!;
        if (PlatformSystem.GetDriveKind(system) != DriveKind.Removable)
            Assert.DoesNotContain(volumes, volume => string.Equals(volume, system, StringComparison.OrdinalIgnoreCase));
    });
}
