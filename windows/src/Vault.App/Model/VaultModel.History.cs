using System.IO;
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

    public ValueList<HistoryEntry> HistoryFor(Guid accountID) => throw new NotImplementedException();

    private ValueList<HistoryEntry> HistoryNewestFirst => throw new NotImplementedException();

    public ValueList<HistoryEntry> DeletedEntries => throw new NotImplementedException();

    public ValueList<HistoryEntry> FilteredDeletedEntries => throw new NotImplementedException();

    public HistoryEntry? SelectedDeletedEntry => throw new NotImplementedException();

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
    public bool Persist(VaultDocument proposed, ValueList<HistoryEntry> recording) => throw new NotImplementedException();

    public HistoryEntry ChangeEntry(Account before, Account after, HistoryKind kind = HistoryKind.Changed) => new()
    {
        AccountID = before.Id,
        Kind = kind,
        Summary = AccountDiff.Summary(before, after),
        Before = before,
        ChangedFields = AccountDiff.ChangedFields(before, after).ToValueList(),
    };

    public ValueList<HistoryEntry> ImportEntries(VaultDocument before, VaultDocument after) => throw new NotImplementedException();

    private void ScheduleHistory(Account before) => throw new NotImplementedException();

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
    public Task<bool> AuthenticateAsync(string reason, CancellationToken cancellationToken = default) =>
        throw new NotImplementedException();

    public Task<bool> AuthorizeAsync(HistoryAction action, CancellationToken cancellationToken = default) =>
        throw new NotImplementedException();

    public void CancelAuthorization(HistoryAction action) => throw new NotImplementedException();

    private bool ConsumeAuthorization(HistoryAction action) => throw new NotImplementedException();

    public bool Restore(HistoryEntry entry) => throw new NotImplementedException();

    public bool RestoreVersion(HistoryEntry entry) => throw new NotImplementedException();

    public bool DeleteForever(HistoryEntry entry) => throw new NotImplementedException();

    public bool ClearHistory() => throw new NotImplementedException();

    /// <summary>Only live documents, retained snapshots, and pending edits own blob IDs.</summary>
    public void PurgeOrphanBlobs() => throw new NotImplementedException();

    /// <summary>Opt-in retention affects Deleted only, and runs after an authenticated unlock.</summary>
    public void PurgeExpiredDeleted(DateTimeOffset? now = null) => throw new NotImplementedException();
}
