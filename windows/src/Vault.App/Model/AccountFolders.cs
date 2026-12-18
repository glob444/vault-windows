using System.Globalization;
using System.IO;
using System.Text;
using Vault.App.Platform;
using Vault.Core;

namespace Vault.App;

// Port of Sources/VaultApp/AccountFolders.swift. `final class FolderWatcher` is Platform/FolderWatcher.cs.

/// <summary>
/// Per-account drop folders: %USERPROFILE%\Vault Accounts\&lt;login&gt;\.
///
/// The folder is an inbox, not a second copy of the vault. Vault watches the
/// tree and pulls anything placed in an account's folder into the encrypted
/// store: a maFile becomes the Guard secrets, text files become fields, images
/// and everything else become attachments. Once a file is safely inside, the
/// plaintext original is removed so secrets do not linger on disk. A new folder
/// with files in it becomes a new account named after the folder.
/// </summary>
public sealed partial class VaultModel
{
    public static string AccountsRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Vault Accounts");

    /// <summary>Only stable account identifiers name inboxes; display names are not identities.</summary>
    /// <remarks>
    /// Windows refuses more names than macOS, so three rules are added to the Swift ones: the characters
    /// <c>&lt; &gt; " | ? *</c> become "-" like the others; dots and spaces at the end are dropped (Windows drops
    /// them itself, and the folder would no longer match its account); and a device name ("CON", "NUL",
    /// "COM1", also with an extension) gets a "-" in front.
    /// </remarks>
    public static string FolderName(Account account)
    {
        ArgumentNullException.ThrowIfNull(account);
        var fallback = "account-" + account.Id.UuidString();
        string? raw = null;
        foreach (var candidate in (string[])[account.Login, account.SteamID ?? ""])
        {
            if (ModelText.TrimmingWhitespaces(candidate).Length == 0) continue;
            raw = candidate;
            break;
        }
        if (raw is null) return fallback;
        var cleaned = new StringBuilder(raw.Length);
        foreach (var scalar in raw.EnumerateRunes())
        {
            _ = IsBadFolderNameScalar(scalar) ? cleaned.Append('-') : cleaned.Append(scalar.ToString());
        }
        var name = ModelText.TrimmingWhitespaces(cleaned.ToString());
        name = name.TrimStart('.');
        name = name.TrimEnd('.', ' ');
        if (name.Length == 0) return fallback;
        return IsDeviceName(name) ? "-" + name : name;
    }

    /// <summary>
    /// Swift: <c>CharacterSet(charactersIn: "/:\\").union(.newlines).union(.controlCharacters)</c>, where the
    /// control characters are the categories Cc and Cf. Plus the characters Windows forbids in a name.
    /// </summary>
    private static bool IsBadFolderNameScalar(Rune scalar)
    {
        if (scalar.Value is '/' or ':' or '\\' or '<' or '>' or '"' or '|' or '?' or '*' or 0x2028 or 0x2029) return true;
        return Rune.GetUnicodeCategory(scalar) is UnicodeCategory.Control or UnicodeCategory.Format;
    }

    /// <summary>Whether Windows reads <paramref name="name"/> as a device (the part before the first dot decides).</summary>
    private static bool IsDeviceName(string name)
    {
        var dot = name.IndexOf('.', StringComparison.Ordinal);
        var stem = (dot < 0 ? name : name[..dot]).TrimEnd(' ');
        foreach (var device in (string[])["CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$"])
        {
            if (stem.Equals(device, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return stem.Length == 4 &&
            (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
            stem[3] is (>= '0' and <= '9') or '¹' or '²' or '³';
    }

    public string Folder(Account account) => Path.Combine(AccountsDirectory, FolderName(account));

    public ValueList<Account> AccountsMatchingFolder(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return Accounts.Filter(account =>
            AccountImporter.SameIgnoringCase(FolderName(account), name) ||
            (account.Login.Length != 0 && AccountImporter.SameIgnoringCase(account.Login, name)) ||
            account.SteamID == name);
    }

    /// <summary>Called only after the renamed account has been persisted successfully.</summary>
    public void MoveFolderAfterLoginChange(Account old, Account @new)
    {
        ArgumentNullException.ThrowIfNull(old);
        ArgumentNullException.ThrowIfNull(@new);
        string source = Folder(old), destination = Folder(@new);
        var sourceName = LastPathComponent(source);
        var destinationName = LastPathComponent(destination);
        if (source == destination || !VaultStore.FileExists(source)) return;
        if (!AccountsMatchingFolder(sourceName).All(account => account.Id == @new.Id) ||
            !AccountsMatchingFolder(destinationName).All(account => account.Id == @new.Id))
        {
            StatusMessage = $"Kept {sourceName}'s folder: another account also matches this folder name.";
            return;
        }
        try
        {
            // Swift: a directory that is not a symbolic link.
            if (PlatformFiles.GetKind(source) != PathKind.Directory) return;
            if (!Directory.EnumerateFileSystemEntries(source).Any())
            {
                // Not recursive: the folder was empty a moment ago, and a file that arrived since must stay.
                Directory.Delete(source, recursive: false);
            }
            else if (!VaultStore.FileExists(destination))
            {
                Directory.Move(source, destination);
            }
            else
            {
                StatusMessage = $"Kept {sourceName}'s files: {destinationName}'s folder already exists.";
                return;
            }
            var sourcePrefix = source + Path.DirectorySeparatorChar;
            var destinationPrefix = destination + Path.DirectorySeparatorChar;
            FailedFolderFiles = FailedFolderFiles.Filter(path =>
                !path.StartsWith(sourcePrefix, StringComparison.Ordinal) && !path.StartsWith(destinationPrefix, StringComparison.Ordinal));
        }
        catch (Exception error) when (IsFileError(error))
        {
            StatusMessage = $"Could not move {sourceName}'s folder: {error.Message}";
        }
    }

    public void OpenFolder(Account account)
    {
        ArgumentNullException.ThrowIfNull(account);
        var url = Folder(account);
        try
        {
            _ = Directory.CreateDirectory(url);
        }
        catch (Exception error) when (IsFileError(error))
        {
            ErrorMessage = $"Could not create {url}: {error.Message}";
            return;
        }
        StartFolderWatcher();
        ShowInFileExplorer(url);
    }

    public void OpenAccountsFolder()
    {
        try
        {
            _ = Directory.CreateDirectory(AccountsDirectory);
        }
        catch (Exception error) when (IsFileError(error))
        {
            ErrorMessage = error.Message;
            return;
        }
        CreateMissingFolders();
        StartFolderWatcher();
        ShowInFileExplorer(AccountsDirectory);
    }

    /// <summary><c>NSWorkspace.shared.open(url)</c> for a folder: nobody waits for File Explorer.</summary>
    private static void ShowInFileExplorer(string folder) => _ = VaultTask.Run(() => Shell.OpenFolderAsync(folder));

    /// <summary>Every active account gets a folder once the root exists.</summary>
    private void CreateMissingFolders()
    {
        foreach (var a in Accounts)
        {
            if (a.Archived) continue;
            try { _ = Directory.CreateDirectory(Folder(a)); }
            catch (Exception error) when (IsFileError(error))
            {
                // Swift: try?
            }
        }
    }

    // MARK: Watching

    public void StartFolderWatcher()
    {
        if (!Unlocked || FolderWatcher is not null) return;
        if (!VaultStore.FileExists(AccountsDirectory)) return;
        CreateMissingFolders();
        FolderWatcher = FolderWatcher.Create(AccountsDirectory, () =>
        {
            // A change reported just before the watcher was stopped can still arrive; FSEvents delivers
            // nothing once its stream is released.
            if (FolderWatcher is not null) ScheduleFolderScan();
        });
        ScheduleFolderScan(after: 0.5);   // anything dropped while Vault was locked
    }

    public void StopFolderWatcher()
    {
        FolderWatcher?.Dispose();
        FolderWatcher = null;
        FolderScanTask?.Cancel();
        FolderScanTask = null;
    }

    /// <summary>Debounced: File Explorer writes a pasted file in several steps.</summary>
    public void ScheduleFolderScan(double after = 1.5)
    {
        FolderScanTask?.Cancel();
        FolderScanTask = VaultTask.Run(async cancellation =>
        {
            try { await Task.Delay(TimeSpan.FromSeconds(after), cancellation); }
            catch (OperationCanceledException)
            {
                // Swift: try? await Task.sleep. The check below ends a cancelled scan.
            }
            if (cancellation.IsCancellationRequested) return;
            ScanAccountFolders();
        });
    }

    public void ScanAccountFolders()
    {
        if (!Unlocked || Document is null) return;
        DirectoryInfo[] dirs;
        try { dirs = new DirectoryInfo(AccountsDirectory).GetDirectories(); }
        catch (Exception error) when (IsFileError(error)) { return; }
        Array.Sort(dirs, (a, b) => string.CompareOrdinal(a.Name, b.Name));
        var busy = false;
        var lines = new List<string>();
        foreach (var dir in dirs)
        {
            try
            {
                // Swift: not hidden, and a directory itself (a link to a folder is not one).
                if (IsHiddenItem(dir) || dir.LinkTarget is not null) continue;
            }
            catch (Exception error) when (IsFileError(error)) { continue; }
            var files = new List<string>();
            foreach (var f in FilesBelow(dir.FullName))
            {
                if (WasJustModified(f))
                {
                    busy = true;   // still being written
                    continue;
                }
                if (FailedFolderFiles.Contains(f)) continue;
                if (IsHeldByItsWriter(f))
                {
                    busy = true;
                    continue;
                }
                files.Add(f);
            }
            if (files.Count == 0) continue;
            var name = dir.Name;
            var matches = AccountsMatchingFolder(name);
            if (matches.IsEmpty && DeletedEntries.Any(entry =>
                    entry.Before is { } account &&
                    (AccountImporter.SameIgnoringCase(FolderName(account), name) || account.SteamID == name)))
            {
                FailedFolderFiles = FailedFolderFiles.Union(files);
                lines.Add($"Kept {string.Join(", ", files.Select(LastPathComponent))} in {name}'s folder: restore the deleted account before importing its files.");
                continue;
            }
            if (matches.Count > 1)
            {
                FailedFolderFiles = FailedFolderFiles.Union(files);
                lines.Add($"Skipped {string.Join(", ", files.Select(LastPathComponent))} in {name}'s folder: multiple accounts match this folder; rename their logins first.");
                continue;
            }
            files.Sort(ComparePaths);
            if (Absorb(files, name, matches.First) is { } line) lines.Add(line);
        }
        if (busy) ScheduleFolderScan(after: 2);
        if (lines.Count != 0)
        {
            StatusMessage = string.Join("; ", lines);
        }
    }

    /// <summary>Swift: <c>Date().timeIntervalSince(contentModificationDate) &lt; 2</c>; false when the date cannot be read.</summary>
    private static bool WasJustModified(string file)
    {
        try { return (DateTime.UtcNow - File.GetLastWriteTimeUtc(file)).TotalSeconds < 2; }
        catch (Exception error) when (IsFileError(error)) { return false; }
    }

    /// <summary>
    /// Windows addition. A file that is being copied can carry the old date of its source, and the program
    /// that writes it holds it open so that nobody else can read it (macOS has no such lock: there the file
    /// can always be read). That file is still being written: it is looked at again in the next scan and
    /// not reported as unreadable, which would exclude it for the rest of the session.
    /// </summary>
    private static bool IsHeldByItsWriter(string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
            return false;
        }
        catch (IOException error) when ((error.HResult & 0xFFFF) is 32 or 33)
        {
            return true; // ERROR_SHARING_VIOLATION, ERROR_LOCK_VIOLATION
        }
        catch (Exception error) when (IsFileError(error))
        {
            return false;
        }
    }

    /// <summary>
    /// Swift sorts the files with <c>$0.path &lt; $1.path</c>, where the separator "/" sorts before letters
    /// and digits. "\" sorts after digits and capitals, so it is compared as "/" to keep the Swift order
    /// (a folder's files before a sibling whose name continues the folder's name).
    /// </summary>
    private static int ComparePaths(string a, string b)
    {
        var count = Math.Min(a.Length, b.Length);
        for (var i = 0; i < count; i++)
        {
            var x = a[i] == Path.DirectorySeparatorChar ? '/' : a[i];
            var y = b[i] == Path.DirectorySeparatorChar ? '/' : b[i];
            if (x != y) return x.CompareTo(y);
        }
        return a.Length.CompareTo(b.Length);
    }

    /// <summary><c>try? store.deleteAttachment(id: id)</c>.</summary>
    private void TryDeleteAttachment(Guid id)
    {
        try { Store.DeleteAttachment(id); }
        catch (Exception error) when (IsFileError(error))
        {
        }
    }

    /// <summary>
    /// Pulls each file into the encrypted store before removing its original.
    /// Kept files are reported and excluded from automatic retries this session.
    /// </summary>
    public string? Absorb(IReadOnlyList<string> files, string folderName, Account? into)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(folderName);
        if (Document is null || Key is not { } key) return null;
        var accountID = into?.Id;
        var hasIdentifiedLogin = into is not null;
        var consumed = 0;
        var kept = new List<string>();

        void Keep(string file, string reason)
        {
            FailedFolderFiles = FailedFolderFiles.Insert(file);
            kept.Add($"Skipped {LastPathComponent(file)} in {folderName}'s folder: {reason}");
        }

        foreach (var file in files)
        {
            if (!FlushAllHistory())
            {
                Keep(file, "could not save pending account history");
                continue;
            }
            if (TryReadFile(file) is not { } data)
            {
                Keep(file, "could not read the file");
                continue;
            }
            if (Document is not { } doc) break;
            var beforeImport = doc;
            int? index = null;
            if (accountID is { } id && doc.Accounts.FirstIndex(candidate => candidate.Id == id) is >= 0 and var found) index = found;
            if (accountID is not null && index is null)
            {
                Keep(file, "the target account no longer exists");
                continue;
            }
            var account = index is { } existing
                ? doc.Accounts[existing]
                : new Account
                {
                    DisplayName = folderName,
                    Login = folderName,
                    GroupID = doc.Groups.FirstOrDefault(group => group.GrantsEngineAccess)?.Id,
                    Notes = $"Created from folder {folderName}",
                };
            var filename = LastPathComponent(file);
            var parsed = AccountImporter.Parse(data, filename);
            if (parsed.Count > 1)
            {
                // Import each account normally, but keep the sheet: an aggregate
                // import count cannot prove every value in this file was saved.
                var summary = ImportFiles([file]);
                Keep(file, $"contains multiple accounts; {summary.Text}; original kept");
                continue;
            }
            var imported = new ImportedAccount(account.Login);
            var attachments = new List<Attachment>();
            if (parsed.Count == 1)
            {
                var one = parsed[0];
                if (hasIdentifiedLogin && one.Login.Length != 0 && !AccountImporter.SameIgnoringCase(one.Login, account.Login))
                {
                    var owner = doc.Accounts.FirstOrDefault(candidate => AccountImporter.SameIgnoringCase(candidate.Login, one.Login));
                    var hint = owner is null ? "" : $"; move it to {owner.DisplayName}'s folder ({FolderName(owner)})";
                    Keep(file, $"it belongs to {one.Login}{hint}");
                    continue;
                }
                if (account.SteamID is { } existingID && one.SteamID is { } importedID && existingID != importedID)
                {
                    Keep(file, $"its SteamID does not match {account.Login}");
                    continue;
                }
                if (!hasIdentifiedLogin && one.Login.Length != 0)
                {
                    account = account with { Login = one.Login };
                }
                imported = one;
            }
            else if (AccountImporter.LoneValue(data) is { } value)
            {
                imported = imported.AddField(AccountImporter.PrettyLabel(Exporter.SplitPathExtension(filename).Base), value);
            }
            else
            {
                if (account.Attachments.Any(candidate => candidate.Filename == filename && candidate.ByteCount == data.Length))
                {
                    Keep(file, "already have an attachment with that name and size");
                    continue;
                }
                var attachment = new Attachment { Filename = filename, Label = Exporter.SplitPathExtension(filename).Base, ByteCount = data.Length };
                try
                {
                    Store.SaveAttachment(data, attachment.Id, key);
                    attachments.Add(attachment);
                }
                catch (Exception error)
                {
                    Keep(file, $"could not save the attachment: {error.Message}");
                    continue;
                }
            }
            if (LoginConflict(account.Login, excluding: account.Id) is { } conflict)
            {
                foreach (var attachment in attachments) TryDeleteAttachment(attachment.Id);
                Keep(file, $"login {account.Login} already belongs to {conflict.DisplayName}; use that account's folder once its login is unique");
                continue;
            }
            var changed = AccountMerge.Fill(ref account, imported, attachments);
            if (!changed && !(index is null && parsed.Count != 0))
            {
                Keep(file, "already have those values; existing values were preserved");
                continue;
            }
            doc = doc with { Accounts = index is { } at ? doc.Accounts.SetItem(at, account) : doc.Accounts.Add(account) };
            if (!Persist(doc, ImportEntries(beforeImport, doc)))
            {
                foreach (var attachment in attachments) TryDeleteAttachment(attachment.Id);
                Keep(file, $"could not save the vault or its history: {ErrorMessage ?? "save failed"}");
                continue;
            }
            accountID = account.Id;
            if (parsed.Count != 0 && parsed[0].Login.Length != 0) hasIdentifiedLogin = true;
            if (!AccountMerge.ContainsValues(imported, account))
            {
                Keep(file, "saved new values, but some values conflict with existing data; original kept");
                continue;
            }
            // File Explorer or another process may have changed the source since it was read.
            if (TryReadFile(file) is not { } again || !again.AsSpan().SequenceEqual(data))
            {
                Keep(file, "the file changed while being imported; original kept");
                continue;
            }
            try
            {
                AtomicFileWriter.RemoveItem(file);
                consumed += 1;
            }
            catch (Exception error) when (IsFileError(error))
            {
                Keep(file, $"saved in Vault, but could not remove the original: {error.Message}");
                continue;
            }
            var parent = Path.GetDirectoryName(file) ?? "";
            var accountDirectory = Path.GetFullPath(Path.Combine(AccountsDirectory, folderName));
            while (parent.Length != 0 && Path.GetFullPath(parent) != accountDirectory &&
                   parent.StartsWith(accountDirectory + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
                   IsEmptyFolder(parent))
            {
                try { Directory.Delete(parent, recursive: false); }
                catch (Exception error) when (IsFileError(error))
                {
                    // Swift: try?
                }
                parent = Path.GetDirectoryName(parent) ?? "";
            }
        }
        if (consumed == 0 && kept.Count == 0) return null;
        var line = string.Create(CultureInfo.InvariantCulture,
                $"{folderName}: stored {consumed} file{(consumed == 1 ? "" : "s")}, kept {kept.Count}") +
            (kept.Count == 0 ? "" : "; " + string.Join("; ", kept));
        StatusMessage = line;
        return line;
    }

    /// <summary><c>(try? fm.contentsOfDirectory(atPath: path))?.isEmpty == true</c>.</summary>
    private static bool IsEmptyFolder(string path)
    {
        try { return !Directory.EnumerateFileSystemEntries(path).Any(); }
        catch (Exception error) when (IsFileError(error)) { return false; }
    }
}
