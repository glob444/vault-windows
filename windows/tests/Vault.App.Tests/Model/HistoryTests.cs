using System.IO;
using System.Text;
using Vault.App.Tests.Support;
using Vault.App.Views;
using Vault.Core;
using HistoryAction = Vault.App.VaultModel.HistoryAction;

namespace Vault.App.Tests.Model;

// Port of Tests/VaultAppTests/HistoryTests.swift.
[Collection(WpfCollection.Name)]
public sealed class HistoryTests
{
    /// <summary>
    /// Swift's <c>private struct Fixture</c>: a store in <c>&lt;root&gt;\store</c> with the document saved, the
    /// history saved when it has entries, and <c>&lt;root&gt;\inbox</c> as the accounts folder.
    /// </summary>
    private sealed class Fixture : IDisposable
    {
        private readonly TempDirectory temp = new();

        public Fixture(ValueList<Account> accounts, HistoryDocument? history = null, VaultPreferences? preferences = null,
            Func<string, Task<bool>>? authenticate = null)
        {
            var store = new VaultStore(Path.Combine(Root, "store"));
            var doc = new VaultDocument { Accounts = accounts };
            store.Save(doc, Key);
            history ??= new HistoryDocument();
            if (!history.Entries.IsEmpty) store.SaveHistory(history, Key);
            // A Swift SymmetricKey is a value: the model gets its own copy, which it erases when it locks.
            Model = new VaultModel(store, new SymmetricKey(Key.Span), doc, Path.Combine(Root, "inbox"), history,
                preferences ?? new VaultPreferences(), authenticate ?? (_ => Task.FromResult(true)));
        }

        public string Root => temp.Path;

        public SymmetricKey Key { get; } = SymmetricKey.Generate();

        public VaultModel Model { get; }

        public string File(string name, string text)
        {
            var url = Path.Combine(Root, name);
            System.IO.File.WriteAllBytes(url, Encoding.UTF8.GetBytes(text));
            return url;
        }

        public void Dispose()
        {
            try { Model.Dispose(); }
            finally
            {
                Key.Dispose();
                temp.Dispose();
            }
        }
    }

    private static Account Alice(ValueList<Attachment>? attachments = null) => new()
    {
        DisplayName = "Alice",
        Login = "alice",
        Password = "original",
        GuardSecrets = new GuardSecrets { SharedSecret = "AAECAwQFBgcICQoLDA0ODxAREhM=", IdentitySecret = "yMfGxcTDwsHAv769vLu6ubi3trU=" },
        Attachments = attachments ?? ValueList<Attachment>.Empty,
    };

    [Fact]
    public void TestTypingCoalescesAndDoesNotWriteHistoryUntilIdle() => AppTest.Run(() =>
    {
        var original = Alice();
        using var f = new Fixture([original]);
        var edit = original with { Password = "a" };
        f.Model.Update(edit);
        edit = edit with { Password = "a long new password" };
        f.Model.Update(edit);
        Assert.True(f.Model.History?.Entries.IsEmpty == true);
        Assert.False(File.Exists(f.Model.Store.HistoryURL));
        Assert.Equal(edit.Password, f.Model.Store.Load(f.Key).Accounts[0].Password);
        // Swift sleeps 2.3 s for the two-second debounce. Here the test waits for the entry itself.
        StaTest.PumpUntil(() => f.Model.History?.Entries.Count == 1, TimeSpan.FromSeconds(10), "the idle typing to be written to history");
        var entries = f.Model.History?.Entries;
        Assert.NotNull(entries);
        _ = Assert.Single(entries);
        Assert.Equal(HistoryKind.Changed, entries[0].Kind);
        Assert.Equal(original, entries[0].Before);
        Assert.Equal("Password changed", entries[0].Summary);
        _ = Assert.Single(f.Model.Store.LoadHistory(f.Key).Entries);
        var bytes = File.ReadAllBytes(f.Model.Store.HistoryURL);
        _ = f.Model.FlushAllHistory();
        Assert.Equal(bytes, File.ReadAllBytes(f.Model.Store.HistoryURL));
    });

    [Fact]
    public void TestNoOpSessionAndRevertedBurstProduceNoHistory() => AppTest.Run(() =>
    {
        var original = Alice();
        using var f = new Fixture([original]);
        f.Model.Update(original);
        f.Model.SetSession(new WebSession { SteamID = "76561198000000001", AccessToken = "a", RefreshToken = "r" }, original.Id);
        var edit = original with { Password = "temporary" };
        f.Model.Update(edit);
        f.Model.Update(original);
        Assert.True(f.Model.FlushAllHistory());
        Assert.True(f.Model.History?.Entries.IsEmpty == true);
        Assert.False(File.Exists(f.Model.Store.HistoryURL));
    });

    [Fact]
    public void TestSelectionCloseAndQuitFlushPendingEdits() => AppTest.Run(() =>
    {
        var original = Alice();
        var bob = new Account { DisplayName = "Bob", Login = "bob" };
        using var f = new Fixture([original, bob]);
        f.Model.SelectedID = original.Id;
        var edit = original with { Password = "first" };
        f.Model.Update(edit);
        f.Model.SelectedID = bob.Id;
        Assert.Equal(1, f.Model.History?.Entries.Count);
        edit = edit with { Password = "second" };
        f.Model.Update(edit);
        // NSWindow.willCloseNotification: on Windows a window of the app that closes saves pending history itself.
        new VaultWindow(f.Model, NoAppWindows.Instance).Close();
        Assert.Equal(2, f.Model.History?.Entries.Count);
        edit = edit with { Password = "third" };
        f.Model.Update(edit);
        // NSApplication.willTerminateNotification: quitting disposes the model, which saves pending history first.
        f.Model.Dispose();
        Assert.Equal(3, f.Model.Store.LoadHistory(f.Key).Entries.Count);
    });

    [Fact]
    public void TestLockFlushesBeforeClearingHistoryAndSecrets() => AppTest.Run(() =>
    {
        var original = Alice();
        using var f = new Fixture([original]);
        var edit = original with { Password = "new" };
        f.Model.Update(edit);
        f.Model.Lock();
        Assert.False(f.Model.Unlocked);
        Assert.Null(f.Model.History);
        Assert.Null(f.Model.Document);
        Assert.Null(f.Model.Key);
        Assert.Equal("original", f.Model.Store.LoadHistory(f.Key).Entries.First?.Before?.Password);
    });

    [Fact]
    public void TestRestoreVersionIsItselfUndoable() => AppTest.Run(() =>
    {
        var original = Alice();
        using var f = new Fixture([original]);
        var edit = original with { Password = "new" };
        f.Model.Update(edit);
        _ = f.Model.FlushAllHistory();
        var first = f.Model.History?.Entries.First;
        Assert.NotNull(first);
        Assert.True(f.Model.RestoreVersion(first));
        Assert.Equal("original", f.Model.Accounts[0].Password);
        Assert.Equal(2, f.Model.History?.Entries.Count);
        var undoRestore = f.Model.History?.Entries.Last;
        Assert.NotNull(undoRestore);
        Assert.Equal("new", undoRestore.Before?.Password);
        Assert.True(f.Model.RestoreVersion(undoRestore));
        Assert.Equal("new", f.Model.Accounts[0].Password);
    });

    [Fact]
    public void TestCreatedAndImportedEntriesUseCorrectBeforeSnapshots() => AppTest.Run(() =>
    {
        var original = new Account { DisplayName = "Alice", Login = "alice" };
        using var f = new Fixture([original]);
        var bob = new Account { DisplayName = "Bob", Login = "bob" };
        Assert.True(f.Model.Add(bob));
        Assert.Equal(HistoryKind.Created, f.Model.History?.Entries.Last?.Kind);
        Assert.NotNull(f.Model.History?.Entries.Last);
        Assert.Null(f.Model.History?.Entries.Last?.Before);
        var file = f.File("alice.txt", "Login: alice\nPassword: imported");
        Assert.Equal(1, f.Model.ImportFiles([file]).Updated);
        Assert.Equal(HistoryKind.Imported, f.Model.History?.Entries.Last?.Kind);
        Assert.Equal(original, f.Model.History?.Entries.Last?.Before);
        var drop = f.File("phone.txt", "Login: alice\nPhone: 123");
        _ = f.Model.Absorb([drop], "alice", original);
        Assert.Equal(HistoryKind.Imported, f.Model.History?.Entries.Last?.Kind);
        Assert.Equal("imported", f.Model.History?.Entries.Last?.Before?.Password);
        Assert.False(File.Exists(drop));
    });

    [Fact]
    public void TestImportFlushesTypingAsASeparateChange() => AppTest.Run(() =>
    {
        var original = new Account { DisplayName = "Alice", Login = "alice" };
        using var f = new Fixture([original]);
        var edit = original with { DisplayName = "Edited name" };
        f.Model.Update(edit);
        var file = f.File("alice.txt", "Login: alice\nPassword: imported");
        _ = f.Model.ImportFiles([file]);
        Assert.Equal([HistoryKind.Changed, HistoryKind.Imported], f.Model.History?.Entries.Select(entry => entry.Kind));
        Assert.Equal("Alice", f.Model.History?.Entries[0].Before?.DisplayName);
        Assert.Equal("Edited name", f.Model.History?.Entries[1].Before?.DisplayName);
    });

    [Fact]
    public void TestSoftDeleteRetainsBlobsAndRestoreKeepsIdentityAndGuard() => AppTest.RunAsync(async () =>
    {
        var attachment = new Attachment { Filename = "file.bin", Label = "File", ByteCount = 3 };
        var original = Alice([attachment]);
        using var f = new Fixture([original]);
        byte[] data = [0, 1, 2];
        f.Model.Store.SaveAttachment(data, attachment.Id, f.Key);
        f.Model.SelectedID = original.Id;
        var tick = f.Model.AccountsChangedTick;
        var authorized = await f.Model.AuthorizeAsync(new HistoryAction.Delete(original.Id));
        Assert.True(authorized);
        f.Model.Delete(original);
        Assert.True(f.Model.Accounts.IsEmpty);
        Assert.True(f.Model.AccountsChangedTick > tick);
        var entry = f.Model.DeletedEntries.First;
        Assert.NotNull(entry);
        Assert.Equal(original, entry.Before);
        Assert.Equal(data, f.Model.Store.LoadAttachment(attachment.Id, f.Key));
        Assert.True(f.Model.Restore(entry));
        Assert.Equal(original.Id, f.Model.Accounts[0].Id);
        Assert.Equal(original.GuardSecrets, f.Model.Accounts[0].GuardSecrets);
        Assert.Equal(f.Model.Code(original), f.Model.Code(f.Model.Accounts[0]));
        Assert.Equal(original.Id, f.Model.SelectedID);
        Assert.True(f.Model.DeletedEntries.IsEmpty);
        Assert.Equal(HistoryKind.Restored, f.Model.History?.Entries.Last?.Kind);
        Assert.False(f.Model.Restore(entry)); // duplicate UUID
    });

    [Fact]
    public void TestCanceledAuthenticationAndUnauthenticatedDeleteDoNothing() => AppTest.RunAsync(async () =>
    {
        var original = Alice();
        using var f = new Fixture([original], authenticate: _ => Task.FromResult(false));
        f.Model.Delete(original);
        Assert.Equal([original], f.Model.Accounts);
        var authorized = await f.Model.AuthorizeAsync(new HistoryAction.Delete(original.Id));
        Assert.False(authorized);
        f.Model.Delete(original);
        Assert.Equal([original], f.Model.Accounts);
        Assert.True(f.Model.History?.Entries.IsEmpty == true);
    });

    [Fact]
    public void TestAuthenticationApprovalIsBoundToActionAndInvalidatedByLock() => AppTest.RunAsync(async () =>
    {
        var original = Alice();
        using var f = new Fixture([original]);
        var authorized = await f.Model.AuthorizeAsync(new HistoryAction.Delete(original.Id));
        Assert.True(authorized);
        Assert.False(f.Model.ClearHistory());
        f.Model.Lock();
        f.Model.Delete(original);
        Assert.Equal(original.Id, f.Model.Store.Load(f.Key).Accounts[0].Id);
    });

    [Fact]
    public void TestRestoreRefusesCaseInsensitiveLoginConflict() => AppTest.RunAsync(async () =>
    {
        var original = Alice();
        using var f = new Fixture([original]);
        _ = await f.Model.AuthorizeAsync(new HistoryAction.Delete(original.Id));
        f.Model.Delete(original);
        var entry = f.Model.DeletedEntries.First;
        Assert.NotNull(entry);
        var conflict = new Account { DisplayName = "Other Alice", Login = "ALICE", Archived = true };
        Assert.True(f.Model.Add(conflict));
        Assert.False(f.Model.Restore(entry));
        Assert.Equal([conflict], f.Model.Accounts);
        Assert.True(f.Model.ErrorMessage?.Contains("Other Alice", StringComparison.Ordinal) == true);
    });

    [Fact]
    public void TestDeleteForeverRemovesAllSnapshotsAndUnreferencedBlobs() => AppTest.RunAsync(async () =>
    {
        var attachment = new Attachment { Filename = "file.bin", Label = "File", ByteCount = 3 };
        var original = Alice([attachment]);
        using var f = new Fixture([original]);
        f.Model.Store.SaveAttachment([0, 1, 2], attachment.Id, f.Key);
        var edited = original with { Password = "new" };
        f.Model.Update(edited);
        _ = await f.Model.AuthorizeAsync(new HistoryAction.Delete(original.Id));
        f.Model.Delete(original);
        Assert.Equal([HistoryKind.Changed, HistoryKind.Deleted], f.Model.History?.Entries.Select(candidate => candidate.Kind));
        var entry = f.Model.DeletedEntries.First;
        Assert.NotNull(entry);
        Assert.False(f.Model.DeleteForever(entry)); // a new authentication is required
        _ = await f.Model.AuthorizeAsync(new HistoryAction.DeleteForever(entry.Id));
        Assert.True(f.Model.DeleteForever(entry));
        Assert.True(f.Model.History?.Entries.IsEmpty == true);
        Assert.True(f.Model.DeletedEntries.IsEmpty);
        _ = Assert.ThrowsAny<Exception>(() => f.Model.Store.LoadAttachment(attachment.Id, f.Key));
        Assert.False(f.Model.Restore(entry));
    });

    [Fact]
    public void TestClearHistoryRetainsDeletedSnapshotsAndTheirAttachments() => AppTest.RunAsync(async () =>
    {
        var activeAttachment = new Attachment { Filename = "a.bin", Label = "A", ByteCount = 1 };
        var deletedAttachment = new Attachment { Filename = "b.bin", Label = "B", ByteCount = 1 };
        var original = Alice([activeAttachment]);
        var deleted = new Account { DisplayName = "Bob", Login = "bob", Attachments = [deletedAttachment] };
        var deletion = new HistoryEntry { AccountID = deleted.Id, Kind = HistoryKind.Deleted, Summary = "Deleted from no group", Before = deleted };
        using var f = new Fixture([original], new HistoryDocument { Entries = [deletion] });
        foreach (var attachment in (Attachment[])[activeAttachment, deletedAttachment]) f.Model.Store.SaveAttachment([0], attachment.Id, f.Key);
        f.Model.RemoveAttachment(activeAttachment, original);
        _ = f.Model.FlushAllHistory();
        Assert.Equal(new byte[] { 0 }, f.Model.Store.LoadAttachment(activeAttachment.Id, f.Key));
        _ = await f.Model.AuthorizeAsync(new HistoryAction.ClearHistory());
        Assert.True(f.Model.ClearHistory());
        Assert.Equal([deletion], f.Model.History?.Entries);
        _ = Assert.ThrowsAny<Exception>(() => f.Model.Store.LoadAttachment(activeAttachment.Id, f.Key));
        Assert.Equal(new byte[] { 0 }, f.Model.Store.LoadAttachment(deletedAttachment.Id, f.Key));
    });

    [Fact]
    public void TestPurgeKeepsSharedBlobsAndFilesVaultDidNotCreate() => AppTest.RunAsync(async () =>
    {
        var attachment = new Attachment { Filename = "shared.bin", Label = "Shared", ByteCount = 1 };
        var original = Alice([attachment]);
        var live = new Account { DisplayName = "Bob", Login = "bob", Attachments = [attachment] };
        var entry = new HistoryEntry { AccountID = original.Id, Kind = HistoryKind.Deleted, Summary = "Deleted", Before = original };
        using var f = new Fixture([live], new HistoryDocument { Entries = [entry] });
        f.Model.Store.SaveAttachment([0], attachment.Id, f.Key);
        var other = Path.Combine(f.Model.Store.AttachmentsDirectory, "manual.bin");
        File.WriteAllBytes(other, "manual"u8.ToArray());
        _ = await f.Model.AuthorizeAsync(new HistoryAction.DeleteForever(entry.Id));
        Assert.True(f.Model.DeleteForever(entry));
        Assert.Equal(new byte[] { 0 }, f.Model.Store.LoadAttachment(attachment.Id, f.Key));
        Assert.Equal("manual"u8.ToArray(), File.ReadAllBytes(other));
    });

    [Fact]
    public void TestRetentionDefaultsToForeverAndOnlyPurgesExpiredDeletedAccountsWhenEnabled() => AppTest.Run(() =>
    {
        var active = Alice();
        var oldDeleted = new Account { DisplayName = "Old", Login = "old" };
        var recentDeleted = new Account { DisplayName = "Recent", Login = "recent" };
        var now = DateTimeOffset.UtcNow;
        ValueList<HistoryEntry> entries =
        [
            new() { AccountID = active.Id, Kind = HistoryKind.Changed, At = now.AddSeconds(-500 * 86400.0), Summary = "Password changed", Before = active },
            new() { AccountID = oldDeleted.Id, Kind = HistoryKind.Deleted, At = now.AddSeconds(-100 * 86400.0), Summary = "Deleted", Before = oldDeleted },
            new() { AccountID = recentDeleted.Id, Kind = HistoryKind.Deleted, At = now.AddSeconds(-20 * 86400.0), Summary = "Deleted", Before = recentDeleted },
        ];
        var history = new HistoryDocument { Entries = entries };
        using var forever = new Fixture([active], history);
        forever.Model.PurgeExpiredDeleted(now);
        Assert.Equal(history, forever.Model.History);
        var preferences = new VaultPreferences { DeletedRetentionDays = 90 };
        using var expiring = new Fixture([active], history, preferences);
        expiring.Model.PurgeExpiredDeleted(now);
        Assert.Equal([active.Id, recentDeleted.Id], expiring.Model.History?.Entries.Select(entry => entry.AccountID));
        Assert.Equal([active], expiring.Model.Accounts);
    });

    [Fact]
    public void TestNormalExportDoesNotContainPastVersionsOrDeletedAccounts() => AppTest.Run(() =>
    {
        var active = Alice();
        var old = active with { Password = "password-only-in-history" };
        var deleted = new Account { DisplayName = "Deleted", Login = "deleted-only-in-history" };
        var history = new HistoryDocument
        {
            Entries =
            [
                new() { AccountID = active.Id, Kind = HistoryKind.Changed, Summary = "Password changed", Before = old },
                new() { AccountID = deleted.Id, Kind = HistoryKind.Deleted, Summary = "Deleted", Before = deleted },
            ],
        };
        using var f = new Fixture([active], history);
        var document = f.Model.Document;
        Assert.NotNull(document);
        var bundle = new Exporter(f.Model.Store, f.Key).Bundle(document, document.Accounts, includeAttachments: true);
        var bytes = VaultJson.Encode(bundle);
        Assert.True(bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(old.Password)) < 0);
        Assert.True(bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(deleted.Login)) < 0);
        _ = Assert.Single(bundle.Accounts);
    });

    [Fact]
    public void TestDroppedFilesDoNotAutomaticallyRecreateDeletedAccount() => AppTest.Run(() =>
    {
        var deleted = Alice();
        var entry = new HistoryEntry { AccountID = deleted.Id, Kind = HistoryKind.Deleted, Summary = "Deleted", Before = deleted };
        using var f = new Fixture([], new HistoryDocument { Entries = [entry] });
        var folder = f.Model.Folder(deleted);
        _ = Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, "alice.txt");
        File.WriteAllBytes(file, "Login: alice\nPassword: new"u8.ToArray());
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddSeconds(-10));
        f.Model.ScanAccountFolders();
        Assert.True(f.Model.Accounts.IsEmpty);
        Assert.True(File.Exists(file));
        Assert.True(f.Model.StatusMessage?.Contains("restore the deleted account", StringComparison.Ordinal) == true);
    });

    [Fact]
    public void TestHistorySaveFailureKeepsDroppedFileAndLiveAccount() => AppTest.Run(() =>
    {
        var original = new Account { DisplayName = "Alice", Login = "alice" };
        using var f = new Fixture([original]);
        _ = Directory.CreateDirectory(f.Model.Store.HistoryURL);
        var file = f.File("alice.txt", "Login: alice\nPassword: new");
        _ = f.Model.Absorb([file], "alice", original);
        Assert.True(File.Exists(file));
        Assert.Equal([original], f.Model.Accounts);
        Assert.True(f.Model.History?.Entries.IsEmpty == true);
    });
}
