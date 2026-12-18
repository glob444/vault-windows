using Vault.Core;
using static Vault.Core.Tests.StorageTestSupport;

namespace Vault.Core.Tests;

/// <summary>
/// What <see cref="VaultStorage.Open"/> does with the key objects it is given. A Swift key erases
/// itself when it goes out of scope; here every key that is not handed out has to be erased by hand.
/// </summary>
public sealed class StorageStartupKeyTests
{
    private static bool IsErased(SymmetricKey key)
    {
        try
        {
            _ = key.Span.Length;
            return false;
        }
        catch (ObjectDisposedException)
        {
            return true;
        }
    }

    /// <summary>A key store that, like the real one, answers every question with a new key object, and remembers them all.</summary>
    private sealed class Keys
    {
        public SymmetricKey? Saved;
        public readonly List<SymmetricKey> Returned = [];

        public (SymmetricKey Key, KeyProtection Protection)? Load()
        {
            if (Saved is null) return null;
            var copy = new SymmetricKey(Saved.Span);
            Returned.Add(copy);
            return (copy, KeyProtection.LoginKeychain);
        }

        public (SymmetricKey Key, KeyProtection Protection) Create()
        {
            Saved = SymmetricKey.Generate();
            var copy = new SymmetricKey(Saved.Span);
            Returned.Add(copy);
            return (copy, KeyProtection.LoginKeychain);
        }
    }

    [Fact]
    public void OnFirstLaunchTheCreatedCopyIsErasedAndTheVerifiedOneIsHandedOut()
    {
        using var folder = new TempDirectory();
        var keys = new Keys();
        var opened = new VaultStorage(new VaultStore(folder.File("store"))).Open(keys.Load, keys.Create);
        // createKey's object, then the one loadKey read back.
        Assert.Equal(2, keys.Returned.Count);
        Assert.True(IsErased(keys.Returned[0]));
        Assert.Same(keys.Returned[1], opened.Key);
        Assert.False(IsErased(opened.Key));
        Assert.Equal(keys.Saved, opened.Key);
        // The store's own key was never the method's to erase.
        Assert.False(IsErased(keys.Saved!));
    }

    [Fact]
    public void OnALaterLaunchTheLoadedKeyIsHandedOut()
    {
        using var folder = new TempDirectory();
        var keys = new Keys();
        var storage = new VaultStorage(new VaultStore(folder.File("store")));
        using var first = storage.Open(keys.Load, keys.Create).Key;
        keys.Returned.Clear();
        var opened = storage.Open(keys.Load, keys.Create);
        Assert.Same(Assert.Single(keys.Returned), opened.Key);
        Assert.False(IsErased(opened.Key));
        Assert.False(IsErased(first));
        Assert.Equal(first, opened.Key);
    }

    [Fact]
    public void AStoreThatAnswersWithOneAndTheSameObjectKeepsIt()
    {
        using var folder = new TempDirectory();
        using var only = SymmetricKey.Generate();
        var created = false;
        var opened = new VaultStorage(new VaultStore(folder.File("store"))).Open(
            () => created ? (only, KeyProtection.LoginKeychain) : null,
            () =>
            {
                created = true;
                return (only, KeyProtection.LoginKeychain);
            });
        Assert.Same(only, opened.Key);
        Assert.False(IsErased(only));
    }

    [Fact]
    public void WhenStartupFailsEveryKeyItWasGivenIsErased()
    {
        // Missing document: a key exists, the folder has other files.
        using (var folder = new TempDirectory())
        {
            var keys = new Keys();
            var store = new VaultStore(folder.File("store"));
            _ = new VaultStorage(store).Open(keys.Load, keys.Create);
            File.Delete(store.DocumentURL);
            Write(Path.Combine(store.Directory, "history.bin"), [1]);
            keys.Returned.Clear();
            Assert.Equal(VaultStorageError.MissingDocument, Assert.Throws<VaultStorageError>(() => new VaultStorage(store).Open(keys.Load, keys.Create)));
            Assert.True(IsErased(Assert.Single(keys.Returned)));
        }
        // The new key does not read back as it was made.
        using (var folder = new TempDirectory())
        {
            var made = SymmetricKey.Generate();
            var other = SymmetricKey.Generate();
            var reads = 0;
            Assert.Equal(VaultStorageError.KeyNotSaved, Assert.Throws<VaultStorageError>(() => new VaultStorage(new VaultStore(folder.File("store"))).Open(
                () => ++reads == 1 ? null : (other, KeyProtection.LoginKeychain), () => (made, KeyProtection.LoginKeychain))));
            Assert.True(IsErased(made));
            Assert.True(IsErased(other));
        }
        // The new key cannot be read back at all.
        using (var folder = new TempDirectory())
        {
            var made = SymmetricKey.Generate();
            var reads = 0;
            Assert.Equal(KeychainStatus.NotAvailable, Assert.Throws<KeychainError>(() => new VaultStorage(new VaultStore(folder.File("store"))).Open(
                () => ++reads == 1 ? null : throw new KeychainError(KeychainStatus.NotAvailable), () => (made, KeyProtection.LoginKeychain))).Status);
            Assert.True(IsErased(made));
        }
        // A key of the wrong size.
        using (var folder = new TempDirectory())
        {
            var keys = new Keys();
            var store = new VaultStore(folder.File("store"));
            _ = new VaultStorage(store).Open(keys.Load, keys.Create);
            var half = new SymmetricKey(new byte[16]);
            Assert.Equal(VaultStorageError.InvalidKey, Assert.Throws<VaultStorageError>(() => new VaultStorage(store).Open(() => (half, KeyProtection.LoginKeychain), keys.Create)));
            Assert.True(IsErased(half));
        }
        // The wrong key, and a vault that cannot be read.
        using (var folder = new TempDirectory())
        {
            var keys = new Keys();
            var store = new VaultStore(folder.File("store"));
            _ = new VaultStorage(store).Open(keys.Load, keys.Create);
            var wrong = SymmetricKey.Generate();
            Assert.Equal(VaultStoreError.AuthenticationFailed, Assert.Throws<VaultStoreError>(() => new VaultStorage(store).Open(() => (wrong, KeyProtection.LoginKeychain), keys.Create)));
            Assert.True(IsErased(wrong));
            Write(store.DocumentURL, "truncated"u8);
            keys.Returned.Clear();
            Assert.Equal(VaultStoreError.TooShort, Assert.Throws<VaultStoreError>(() => new VaultStorage(store).Open(keys.Load, keys.Create)));
            Assert.True(IsErased(Assert.Single(keys.Returned)));
        }
        // The first vault cannot be written.
        using (var folder = new TempDirectory())
        {
            var keys = new Keys();
            var store = new VaultStore(folder.File("store"));
            store.FileWriter.Read = _ => [];
            var storage = new VaultStorage(store);
            Assert.Equal(VaultStoreError.WriteVerificationFailed, Assert.Throws<VaultStoreError>(() => storage.Open(keys.Load, keys.Create)));
            Assert.Equal(2, keys.Returned.Count);
            Assert.All(keys.Returned, key => Assert.True(IsErased(key)));
            Assert.False(store.Exists);
        }
    }
}
