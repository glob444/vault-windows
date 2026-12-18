using System.Diagnostics;
using System.IO;
using System.Text;
using Vault.App.Platform;
using Vault.App.Tests.Support;
using Vault.Core;

namespace Vault.App.Tests.Model;

/// <summary>Files for the tests of the drop folders and the importer.</summary>
internal static class ModelTestFiles
{
    /// <summary>
    /// Writes a file (UTF-8, no byte-order mark). With <paramref name="settled"/> its date is put five minutes
    /// back, so the scan does not take it for a file that is still being written.
    /// </summary>
    public static string Write(string folder, string name, string text, bool settled = true) =>
        Write(folder, name, new UTF8Encoding(false).GetBytes(text), settled);

    public static string Write(string folder, string name, byte[] data, bool settled = true)
    {
        _ = Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, name);
        File.WriteAllBytes(path, data);
        if (settled) File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-5));
        return path;
    }

    /// <summary>A junction (a folder link any user may create) at <paramref name="link"/> that points to <paramref name="target"/>.</summary>
    public static void CreateJunction(string link, string target)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(link)!,
        };
        // mklink is built into cmd; the two paths are under the temporary folder and hold no character cmd treats specially.
        foreach (var argument in (string[])["/d", "/c", "mklink", "/J", link, target]) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("cmd did not start.");
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        Assert.True(process.WaitForExit(30_000), "mklink did not end.");
        Assert.True(process.ExitCode == 0, "mklink failed: " + output.Result + errors.Result);
        Assert.Equal(PathKind.ReparsePoint, PlatformFiles.GetKind(link));
    }
}

/// <summary>What the drop folders do on Windows beyond the Swift tests (those are in VaultModelTests).</summary>
[Collection(WpfCollection.Name)]
public sealed class AccountFoldersWindowsTests
{
    private static Account Named(string login, string? steamID = null) => new() { DisplayName = "Shown name", Login = login, SteamID = steamID };

    [Theory]
    // The Swift rules.
    [InlineData("alice", "alice")]
    [InlineData("  alice  ", "alice")]
    [InlineData("a/b:c\\d", "a-b-c-d")]
    [InlineData("a\tb\nc\u0085d\u2028e\u200Bf", "a-b-c-d-e-f")]
    [InlineData("...alice", "alice")]
    // Characters Windows refuses in a name.
    [InlineData("a<b>c\"d|e?f*g", "a-b-c-d-e-f-g")]
    // Windows drops dots and spaces at the end by itself; the name must still be the folder's name.
    [InlineData("alice.", "alice")]
    [InlineData("alice . .", "alice")]
    [InlineData("al.ice", "al.ice")]
    // Device names, with or without an extension, in any case.
    [InlineData("CON", "-CON")]
    [InlineData("nul", "-nul")]
    [InlineData("Aux.txt", "-Aux.txt")]
    [InlineData("prn.a.b", "-prn.a.b")]
    [InlineData("COM1", "-COM1")]
    [InlineData("lpt9.maFile", "-lpt9.maFile")]
    [InlineData("com\u00B9", "-com\u00B9")]
    [InlineData("conin$", "-conin$")]
    // Not device names.
    [InlineData("COM10", "COM10")]
    [InlineData("console", "console")]
    [InlineData("null", "null")]
    [InlineData("com", "com")]
    [InlineData("x.con", "x.con")]
    public void FolderNamesAreNamesWindowsKeepsAsTheyAre(string login, string expected)
    {
        var name = VaultModel.FolderName(Named(login));
        Assert.Equal(expected, name);

        // The folder can be made, and Windows gives it exactly this name.
        using var root = new TempDirectory();
        var created = Directory.CreateDirectory(Path.Combine(root.Path, name));
        Assert.Equal(name, Assert.Single(Directory.GetDirectories(root.Path).Select(Path.GetFileName)));
        Assert.Equal(root.Path, created.Parent?.FullName);
    }

    [Fact]
    public void AFolderNameFallsBackToTheSteamIDAndThenToTheAccountsOwnID()
    {
        Assert.Equal("76561198000000001", VaultModel.FolderName(Named("   ", "76561198000000001")));
        var nameless = Named("");
        Assert.Equal("account-" + nameless.Id.UuidString(), VaultModel.FolderName(nameless));
        // Nothing is left of the login once it is cleaned: not the SteamID (Swift picks the candidate first), the fallback.
        var dots = Named(". . .", "76561198000000001");
        Assert.Equal("account-" + dots.Id.UuidString(), VaultModel.FolderName(dots));
    }

    /// <summary>
    /// A program that is still writing a file holds it so that nobody else can read it, and a copied file
    /// can carry an old date. The scan comes back for it; it is not marked as failed for the session.
    /// </summary>
    [Fact]
    public void AFileHeldByItsWriterIsLookedAtAgainAndNotSkippedForTheSession() => AppTest.Run(() =>
    {
        var alice = new Account { DisplayName = "Alice", Login = "alice" };
        using var vault = new TestVault(new VaultDocument { Accounts = [alice] });
        var model = vault.Model;
        var file = ModelTestFiles.Write(model.Folder(alice), "wallet.txt", "ABCDE-12345-FGHIJ");

        using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            model.ScanAccountFolders();
            Assert.True(File.Exists(file));
            Assert.False(model.FailedFolderFiles.Contains(file));
            Assert.Empty(model.Accounts[0].Fields);
            // Looked at again in two seconds.
            Assert.NotNull(model.FolderScanTask);
            Assert.False(model.FolderScanTask.IsCancelled);
        }

        model.StopFolderWatcher();
        Assert.Null(model.FolderScanTask);
        model.ScanAccountFolders();
        Assert.False(File.Exists(file));
        Assert.Equal(["ABCDE-12345-FGHIJ"], model.Accounts[0].Fields.Select(field => field.Value));
        Assert.Equal("alice: stored 1 file, kept 0", model.StatusMessage);
        Assert.Null(model.FolderScanTask);
        Assert.Empty(model.FailedFolderFiles);
    });

    /// <summary>A file that failed earlier is not probed again: the scan must not come back for it every two seconds.</summary>
    [Fact]
    public void AFileThatAlreadyFailedDoesNotKeepTheScanComingBack() => AppTest.Run(() =>
    {
        var alice = new Account { DisplayName = "Alice", Login = "alice" };
        using var vault = new TestVault(new VaultDocument { Accounts = [alice] });
        var model = vault.Model;
        var file = ModelTestFiles.Write(model.Folder(alice), "wallet.txt", "ABCDE-12345-FGHIJ");
        model.FailedFolderFiles = model.FailedFolderFiles.Insert(file);

        using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            model.ScanAccountFolders();
        }
        Assert.Null(model.FolderScanTask);
        Assert.True(File.Exists(file));
    });

    [Fact]
    public void AFreshFileWaitsForTheNextScan() => AppTest.Run(() =>
    {
        var alice = new Account { DisplayName = "Alice", Login = "alice" };
        using var vault = new TestVault(new VaultDocument { Accounts = [alice] });
        var model = vault.Model;
        var file = ModelTestFiles.Write(model.Folder(alice), "wallet.txt", "ABCDE-12345-FGHIJ", settled: false);

        model.ScanAccountFolders();
        Assert.True(File.Exists(file));
        Assert.NotNull(model.FolderScanTask);
        Assert.Empty(model.FailedFolderFiles);
        model.StopFolderWatcher();
    });

    /// <summary>
    /// Hidden files and folders are left alone (a name that starts with a dot, or the hidden flag of Windows),
    /// the files are taken in the Swift order, and a folder that is empty afterwards is removed, but never the
    /// account's own folder.
    /// </summary>
    [Fact]
    public void TheScanSkipsHiddenItemsKeepsTheSwiftOrderAndRemovesEmptiedFolders() => AppTest.Run(() =>
    {
        var alice = new Account { DisplayName = "Alice", Login = "alice" };
        using var vault = new TestVault(new VaultDocument { Accounts = [alice] });
        var model = vault.Model;
        var folder = model.Folder(alice);
        // Swift compares "sub/a.txt" with "sub0.txt": "/" sorts before "0". With "\" it would be the other way round.
        var second = ModelTestFiles.Write(folder, "sub0.txt", "SECOND-22222");
        var first = ModelTestFiles.Write(Path.Combine(folder, "sub"), "a.txt", "FIRST-11111");
        var deep = ModelTestFiles.Write(Path.Combine(folder, "sub", "deeper", "deepest"), "z.txt", "THIRD-33333");
        var dotted = ModelTestFiles.Write(folder, ".dotted.txt", "DOTTED-00000");
        var flagged = ModelTestFiles.Write(folder, "flagged.txt", "FLAGGED-0000");
        File.SetAttributes(flagged, File.GetAttributes(flagged) | FileAttributes.Hidden);
        var hiddenFolder = Path.Combine(folder, "flagged folder");
        var inHidden = ModelTestFiles.Write(hiddenFolder, "inside.txt", "INSIDE-00000");
        File.SetAttributes(hiddenFolder, File.GetAttributes(hiddenFolder) | FileAttributes.Hidden);
        var keptFolder = Path.Combine(folder, "kept");
        var inKept = ModelTestFiles.Write(Path.Combine(keptFolder, "inner"), "c.txt", "FOURTH-44444");
        var stays = ModelTestFiles.Write(keptFolder, ".stays", "x");
        // A hidden folder at the top is nobody's inbox.
        var hiddenInbox = ModelTestFiles.Write(Path.Combine(model.AccountsDirectory, ".hidden inbox"), "wallet.txt", "NOBODY-00000");

        model.ScanAccountFolders();

        Assert.Equal("alice: stored 4 files, kept 0", model.StatusMessage);
        Assert.Equal(["FOURTH-44444", "FIRST-11111", "THIRD-33333", "SECOND-22222"], model.Accounts[0].Fields.Select(field => field.Value));
        foreach (var gone in (string[])[first, second, deep, inKept]) Assert.False(File.Exists(gone), gone);
        foreach (var kept in (string[])[dotted, flagged, inHidden, stays, hiddenInbox]) Assert.True(File.Exists(kept), kept);
        // Emptied folders are removed up to, not including, the account's folder; a folder with a file left stays.
        Assert.False(Directory.Exists(Path.Combine(folder, "sub")));
        Assert.False(Directory.Exists(Path.Combine(keptFolder, "inner")));
        Assert.True(Directory.Exists(keptFolder));
        Assert.True(Directory.Exists(folder));
        Assert.Empty(model.FailedFolderFiles);
        _ = Assert.Single(model.Accounts);
        Assert.Null(model.FolderScanTask);
    });

    /// <summary>On macOS the folder's permissions decide whether a file can be removed; the read-only flag of Windows must not leave a plaintext original behind.</summary>
    [Fact]
    public void AReadOnlyOriginalIsRemovedOnceItIsStored() => AppTest.Run(() =>
    {
        var alice = new Account { DisplayName = "Alice", Login = "alice" };
        using var vault = new TestVault(new VaultDocument { Accounts = [alice] });
        var model = vault.Model;
        var file = ModelTestFiles.Write(model.Folder(alice), "wallet.txt", "ABCDE-12345-FGHIJ");
        File.SetAttributes(file, File.GetAttributes(file) | FileAttributes.ReadOnly);

        model.ScanAccountFolders();

        Assert.False(File.Exists(file));
        Assert.Equal("alice: stored 1 file, kept 0", model.StatusMessage);
        Assert.Equal("ABCDE-12345-FGHIJ", vault.Store.Load(model.Key!).Accounts[0].Fields.First?.Value);
    });

    /// <summary>A link to a folder is not a folder of Vault's: nothing behind it is read, stored or removed.</summary>
    [Fact]
    public void LinksToFoldersAreNeverFollowed() => AppTest.Run(() =>
    {
        using var outside = new TempDirectory();
        var alice = new Account { DisplayName = "Alice", Login = "alice" };
        using var vault = new TestVault(new VaultDocument { Accounts = [alice] });
        var model = vault.Model;
        var target = Path.Combine(outside.Path, "target");
        var theirs = ModelTestFiles.Write(target, "wallet.txt", "THEIRS-00000");
        var folder = model.Folder(alice);
        _ = Directory.CreateDirectory(folder);
        var topLink = Path.Combine(model.AccountsDirectory, "linked");
        var innerLink = Path.Combine(folder, "linked");
        ModelTestFiles.CreateJunction(topLink, target);
        ModelTestFiles.CreateJunction(innerLink, target);
        try
        {
            model.ScanAccountFolders();

            Assert.True(File.Exists(theirs));
            Assert.Equal("THEIRS-00000", File.ReadAllText(theirs));
            _ = Assert.Single(model.Accounts);
            Assert.Empty(model.Accounts[0].Fields);
            Assert.Empty(model.Accounts[0].Attachments);
            Assert.Equal(PathKind.ReparsePoint, PlatformFiles.GetKind(topLink));
            Assert.Equal(PathKind.ReparsePoint, PlatformFiles.GetKind(innerLink));
            // The link inside an account's folder is, as on the Mac, an item that cannot be read: kept, and named
            // once its date has settled. It is never taken for a folder of files.
            Assert.DoesNotContain(model.FailedFolderFiles, path => path.StartsWith(innerLink + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
            Assert.True(model.FailedFolderFiles.Contains(innerLink) || model.FolderScanTask is not null);
        }
        finally
        {
            model.StopFolderWatcher();
            // Not recursive: removes the link, never what it points to.
            Directory.Delete(topLink, recursive: false);
            Directory.Delete(innerLink, recursive: false);
        }
        Assert.True(File.Exists(theirs));
    });

    /// <summary>Windows and the default macOS disk both ignore case in names: a login that changes only in case keeps its folder and its files.</summary>
    [Fact]
    public void ALoginThatChangesOnlyInCaseKeepsItsFiles() => AppTest.Run(() =>
    {
        var alice = new Account { DisplayName = "Alice", Login = "alice" };
        using var vault = new TestVault(new VaultDocument { Accounts = [alice] });
        var model = vault.Model;
        var file = ModelTestFiles.Write(model.Folder(alice), "pending.bin", [1, 2, 3]);
        model.FailedFolderFiles = model.FailedFolderFiles.Insert(file);

        model.MoveFolderAfterLoginChange(alice, alice with { Login = "ALICE" });

        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(file));
        Assert.Equal("Kept alice's files: ALICE's folder already exists.", model.StatusMessage);
        Assert.True(model.FailedFolderFiles.Contains(file));
    });

    [Fact]
    public void TheWatcherStartsOnlyForAnUnlockedVaultWithAnAccountsFolder() => AppTest.Run(() =>
    {
        var alice = new Account { DisplayName = "Alice", Login = "alice" };
        var archived = new Account { DisplayName = "Old", Login = "old", Archived = true };
        using var vault = new TestVault(new VaultDocument { Accounts = [alice, archived] });
        var model = vault.Model;

        // No accounts folder yet: nothing to watch, and none is created.
        model.StartFolderWatcher();
        Assert.Null(model.FolderWatcher);
        Assert.Null(model.FolderScanTask);
        Assert.False(Directory.Exists(model.AccountsDirectory));

        _ = Directory.CreateDirectory(model.AccountsDirectory);
        model.StartFolderWatcher();
        var watcher = model.FolderWatcher;
        Assert.NotNull(watcher);
        Assert.NotNull(model.FolderScanTask);
        // Every active account gets a folder once the root exists.
        Assert.True(Directory.Exists(model.Folder(alice)));
        Assert.False(Directory.Exists(model.Folder(archived)));

        // A second start keeps the watcher that is running.
        model.StartFolderWatcher();
        Assert.Same(watcher, model.FolderWatcher);

        model.StopFolderWatcher();
        Assert.Null(model.FolderWatcher);
        Assert.Null(model.FolderScanTask);

        // A locked vault watches nothing.
        model.Lock();
        model.StartFolderWatcher();
        Assert.Null(model.FolderWatcher);
        Assert.Null(model.FolderScanTask);
    });

    /// <summary>Records what File Explorer is asked to show, instead of showing it.</summary>
    private sealed class RecordingLauncher : IShellLauncher, IDisposable
    {
        private readonly IShellLauncher previous = Shell.Launcher;
        private readonly List<string> opened = [];

        public RecordingLauncher() => Shell.Launcher = this;

        public IReadOnlyList<string> Opened
        {
            get { lock (opened) return [.. opened]; }
        }

        public bool Open(string target)
        {
            lock (opened) opened.Add(target);
            return true;
        }

        public bool Select(string path) => false;

        public void Dispose() => Shell.Launcher = previous;
    }

    [Fact]
    public void OpeningAFolderCreatesItStartsTheWatcherAndShowsItInFileExplorer() => AppTest.Run(() =>
    {
        var alice = new Account { DisplayName = "Alice", Login = "alice" };
        var bob = new Account { DisplayName = "Bob", Login = "bob" };
        var archived = new Account { DisplayName = "Old", Login = "old", Archived = true };
        using var vault = new TestVault(new VaultDocument { Accounts = [alice, bob, archived] });
        var model = vault.Model;
        using var launcher = new RecordingLauncher();
        static string Shown(string folder) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar;

        model.OpenFolder(alice);
        Assert.True(Directory.Exists(model.Folder(alice)));
        Assert.NotNull(model.FolderWatcher);
        StaTest.PumpUntil(() => launcher.Opened.Count == 1, TimeSpan.FromSeconds(20), "File Explorer to be asked for the account's folder");
        Assert.Equal(Shown(model.Folder(alice)), launcher.Opened[0], ignoreCase: true);
        // The watcher made the folders of the other active accounts.
        Assert.True(Directory.Exists(model.Folder(bob)));
        Assert.False(Directory.Exists(model.Folder(archived)));
        Assert.Null(model.ErrorMessage);

        model.StopFolderWatcher();
        model.OpenAccountsFolder();
        Assert.NotNull(model.FolderWatcher);
        StaTest.PumpUntil(() => launcher.Opened.Count == 2, TimeSpan.FromSeconds(20), "File Explorer to be asked for the accounts folder");
        Assert.Equal(Shown(model.AccountsDirectory), launcher.Opened[1], ignoreCase: true);
        Assert.Null(model.ErrorMessage);
        model.StopFolderWatcher();

        // A file where the folder should be: the error is shown, nothing is opened, and the file is not replaced.
        var carol = new Account { DisplayName = "Carol", Login = "carol" };
        File.WriteAllBytes(model.Folder(carol), [1, 2, 3]);
        model.OpenFolder(carol);
        AppTest.Drain();
        Assert.StartsWith($"Could not create {model.Folder(carol)}: ", model.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(model.Folder(carol)));
        Assert.Null(model.FolderWatcher);
        Assert.Equal(2, launcher.Opened.Count);
    });

    [Fact]
    public void AFileDroppedIntoAnAccountsFolderIsStoredAndItsOriginalRemoved() => AppTest.Run(() =>
    {
        var alice = new Account { DisplayName = "Alice", Login = "alice" };
        using var vault = new TestVault(new VaultDocument { Accounts = [alice] });
        var model = vault.Model;
        _ = Directory.CreateDirectory(model.AccountsDirectory);
        model.StartFolderWatcher();
        Assert.NotNull(model.FolderWatcher);
        // The scan for what was dropped while Vault was locked has run; from here on only the watcher starts one.
        var first = model.FolderScanTask;
        Assert.NotNull(first);
        StaTest.PumpUntil(() => first.IsCompleted, TimeSpan.FromSeconds(20), "the first scan of the accounts folder");

        var file = ModelTestFiles.Write(model.Folder(alice), "wallet.txt", "ABCDE-12345-FGHIJ");

        StaTest.PumpUntil(() => !File.Exists(file), TimeSpan.FromSeconds(30), "the dropped file to be stored");
        Assert.Equal(["ABCDE-12345-FGHIJ"], model.Accounts[0].Fields.Select(field => field.Value));
        Assert.Equal("ABCDE-12345-FGHIJ", vault.Store.Load(model.Key!).Accounts[0].Fields.First?.Value);
        Assert.True(Directory.Exists(model.Folder(alice)));

        model.StopFolderWatcher();
        Assert.Null(model.FolderWatcher);
    });

    /// <summary>A folder with files and no account becomes an account named after the folder, as on the Mac; a folder Windows shows with another case is the same account.</summary>
    [Fact]
    public void AFolderMatchesItsAccountWhateverTheCaseOfItsName() => AppTest.Run(() =>
    {
        var alice = new Account { DisplayName = "Alice", Login = "alice" };
        using var vault = new TestVault(new VaultDocument { Accounts = [alice] });
        var model = vault.Model;
        var file = ModelTestFiles.Write(Path.Combine(model.AccountsDirectory, "ALICE"), "wallet.txt", "ABCDE-12345-FGHIJ");

        model.ScanAccountFolders();

        Assert.False(File.Exists(file));
        var only = Assert.Single(model.Accounts);
        Assert.Equal(alice.Id, only.Id);
        Assert.Equal(["ABCDE-12345-FGHIJ"], only.Fields.Select(field => field.Value));
    });
}
