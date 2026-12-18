using System.Text;
using Vault.Core;
using static Vault.Core.Tests.StorageTestSupport;

namespace Vault.Core.Tests;

// Port of Tests/VaultCoreTests/HistoryStoreTests.swift.
public sealed class HistoryStoreTests
{
    [Fact]
    public void TestHistoryIsSeparateEncryptedAndOptionalForOlderVaults()
    {
        using var folder = new TempDirectory();
        var root = folder.File(Guid.NewGuid().UuidString());
        var store = new VaultStore(root);
        using var key = SymmetricKey.Generate();
        var account = new Account { DisplayName = "Alice", Login = "alice", Password = "never-plaintext" };
        store.Save(new VaultDocument { Accounts = [account] }, key);
        var vaultBytes = Read(store.DocumentURL);
        Assert.Equal(new HistoryDocument(), store.LoadHistory(key));
        Assert.False(File.Exists(store.HistoryURL));
        var history = new HistoryDocument
        {
            Entries = [new HistoryEntry { AccountID = account.Id, Kind = HistoryKind.Changed, Summary = "Password changed", Before = account, ChangedFields = ["Password"] }],
        };
        store.SaveHistory(history, key);
        var loaded = store.LoadHistory(key);
        Assert.Equal(account.Password, loaded.Entries[0].Before?.Password);
        Assert.Equal(account.Id, loaded.Entries[0].AccountID);
        var encrypted = Read(store.HistoryURL);
        Assert.False(Contains(encrypted, Encoding.UTF8.GetBytes(account.Password)));
        // Swift: posixPermissions == 0o600.
        Assert.True(IsPrivate(store.HistoryURL));
        Assert.Equal(vaultBytes, Read(store.DocumentURL));
        using var other = SymmetricKey.Generate();
        // Swift asserts only that it throws.
        Assert.Equal(VaultStoreError.AuthenticationFailed, Assert.Throws<VaultStoreError>(() => store.LoadHistory(other)));
        store.Save(new VaultDocument { Accounts = [] }, key);
        Assert.Equal(encrypted, Read(store.HistoryURL));
    }

    [Fact]
    public void TestHistoryBackupsKeepThreePriorVersionsWithoutPruningEntries()
    {
        using var folder = new TempDirectory();
        var root = folder.File(Guid.NewGuid().UuidString());
        var store = new VaultStore(root);
        using var key = SymmetricKey.Generate();
        var history = new HistoryDocument();
        for (var i = 0; i < 7; i++)
        {
            history = history with { Entries = history.Entries.Add(new HistoryEntry { AccountID = Guid.NewGuid(), Kind = HistoryKind.Created, Summary = "Created" }) };
            store.SaveHistory(history, key);
        }
        var backups = Directory.EnumerateFileSystemEntries(store.BackupsDirectory)
            .Where(url => Path.GetFileName(url).StartsWith("history-", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToList();
        Assert.Equal(3, backups.Count);
        Assert.Equal(new[] { 4, 5, 6 },
            backups.Select(backup => VaultJson.Decode<HistoryDocument>(VaultStore.Open(Read(backup), key), JsonDateStrategy.Iso8601).Entries.Count));
        Assert.Equal(7, store.LoadHistory(key).Entries.Count);
        Assert.False(store.Exists);
    }
}
