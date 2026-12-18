using Vault.Core;
using static Vault.Core.Tests.StorageTestSupport;

namespace Vault.Core.Tests;

// Port of Tests/VaultCoreTests/VaultStorageTests.swift.
public sealed class VaultStorageTests
{
    private sealed class Fixture : IDisposable
    {
        private readonly TempDirectory folder = new();
        public string Root { get; }
        public VaultStore Store => new(Root);
        public SymmetricKey? SavedKey;
        public int Creates;

        // As in Swift, the store's folder does not exist until the first save.
        public Fixture() { Root = folder.File("vault-startup-" + Guid.NewGuid().UuidString()); }

        // A Swift SymmetricKey is a value: what load and create return are copies of savedKey.
        // Here that has to be spelled out, because VaultStorage.Open erases the keys it does not hand out.
        public (SymmetricKey Key, KeyProtection Protection)? Load() =>
            SavedKey is { } key ? (new SymmetricKey(key.Span), KeyProtection.LoginKeychain) : null;

        public (SymmetricKey Key, KeyProtection Protection) Create()
        {
            Creates += 1;
            var key = SymmetricKey.Generate();
            SavedKey = key;
            return (new SymmetricKey(key.Span), KeyProtection.LoginKeychain);
        }

        public VaultStorage.Opened Open() => new VaultStorage(Store).Open(Load, Create);

        public void Dispose() => folder.Dispose();
    }

    [Fact]
    public void TestFirstLaunchAndReopenKeepSameKeyAndData()
    {
        using var f = new Fixture();
        var first = f.Open();
        var account = new Account { DisplayName = "Fixture", Login = "fixture", Password = "saved-password" };
        f.Store.Save(new VaultDocument { Accounts = [account] }, first.Key);
        var bytes = Read(f.Store.DocumentURL);
        var next = f.Open();
        Assert.Equal(first.Key, next.Key);
        Assert.Equal(account.Password, next.Document.Accounts.First?.Password);
        Assert.Equal(new HistoryDocument(), next.History);
        Assert.Equal(1, f.Creates);
        Assert.Equal(bytes, Read(f.Store.DocumentURL));
    }

    [Fact]
    public void TestMissingKeyNeverCreatesReplacement()
    {
        using var f = new Fixture();
        _ = f.Open();
        var bytes = Read(f.Store.DocumentURL);
        f.SavedKey = null;
        Assert.Equal(VaultStorageError.MissingKey, Assert.Throws<VaultStorageError>(() => f.Open()));
        Assert.Equal(1, f.Creates);
        Assert.Null(f.SavedKey);
        Assert.Equal(bytes, Read(f.Store.DocumentURL));
    }

    [Fact]
    public void TestMissingDocumentPreservesHistoryBackupsAttachmentsAndKey()
    {
        foreach (var survivor in new[] { "history.bin", "backups/vault-prior.bin", "attachments/blob.bin", ".interrupted.tmp" })
        {
            using var f = new Fixture();
            var first = f.Open();
            var surviving = Path.Combine(f.Root, survivor.Replace('/', Path.DirectorySeparatorChar));
            _ = Directory.CreateDirectory(Path.GetDirectoryName(surviving)!);
            var bytes = Read(f.Store.DocumentURL);
            Write(surviving, bytes);
            File.Delete(f.Store.DocumentURL);
            foreach (var keyPresent in new[] { true, false })
            {
                f.SavedKey = keyPresent ? first.Key : null;
                // Swift asserts only that it throws; it is this error in both rounds.
                Assert.Equal(VaultStorageError.MissingDocument, Assert.Throws<VaultStorageError>(() => f.Open()));
                Assert.Equal(1, f.Creates);
                Assert.False(f.Store.Exists);
                Assert.Equal(bytes, Read(surviving));
            }
        }
    }

    [Fact]
    public void TestSurvivingKeyAlonePreventsSilentReset()
    {
        using var f = new Fixture();
        _ = f.Open();
        Directory.Delete(f.Root, recursive: true);
        Assert.Equal(VaultStorageError.MissingDocument, Assert.Throws<VaultStorageError>(() => f.Open()));
        Assert.False(f.Store.Exists);
        Assert.Equal(1, f.Creates);
    }

    [Fact]
    public void TestDocumentRemovedDuringKeychainPromptIsNotRecreated()
    {
        using var f = new Fixture();
        _ = f.Open();
        _ = Assert.Throws<FileNotFoundException>(() => new VaultStorage(f.Store).Open(loadKey: () =>
        {
            File.Delete(f.Store.DocumentURL);
            return f.Load();
        }, createKey: f.Create));
        Assert.False(f.Store.Exists);
        Assert.Equal(1, f.Creates);
    }

    [Fact]
    public void TestUnreadableStoreDoesNotCreateKey()
    {
        using var f = new Fixture();
        Write(f.Root, "not a directory"u8);
        _ = Assert.ThrowsAny<IOException>(() => f.Open());
        Assert.Equal(0, f.Creates);
    }

    [Fact]
    public void TestNewKeyMustBeVerifiedBeforeDocumentCreation()
    {
        using var f = new Fixture();
        var storage = new VaultStorage(f.Store);
        Assert.Equal(VaultStorageError.KeyNotSaved, Assert.Throws<VaultStorageError>(() =>
            storage.Open(loadKey: () => null, createKey: () => (SymmetricKey.Generate(), KeyProtection.UserPresence))));
        var reads = 0;
        Assert.Equal(VaultStorageError.KeyNotSaved, Assert.Throws<VaultStorageError>(() => storage.Open(loadKey: () =>
        {
            reads += 1;
            return reads == 1 ? null : (SymmetricKey.Generate(), KeyProtection.LoginKeychain);
        }, createKey: f.Create)));
        Assert.False(f.Store.Exists);
    }

    [Fact]
    public void TestKeychainFailureAndInvalidKeyCannotOverwriteVault()
    {
        using var f = new Fixture();
        _ = f.Open();
        var bytes = Read(f.Store.DocumentURL);
        // Swift: CocoaError(.userCancelled).
        Assert.Equal(KeychainStatus.UserCanceled, Assert.Throws<KeychainError>(() => new VaultStorage(f.Store).Open(
            loadKey: () => throw new KeychainError(KeychainStatus.UserCanceled), createKey: f.Create)).Status);
        f.SavedKey = new SymmetricKey(Enumerable.Repeat((byte)1, 16).ToArray());
        Assert.Equal(VaultStorageError.InvalidKey, Assert.Throws<VaultStorageError>(() => f.Open()));
        f.SavedKey = SymmetricKey.Generate();
        Assert.Equal(VaultStoreError.AuthenticationFailed, Assert.Throws<VaultStoreError>(() => f.Open()));
        Assert.Equal(1, f.Creates);
        Assert.Equal(bytes, Read(f.Store.DocumentURL));
    }

    [Fact]
    public void TestCorruptDocumentOrHistoryNeverResetsFiles()
    {
        foreach (var corruptHistory in new[] { false, true })
        {
            using var f = new Fixture();
            _ = f.Open();
            var url = corruptHistory ? f.Store.HistoryURL : f.Store.DocumentURL;
            var broken = "truncated encrypted file"u8.ToArray();
            Write(url, broken);
            var documentBytes = Read(f.Store.DocumentURL);
            // Swift asserts only that it throws; 24 bytes are too few for a Vault file.
            Assert.Equal(VaultStoreError.TooShort, Assert.Throws<VaultStoreError>(() => f.Open()));
            Assert.Equal(broken, Read(url));
            Assert.Equal(documentBytes, Read(f.Store.DocumentURL));
            Assert.Equal(1, f.Creates);
        }
    }
}
