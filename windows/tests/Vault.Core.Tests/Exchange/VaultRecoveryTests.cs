using Vault.Core;
using static Vault.Core.Tests.StorageTestSupport;

namespace Vault.Core.Tests;

// Port of Tests/VaultCoreTests/VaultRecoveryTests.swift. Its Fixture is RecoveryFixture (ExchangeTestSupport.cs),
// which the tests added for Windows use too.
public sealed class VaultRecoveryTests
{
    /// <summary>ERROR_DISK_FULL: the Windows counterpart of <c>POSIXError(.ENOSPC)</c>.</summary>
    private const int ErrorDiskFull = 112;

    [Fact]
    public void TestRestoreKeepsOriginalKeyFilesAndInboxThenReopensNormally()
    {
        using var f = new RecoveryFixture();
        f.Seed();
        var oldKey = f.Key;
        var oldBytes = Read(f.Store.DocumentURL);
        var result = f.Restore();
        Assert.Same(oldKey, f.Key);
        Assert.Equal(0, f.Creates);
        Assert.Equal(0, f.Deletes);
        Assert.Equal(2, result.PreservedDirectories.Count);
        var previous = new VaultStore(result.PreservedDirectories[0]);
        Assert.Equal(oldBytes, Read(previous.DocumentURL));
        Assert.Equal("pending inbox bytes"u8.ToArray(), Read(Path.Combine(result.PreservedDirectories[1], "pending.txt")));
        Assert.False(Directory.Exists(f.Inbox));
        var reopened = new VaultStorage(f.Store).Open(f.Load, f.Create);
        using var reopenedKey = reopened.Key;
        Assert.Equal("recovered", reopened.Document.Accounts.First?.Password);
        Assert.Equal(new HistoryDocument(), reopened.History);
        var attachment = reopened.Document.Accounts.First?.Attachments.First;
        Assert.NotNull(attachment);
        Assert.Equal("proof"u8.ToArray(), f.Store.LoadAttachment(attachment.Id, reopened.Key));
    }

    [Fact]
    public void TestRestoreWorksWithMissingKeyOrMissingFolder()
    {
        foreach (var missingKey in new[] { false, true })
        {
            using var f = new RecoveryFixture();
            f.Seed();
            if (missingKey) f.Key = null;
            else Directory.Delete(f.Store.Directory, recursive: true);
            _ = f.Restore();
            Assert.Equal("restored", f.Store.Load(f.Key!).Accounts.First?.Login);
            Assert.Equal(missingKey ? 1 : 0, f.Creates);
            Assert.Equal(0, f.Deletes);
        }
    }

    [Fact]
    public void TestFailedStagingLeavesCurrentVaultAndInboxUntouched()
    {
        using var f = new RecoveryFixture();
        f.Seed();
        var before = Read(f.Store.DocumentURL);
        var recovery = f.Recovery;
        recovery.MakeStore = directory =>
        {
            var store = new VaultStore(directory);
            store.FileWriter.Synchronize = _ => throw new PlatformException("FlushFileBuffers", ErrorDiskFull);
            return store;
        };
        _ = Assert.ThrowsAny<Exception>(() => recovery.Restore(f.Archive(), f.Load, f.Create));
        Assert.Equal(before, Read(f.Store.DocumentURL));
        Assert.True(File.Exists(Path.Combine(f.Inbox, "pending.txt")));
        Assert.Equal(["Accounts", "Vault"], Names(f.Root));
    }

    [Fact]
    public void TestInstallFailureRestoresInboxAndPreservesOriginalVault()
    {
        using var f = new RecoveryFixture();
        f.Seed();
        var before = Read(f.Store.DocumentURL);
        var recovery = f.Recovery;
        var move = recovery.Move;
        recovery.Move = (from, to, swap) =>
        {
            if (to == f.Store.Directory) throw IoError();
            move(from, to, swap);
        };
        _ = Assert.Throws<PlatformException>(() => recovery.Restore(f.Archive(), f.Load, f.Create));
        Assert.Equal(before, Read(f.Store.DocumentURL));
        Assert.True(File.Exists(Path.Combine(f.Inbox, "pending.txt")));
    }

    [Fact]
    public void TestFailureAfterSwapRollsBackOriginalDirectory()
    {
        using var f = new RecoveryFixture();
        f.Seed(inbox: false);
        var before = Read(f.Store.DocumentURL);
        var recovery = f.Recovery;
        var synchronize = recovery.Synchronize;
        var calls = 0;
        recovery.Synchronize = directory =>
        {
            calls += 1;
            if (calls == 1) throw IoError();
            synchronize(directory);
        };
        _ = Assert.Throws<PlatformException>(() => recovery.Restore(f.Archive(), f.Load, f.Create));
        Assert.Equal(before, Read(f.Store.DocumentURL));
        Assert.Equal(["Vault"], Names(f.Root));
    }

    [Fact]
    public void TestResetHandlesBothMissingKeyAndMissingFolder()
    {
        foreach (var missing in new[] { "key", "folder", "neither" })
        {
            using var f = new RecoveryFixture();
            f.Seed();
            var originalKey = f.Key;
            if (missing == "key") f.Key = null;
            if (missing == "folder") Directory.Delete(f.Store.Directory, recursive: true);
            var result = f.Reset();
            Assert.Equal(1, f.Deletes);
            Assert.Equal(1, f.Creates);
            Assert.NotEqual(originalKey, f.Key);
            Assert.True(f.Store.Load(f.Key!).Accounts.IsEmpty);
            Assert.False(result.PreservedDirectories.IsEmpty);
            Assert.False(Directory.Exists(f.Inbox));
            new VaultStorage(f.Store).Open(f.Load, f.Create).Key.Dispose();
            Assert.Equal(1, f.Creates);
        }
    }

    [Fact]
    public void TestKeyDeletionFailureKeepsFilesAndDoesNotCreateKey()
    {
        using var f = new RecoveryFixture();
        f.Seed();
        var before = Read(f.Store.DocumentURL);
        var key = f.Key;
        // CocoaError(.userCancelled)
        _ = Assert.Throws<OperationCanceledException>(() => f.Recovery.Reset(f.Load, f.Create, () => throw new OperationCanceledException()));
        Assert.Same(key, f.Key);
        Assert.Equal(0, f.Creates);
        Assert.Equal(before, Read(f.Store.DocumentURL));
        Assert.True(Directory.Exists(f.Inbox));
        Assert.Equal(VaultRecoveryError.KeyNotDeleted, Assert.Throws<VaultRecoveryError>(() => f.Recovery.Reset(f.Load, f.Create, () => { })));
        Assert.Equal(before, Read(f.Store.DocumentURL));
    }

    [Fact]
    public void TestResetCreationFailurePreservesOldFilesAndCanBeRetried()
    {
        using var f = new RecoveryFixture();
        f.Seed();
        var originalBytes = Read(f.Store.DocumentURL);
        _ = Assert.Throws<PlatformException>(() => f.Recovery.Reset(f.Load, () => throw IoError(), f.Delete));
        Assert.False(f.Store.Exists);
        var folders = Directory.EnumerateFileSystemEntries(f.Root);
        var oldVault = folders.FirstOrDefault(path => Path.GetFileName(path).StartsWith("Vault Before Recovery", StringComparison.Ordinal));
        Assert.NotNull(oldVault);
        Assert.Equal(originalBytes, Read(Path.Combine(oldVault, "vault.bin")));
        _ = f.Reset();
        Assert.True(f.Store.Load(f.Key!).Accounts.IsEmpty);
    }

    [Fact]
    public void TestUnreadableOrUnverifiedKeyDoesNotReplaceExistingFiles()
    {
        using var f = new RecoveryFixture();
        f.Seed();
        var before = Read(f.Store.DocumentURL);
        _ = Assert.Throws<OperationCanceledException>(() => f.Recovery.Restore(f.Archive(), () => throw new OperationCanceledException(), f.Create));
        Assert.Equal(VaultStorageError.KeyNotSaved,
            Assert.Throws<VaultStorageError>(() => f.Recovery.Restore(f.Archive(), () => null, f.Create)));
        Assert.Equal(before, Read(f.Store.DocumentURL));
    }
}
