using System.IO;
using Vault.App.Platform;
using Vault.Core;

namespace Vault.App;

// Port of Sources/VaultApp/VaultModel.swift, "MARK: Account history" (the extension at the end of the file).
public sealed partial class VaultModel
{
    /// <summary>
    /// Swift observes NSApplication.willTerminate and NSWindow.willClose to save pending history. WPF has
    /// no process-wide "a window will close" notification, so the callers are explicit instead:
    /// <c>VaultWindow.OnClosed</c> and <see cref="Dispose"/> call <see cref="FlushAllHistory"/>. Nothing to
    /// subscribe here; the method stays so that both initializers read like the Swift ones.
    /// </summary>
    private static void ObserveHistoryLifecycle()
    {
    }

    public ValueList<HistoryEntry> HistoryFor(Guid accountID) =>
        HistoryNewestFirst.Filter(entry => entry.AccountID == accountID);

    private ValueList<HistoryEntry> HistoryNewestFirst
    {
        get
        {
            var entries = History?.Entries ?? ValueList<HistoryEntry>.Empty;
            var indexed = new List<(int Offset, HistoryEntry Element)>(entries.Count);
            for (var offset = 0; offset < entries.Count; offset++) indexed.Add((offset, entries[offset]));
            indexed.Sort((a, b) => a.Element.At == b.Element.At
                ? b.Offset.CompareTo(a.Offset)
                : b.Element.At.CompareTo(a.Element.At));
            return indexed.Select(pair => pair.Element).ToValueList();
        }
    }

    public ValueList<HistoryEntry> DeletedEntries
    {
        get
        {
            var liveIDs = Accounts.Select(account => account.Id).ToHashSet();
            var seen = new HashSet<Guid>();
            return HistoryNewestFirst.Filter(entry =>
                entry.Kind == HistoryKind.Deleted && entry.Before?.Id == entry.AccountID &&
                !liveIDs.Contains(entry.AccountID) && seen.Add(entry.AccountID));
        }
    }

    public ValueList<HistoryEntry> FilteredDeletedEntries
    {
        get
        {
            var query = ModelText.Lowercased(SearchText.TrimmingWhitespaceAndNewlines());
            return DeletedEntries.Filter(entry =>
                query.Length == 0 ||
                (entry.Before is { } before &&
                 (ModelText.Lowercased(before.DisplayName).Contains(query, StringComparison.Ordinal) ||
                  ModelText.Lowercased(before.Login).Contains(query, StringComparison.Ordinal))));
        }
    }

    public HistoryEntry? SelectedDeletedEntry =>
        DeletedFilter ? DeletedEntries.FirstOrDefault(entry => entry.AccountID == SelectedID) : null;

    private void RefreshHistorySize()
    {
        long size = 0;
        try
        {
            var file = new FileInfo(Store.HistoryURL);
            if (file.Exists) size = file.Length;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // Swift: try? ... ?? 0
        }
        HistoryByteCount = size;
    }

    public bool PersistHistory(HistoryDocument proposed)
    {
        if (!Unlocked || Key is not { } key || History is not { } current) return false;
        if (proposed == current) return true;
        try
        {
            Store.SaveHistory(proposed, key);
            History = proposed;
            RefreshHistorySize();
            return true;
        }
        catch (Exception error)
        {
            ErrorMessage = "Could not save account history: " + error.Message;
            return false;
        }
    }

    /// <summary>
    /// Save the undo snapshot before committing a destructive or imported change.
    /// Ordinary typing uses <see cref="Persist(VaultDocument)"/> and writes history only after its debounce.
    /// </summary>
    public bool Persist(VaultDocument proposed, ValueList<HistoryEntry> recording)
    {
        ArgumentNullException.ThrowIfNull(recording);
        if (recording.IsEmpty) return Persist(proposed);
        if (History is not { } original) return false;
        var next = original with { Entries = original.Entries.AddRange(recording) };
        if (!PersistHistory(next)) return false;
        if (!Persist(proposed))
        {
            var saveError = ErrorMessage;
            if (PersistHistory(original)) ErrorMessage = saveError;
            return false;
        }
        return true;
    }

    public HistoryEntry ChangeEntry(Account before, Account after, HistoryKind kind = HistoryKind.Changed) => new()
    {
        AccountID = before.Id,
        Kind = kind,
        Summary = AccountDiff.Summary(before, after),
        Before = before,
        ChangedFields = AccountDiff.ChangedFields(before, after).ToValueList(),
    };

    public ValueList<HistoryEntry> ImportEntries(VaultDocument before, VaultDocument after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        var entries = new List<HistoryEntry>();
        foreach (var account in after.Accounts)
        {
            if (before.Accounts.FirstOrDefault(candidate => candidate.Id == account.Id) is not { } old)
            {
                entries.Add(new HistoryEntry { AccountID = account.Id, Kind = HistoryKind.Imported, Summary = "Account imported" });
                continue;
            }
            if (AccountDiff.ChangedFields(old, account).Count == 0) continue;
            entries.Add(ChangeEntry(old, account, HistoryKind.Imported));
        }
        return entries.ToValueList();
    }

    private void ScheduleHistory(Account before)
    {
        var id = before.Id;
        var earliest = before;
        if (pendingHistory.TryGetValue(id, out var pending))
        {
            earliest = pending.Before;
            pending.Task.Cancel();
        }
        var task = VaultTask.Run(async cancellation =>
        {
            try { await Task.Delay(TimeSpan.FromSeconds(2), cancellation); }
            catch (OperationCanceledException) { return; }
            if (cancellation.IsCancellationRequested) return;
            _ = FlushHistory(id);
        });
        pendingHistory[id] = (earliest, task);
    }

    public bool FlushHistory(Guid id)
    {
        if (!pendingHistory.TryGetValue(id, out var pending)) return true;
        pending.Task.Cancel();
        if (Accounts.FirstOrDefault(account => account.Id == id) is { } after &&
            AccountDiff.ChangedFields(pending.Before, after).Count != 0)
        {
            if (History is not { } next) return false;
            if (!PersistHistory(next with { Entries = next.Entries.Add(ChangeEntry(pending.Before, after)) })) return false;
        }
        _ = pendingHistory.Remove(id);
        return true;
    }

    public bool FlushAllHistory()
    {
        var saved = true;
        foreach (var id in pendingHistory.Keys.ToArray())
        {
            if (!FlushHistory(id)) saved = false;
        }
        return saved;
    }

    /// <summary>Authentication completion is invalidated by any intervening lock/unlock.</summary>
    public async Task<bool> AuthenticateAsync(string reason, CancellationToken cancellationToken = default)
    {
        if (!Unlocked) return false;
        var generation = lockGeneration;
        try
        {
            var authenticated = await authenticateOwner(reason);
            return authenticated && Unlocked && generation == lockGeneration;
        }
        catch (UserPresenceError error) when (error.IsCancellation)
        {
            // Swift: LAError userCancel, appCancel, systemCancel. The person closed the prompt: no message.
            return false;
        }
        catch (Exception error)
        {
            ErrorMessage = error.Message;
            return false;
        }
    }

    public async Task<bool> AuthorizeAsync(HistoryAction action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        string reason;
        switch (action)
        {
            case HistoryAction.Delete(var id):
            {
                if (Accounts.FirstOrDefault(candidate => candidate.Id == id) is not { } account) return false;
                reason = $"delete {account.DisplayName} from Vault";
                break;
            }
            case HistoryAction.DeleteForever(var id):
            {
                if (DeletedEntries.FirstOrDefault(candidate => candidate.Id == id) is not { Before: { } account }) return false;
                reason = $"permanently delete {account.DisplayName} and its history from Vault";
                break;
            }
            default:
                reason = "clear account change history from Vault";
                break;
        }
        _ = historyAuthorizations.Remove(action);
        if (!await AuthenticateAsync(reason, cancellationToken)) return false;
        historyAuthorizations[action] = DateTimeOffset.UtcNow;
        return true;
    }

    public void CancelAuthorization(HistoryAction action) => _ = historyAuthorizations.Remove(action);

    private bool ConsumeAuthorization(HistoryAction action)
    {
        if (!Unlocked || !historyAuthorizations.Remove(action, out var at) ||
            (DateTimeOffset.UtcNow - at).TotalSeconds >= 120)
        {
            ErrorMessage = "Authenticate again before deleting accounts or clearing history.";
            return false;
        }
        return true;
    }

    public bool Restore(HistoryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!Unlocked || !FlushAllHistory() || Document is not { } doc) return false;
        if (History?.Entries.FirstOrDefault(candidate => candidate.Id == entry.Id) is not { } stored ||
            stored.Kind != HistoryKind.Deleted || stored.Before is not { } account || account.Id != stored.AccountID)
        {
            return false;
        }
        if (doc.Accounts.Any(candidate => candidate.Id == account.Id))
        {
            ErrorMessage = "This account is already in Vault. Use its History tab to restore an earlier version.";
            return false;
        }
        if (LoginConflict(account.Login) is { } conflict)
        {
            ErrorMessage = $"An account with login {account.Login} already exists ({conflict.DisplayName})";
            return false;
        }
        doc = doc with { Accounts = doc.Accounts.Add(account) };
        var restored = new HistoryEntry { AccountID = account.Id, Kind = HistoryKind.Restored, Summary = "Restored from Deleted" };
        if (!Persist(doc, [restored])) return false;
        DeletedFilter = false;
        ArchivedFilter = account.Archived;
        FavoritesFilter = false;
        UngroupedFilter = false;
        CustomersFilter = false;
        FilterGroupID = null;
        SearchText = "";
        SelectedID = account.Id;
        StatusMessage = $"Restored {account.DisplayName}";
        var inbox = Folder(account) + Path.DirectorySeparatorChar;
        FailedFolderFiles = FailedFolderFiles.Filter(path => !path.StartsWith(inbox, StringComparison.Ordinal));
        if (FolderWatcher is not null) ScheduleFolderScan(after: 0.5);
        return true;
    }

    public bool RestoreVersion(HistoryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!Unlocked || !FlushHistory(entry.AccountID)) return false;
        if (History?.Entries.FirstOrDefault(candidate => candidate.Id == entry.Id) is not { } stored ||
            stored.Before is not { } before || before.Id != stored.AccountID ||
            !Accounts.Any(candidate => candidate.Id == before.Id))
        {
            return false;
        }
        if (LoginConflict(before.Login, excluding: before.Id) is { } conflict)
        {
            ErrorMessage = $"An account with login {before.Login} already exists ({conflict.DisplayName})";
            return false;
        }
        Update(before);
        if (Accounts.FirstOrDefault(candidate => candidate.Id == before.Id) is not { } restored ||
            AccountDiff.ChangedFields(before, restored).Count != 0)
        {
            return false;
        }
        if (!FlushHistory(before.Id)) return false;
        SelectedID = before.Id;
        StatusMessage = $"Restored an earlier version of {before.DisplayName}";
        return true;
    }

    public bool DeleteForever(HistoryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!ConsumeAuthorization(new HistoryAction.DeleteForever(entry.Id)) || !FlushAllHistory() ||
            History is not { } next || !DeletedEntries.Any(candidate => candidate.Id == entry.Id))
        {
            return false;
        }
        next = next with { Entries = next.Entries.RemoveAll(candidate => candidate.AccountID == entry.AccountID) };
        if (!PersistHistory(next)) return false;
        PurgeOrphanBlobs();
        if (SelectedID == entry.AccountID) SelectedID = FilteredDeletedEntries.First?.AccountID;
        return true;
    }

    public bool ClearHistory()
    {
        if (!ConsumeAuthorization(new HistoryAction.ClearHistory()) || !FlushAllHistory() || History is not { } next) return false;
        next = next with { Entries = next.Entries.RemoveAll(candidate => candidate.Kind == HistoryKind.Changed) };
        if (!PersistHistory(next)) return false;
        PurgeOrphanBlobs();
        return true;
    }

    /// <summary>Only live documents, retained snapshots, and pending edits own blob IDs.</summary>
    public void PurgeOrphanBlobs()
    {
        if (!Unlocked || History is not { } retained) return;
        var referenced = Accounts.SelectMany(account => account.Attachments).Select(attachment => attachment.Id).ToHashSet();
        foreach (var entry in retained.Entries)
        {
            if (entry.Before is { } before) referenced.UnionWith(before.Attachments.Select(attachment => attachment.Id));
        }
        foreach (var pending in pendingHistory.Values)
        {
            referenced.UnionWith(pending.Before.Attachments.Select(attachment => attachment.Id));
        }
        if (!VaultStore.FileExists(Store.AttachmentsDirectory)) return;
        try
        {
            foreach (var file in Directory.GetFileSystemEntries(Store.AttachmentsDirectory))
            {
                var (stem, extension) = Exporter.SplitPathExtension(Path.GetFileName(file));
                if (extension != "bin") continue;
                if (SwiftUuid.Parse(stem) is not { } id || referenced.Contains(id)) continue;
                // Swift: a regular file that is not a symbolic link. A link or a folder with such a name is not Vault's.
                if (PlatformFiles.GetKind(file) == PathKind.File) Store.DeleteAttachment(id);
            }
        }
        catch (Exception error)
        {
            ErrorMessage = "Could not remove unused attachment files: " + error.Message;
        }
    }

    /// <summary>Opt-in retention affects Deleted only, and runs after an authenticated unlock.</summary>
    public void PurgeExpiredDeleted(DateTimeOffset? now = null)
    {
        var days = Preferences.DeletedRetentionDays;
        if (!Unlocked || days <= 0 || !FlushAllHistory() || History is not { } next) return;
        var cutoff = (now ?? DateTimeOffset.UtcNow).AddSeconds(-(double)days * 86400);
        var expired = DeletedEntries.Where(entry => entry.At < cutoff).Select(entry => entry.AccountID).ToHashSet();
        if (expired.Count == 0) return;
        next = next with { Entries = next.Entries.RemoveAll(entry => expired.Contains(entry.AccountID)) };
        if (!PersistHistory(next)) return;
        PurgeOrphanBlobs();
    }
}
