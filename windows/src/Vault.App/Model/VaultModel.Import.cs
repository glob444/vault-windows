using System.IO;
using System.Windows;
using Vault.App.Design;
using Vault.Core;

namespace Vault.App;

// Port of Sources/VaultApp/VaultModel.swift, "MARK: Import" and "MARK: Import from SDA".
public sealed partial class VaultModel
{
    private SDAStore? pendingSDAStore;

    /// <summary>
    /// Windows addition: when <see cref="SdaStoreDetected"/> last looked, and what it found. Swift asks for one
    /// fixed file; here the answer costs several folder listings (see <c>SDAStore.DefaultDirectory</c>), and
    /// the menus ask every time they are drawn.
    /// </summary>
    private (long Tick, bool Found)? sdaStoreProbe;

    /// <summary>
    /// The window a panel opened by the model belongs to: the main window while it is on screen. Swift's
    /// <c>runModal()</c> blocks the whole app and needs no window.
    /// </summary>
    private Window? PanelOwner() => Windows.Find(WindowID.Main) is { IsVisible: true } main ? main : null;

    /// <summary>Whether <paramref name="error"/> is a failed file or folder operation (the errors of <c>try?</c> around Foundation's file calls).</summary>
    private static bool IsFileError(Exception error) =>
        error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
            or System.Security.SecurityException or PlatformException;

    /// <summary><c>try? Data(contentsOf: url)</c>. A file that another program has open is still read.</summary>
    private static byte[]? TryReadFile(string url)
    {
        try { return VaultStore.ReadFile(url); }
        catch (Exception error) when (IsFileError(error)) { return null; }
    }

    /// <summary>
    /// <c>.skipsHiddenFiles</c>: a name that starts with a dot, and what the file system marks as hidden
    /// (Foundation looks at the hidden flag too).
    /// </summary>
    private static bool IsHiddenItem(FileSystemInfo item) =>
        item.Name.StartsWith('.') || (item.Attributes & FileAttributes.Hidden) != 0;

    /// <summary>
    /// <c>FileManager.enumerator(at:options: [.skipsHiddenFiles])</c>, files only: every file under
    /// <paramref name="directory"/>, deep, without hidden files and without the content of hidden folders.
    /// A folder comes before its content, as in Foundation; within a folder the order is by name (Foundation
    /// promises no order). A link to a folder (symbolic link or junction) is not followed and is returned
    /// like a file, as in Foundation, where it is not a directory. A folder that cannot be listed is skipped.
    /// </summary>
    private static List<string> FilesBelow(string directory)
    {
        var files = new List<string>();
        Walk(new DirectoryInfo(directory));
        return files;

        void Walk(DirectoryInfo folder)
        {
            FileSystemInfo[] items;
            try { items = folder.GetFileSystemInfos(); }
            catch (Exception error) when (IsFileError(error)) { return; }
            Array.Sort(items, (a, b) => string.CompareOrdinal(a.Name, b.Name));
            foreach (var item in items)
            {
                try
                {
                    if (IsHiddenItem(item)) continue;
                    if (item is DirectoryInfo child && child.LinkTarget is null) Walk(child);
                    else files.Add(item.FullName);
                }
                catch (Exception error) when (IsFileError(error))
                {
                    // The item went away while the folder was being read.
                }
            }
        }
    }

    /// <summary>
    /// Files or folders in any format Vault understands (maFiles, seller text
    /// sheets, combine/auth lines). Folders are walked; images and lone keys in an
    /// account's folder are attached to it.
    /// </summary>
    public void ImportFiles()
    {
        Windows.Activate();
        var urls = FileDialogs.Open(PanelOwner(), new OpenFileOptions
        {
            Title = "Import",
            Message = "Choose account files or folders. maFiles, seller text files and Steam Combine/Auth lines are understood.",
            CanChooseFiles = true,
            CanChooseDirectories = true,
            AllowsMultipleSelection = true,
            OkLabel = "Import",
        });
        if (urls.Count == 0) return;
        if (RouteRecoveryArchive(urls)) return;
        StatusMessage = ImportFiles(urls).Text;
    }

    /// <summary>
    /// Files dragged onto the window or the system tray popover. <paramref name="paths"/> are the dropped
    /// files and folders (WPF's <c>DataFormats.FileDrop</c>; Swift receives NSItemProviders and loads
    /// their URLs asynchronously). Returns false when nothing in the drop is a file.
    /// </summary>
    public bool ImportDropped(IReadOnlyList<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Count == 0) return false;
        string[] urls = [.. paths];
        _ = VaultTask.Run(() =>
        {
            if (RouteRecoveryArchive(urls)) return Task.CompletedTask;
            if (!Unlocked)
            {
                StatusMessage = "Unlock Vault before importing";
                return Task.CompletedTask;
            }
            StatusMessage = ImportFiles(urls).Text;
            return Task.CompletedTask;
        });
        return true;
    }

    private bool RouteRecoveryArchive(IReadOnlyList<string> urls)
    {
        if (!urls.Any(url => ModelText.Lowercased(Exporter.SplitPathExtension(LastPathComponent(url)).Extension) == "vaultexport")) return false;
        if (!RecoveryAvailable)
        {
            ErrorMessage = "Archive recovery is available in the production Vault app.";
            return true;
        }
        if (urls.Count != 1)
        {
            ErrorMessage = "Choose one .vaultexport archive by itself to restore Vault.";
            return true;
        }
        BeginRecovery(archiveURL: urls[0]);
        return true;
    }

    /// <summary>Kept for callers that only have maFiles; same engine.</summary>
    public void ImportMaFiles() => ImportFiles();

    public ImportSummary ImportMaFiles(IReadOnlyList<string> urls) => ImportFiles(urls);

    /// <summary>One folder's worth of parsed files, before folder-level attachment.</summary>
    private sealed class FolderScan
    {
        public List<ImportedAccount> Accounts { get; } = [];
        public List<(string Label, string Value)> LoneValues { get; } = [];
        public List<(string Name, byte[] Data)> Images { get; } = [];
    }

    public ImportSummary ImportFiles(IReadOnlyList<string> urls)
    {
        ArgumentNullException.ThrowIfNull(urls);
        int imported = 0, updated = 0, skipped = 0;
        var failed = new List<string>();
        // Swift keeps the folders in a dictionary, whose order is not defined. Here: the order they were first seen in.
        var scans = new Dictionary<string, FolderScan>(StringComparer.Ordinal);
        var scanOrder = new List<FolderScan>();

        void Scan(string file, string folder)
        {
            var name = LastPathComponent(file);
            if (name.StartsWith('.')) return;
            if (TryReadFile(file) is not { } data)
            {
                failed.Add(name);
                return;
            }
            if (!scans.TryGetValue(folder, out var f))
            {
                f = new FolderScan();
                scans[folder] = f;
                scanOrder.Add(f);
            }
            var (stem, extension) = Exporter.SplitPathExtension(name);
            if (AccountImporter.ImageExtensions.Contains(ModelText.Lowercased(extension)))
            {
                f.Images.Add((name, data));
            }
            else
            {
                var found = AccountImporter.Parse(data, name);
                if (found.Count != 0)
                {
                    f.Accounts.AddRange(found);
                }
                else if (AccountImporter.LoneValue(data) is { } v)
                {
                    f.LoneValues.Add((stem, v));
                }
                else if (ModelText.Lowercased(extension) == "mafile")
                {
                    failed.Add(name);
                }
            }
        }

        foreach (var url in urls)
        {
            if (Directory.Exists(url))
            {
                foreach (var item in FilesBelow(url)) Scan(item, Path.GetDirectoryName(item) ?? url);
            }
            else if (File.Exists(url))
            {
                Scan(url, Path.GetDirectoryName(url) ?? "");
            }
            else
            {
                failed.Add(LastPathComponent(url));
            }
        }

        // Folder context: a folder with exactly one account owns its loose files.
        var merged = new List<ImportedAccount>();
        var attachmentsByLogin = new Dictionary<string, List<(string Name, byte[] Data)>>(StringComparer.Ordinal);
        foreach (var f in scanOrder)
        {
            var accounts = AccountImporter.Merge(f.Accounts);
            if (accounts.Count == 1)
            {
                var a = accounts[0];
                foreach (var lone in f.LoneValues) a = a.AddField(AccountImporter.PrettyLabel(lone.Label), lone.Value);
                var login = ModelText.Lowercased(a.Login);
                if (!attachmentsByLogin.TryGetValue(login, out var images))
                {
                    images = [];
                    attachmentsByLogin[login] = images;
                }
                images.AddRange(f.Images);
                merged.Add(a);
            }
            else
            {
                merged.AddRange(accounts);
            }
        }
        merged = AccountImporter.Merge(merged);

        ImportSummary Summary() => new() { Imported = imported, Updated = updated, Skipped = skipped, Failed = failed.ToValueList() };

        if (!FlushAllHistory() || Document is not { } doc || Key is not { } key) return Summary();
        var beforeImport = doc;
        var runners = doc.Groups.FirstOrDefault(group => group.GrantsEngineAccess)?.Id;
        foreach (var account in merged)
        {
            var login = account.Login.TrimmingWhitespaceAndNewlines();
            var matches = new List<int>();
            for (var index = 0; index < doc.Accounts.Count; index++)
            {
                if (AccountImporter.SameIgnoringCase(doc.Accounts[index].Login.TrimmingWhitespaceAndNewlines(), login)) matches.Add(index);
            }
            if (matches.Count > 1)
            {
                failed.Add($"{account.Login}: multiple accounts have this login; rename them before importing");
                continue;
            }
            var attachments = new List<Attachment>();
            if (attachmentsByLogin.TryGetValue(ModelText.Lowercased(account.Login), out var pictures))
            {
                foreach (var img in pictures)
                {
                    var att = new Attachment { Filename = img.Name, Label = Exporter.SplitPathExtension(img.Name).Base, ByteCount = img.Data.Length };
                    if (TrySaveAttachment(img.Data, att.Id, key)) attachments.Add(att);
                }
            }
            if (matches.Count == 1)
            {
                var i = matches[0];
                var a = doc.Accounts[i];
                if (AccountMerge.Fill(ref a, account, attachments))
                {
                    doc = doc with { Accounts = doc.Accounts.SetItem(i, a) };
                    updated += 1;
                }
                else
                {
                    skipped += 1;
                }
            }
            else
            {
                var a = new Account
                {
                    DisplayName = account.Login,
                    Login = account.Login,
                    Password = account.Password ?? "",
                    SteamID = account.SteamID,
                    GuardSecrets = account.GuardSecrets,
                    GroupID = runners,
                    Fields = account.Fields,
                    Attachments = attachments.ToValueList(),
                };
                if (!account.Sources.IsEmpty) a = a with { Notes = "Imported from " + string.Join(", ", account.Sources) };
                doc = doc with { Accounts = doc.Accounts.Add(a) };
                imported += 1;
            }
        }
        if (!Persist(doc, ImportEntries(beforeImport, doc)))
        {
            failed.Add("Could not save the vault");
            imported = 0;
            updated = 0;
        }
        if (SelectedID is null) SelectedID = FilteredAccounts.First?.Id;
        return Summary();
    }

    /// <summary><c>(try? store.saveAttachment(data, id: id, key: key)) != nil</c>.</summary>
    private bool TrySaveAttachment(byte[] data, Guid id, SymmetricKey key)
    {
        try
        {
            Store.SaveAttachment(data, id, key);
            return true;
        }
        catch (Exception error) when (IsFileError(error) || error is VaultStoreError or System.Security.Cryptography.CryptographicException)
        {
            return false;
        }
    }

    /// <summary>Adds accounts from already-loaded maFile JSON (used by the SDA importer).</summary>
    public ImportSummary ImportMaFileData(IReadOnlyList<(string Name, byte[] Data)> files, ImportSummary? start = null)
    {
        ArgumentNullException.ThrowIfNull(files);
        start ??= new ImportSummary();
        var summary = start;
        if (!FlushAllHistory() || Document is not { } doc) return summary;
        var beforeImport = doc;
        var runners = doc.Groups.FirstOrDefault(group => group.GrantsEngineAccess)?.Id;
        foreach (var file in files)
        {
            MaFile ma;
            try { ma = MaFile.Parse(file.Data); }
            catch (System.Text.Json.JsonException)
            {
                summary = summary with { Failed = summary.Failed.Add(file.Name) };
                continue;
            }
            var login = ma.AccountName.TrimmingWhitespaceAndNewlines();
            if (doc.Accounts.Any(account => AccountImporter.SameIgnoringCase(account.Login.TrimmingWhitespaceAndNewlines(), login)))
            {
                summary = summary with { Skipped = summary.Skipped + 1 };
                continue;
            }
            doc = doc with { Accounts = doc.Accounts.Add(new Account(ma, ModelText.DecodeUtf8(file.Data), runners)) };
            summary = summary with { Imported = summary.Imported + 1 };
        }
        if (!Persist(doc, ImportEntries(beforeImport, doc)))
        {
            summary = summary with { Failed = summary.Failed.Add("Could not save the vault"), Imported = start.Imported, Updated = start.Updated };
        }
        if (SelectedID is null) SelectedID = FilteredAccounts.First?.Id;
        return summary;
    }

    /// <summary>Set when an SDA store needs a passkey; the passkey sheet reads it.</summary>
    public SDAStore? PendingSDAStore
    {
        get => pendingSDAStore;
        set => SetProperty(ref pendingSDAStore, value);
    }

    /// <summary>Whether Steam Desktop Authenticator's store is present on this PC.</summary>
    public bool SdaStoreDetected
    {
        get
        {
            var tick = Environment.TickCount64;
            if (sdaStoreProbe is { } probe && tick - probe.Tick < 5000) return probe.Found;
            var found = SDAStore.Exists();
            sdaStoreProbe = (tick, found);
            return found;
        }
    }

    /// <summary>
    /// Opens the SDA store (default location, or a folder the user picks) and imports
    /// it. Encrypted stores are handed to the passkey sheet via <see cref="PendingSDAStore"/>.
    /// </summary>
    public void ImportFromSDA()
    {
        var url = SDAStore.DefaultDirectory;
        if (!SDAStore.Exists(url))
        {
            Windows.Activate();
            var picked = FileDialogs.Open(PanelOwner(), new OpenFileOptions
            {
                Title = "Import from SDA",
                Message = "Choose your SDA maFiles folder (the one containing manifest.json)",
                CanChooseFiles = false,
                CanChooseDirectories = true,
                AllowsMultipleSelection = false,
                OkLabel = "Import",
            });
            if (picked.Count == 0) return;
            url = picked[0];
        }
        SDAStore store;
        try { store = new SDAStore(url); }
        catch (Exception error)
        {
            StatusMessage = error.Message;
            return;
        }
        if (store.Count == 0)
        {
            StatusMessage = $"No maFiles in {LastPathComponent(store.Directory)}";
            return;
        }
        if (store.IsEncrypted)
        {
            PendingSDAStore = store;
            return;
        }
        StatusMessage = ImportSDAStore(store, passkey: null).Text;
    }

    /// <summary>
    /// Decrypts every entry with <paramref name="passkey"/> and imports. A wrong passkey fails every
    /// entry before the vault is touched.
    /// </summary>
    public ImportSummary ImportSDAStore(SDAStore store, string? passkey)
    {
        ArgumentNullException.ThrowIfNull(store);
        var failed = new List<string>();
        var loaded = new List<(string Name, byte[] Data)>();
        foreach (var entry in store.Manifest.Entries)
        {
            try { loaded.Add((entry.Filename, store.MaFileData(entry, passkey))); }
            catch (SDAImportError) { failed.Add(entry.Filename); }
        }
        return ImportMaFileData(loaded, new ImportSummary { Failed = failed.ToValueList() });
    }
}
