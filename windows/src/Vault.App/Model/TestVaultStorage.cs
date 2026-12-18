using System.IO;
using Vault.App.Platform;
using Vault.Core;

namespace Vault.App;

// Port of Sources/VaultApp/TestVaultStorage.swift.

#if DEBUG
/// <summary>
/// Separate, persistent storage for the passwordless test app. No production
/// paths or Credential Manager entries are used by this type.
/// </summary>
public sealed class TestVaultStorage
{
    /// <summary>%LOCALAPPDATA%\Vault Test.</summary>
    public static string DefaultRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Vault Test");

    public TestVaultStorage(string root)
    {
        Root = root ?? throw new ArgumentNullException(nameof(root));
    }

    public string Root { get; }

    public VaultStore Store => new(Path.Combine(Root, "Store"));

    public string AccountsDirectory => Path.Combine(Root, "Accounts");

    public sealed record Opened(SymmetricKey Key, VaultDocument Document, HistoryDocument History);

    /// <summary>Port of Swift's <c>enum StorageError: LocalizedError</c>.</summary>
    public sealed class StorageError : Exception, IEquatable<StorageError>
    {
        public enum Case { MissingKey, MissingDocument, InvalidKey, KeyNotSaved, Keychain }

        public Case Kind { get; }

        /// <summary>The payload of <see cref="Case.Keychain"/>: the status of the failed Credential Manager call.</summary>
        public int Status { get; }

        private StorageError(Case kind, int status = 0)
        {
            Kind = kind;
            Status = status;
        }

        public static StorageError MissingKey => new(Case.MissingKey);
        public static StorageError MissingDocument => new(Case.MissingDocument);
        public static StorageError InvalidKey => new(Case.InvalidKey);
        public static StorageError KeyNotSaved => new(Case.KeyNotSaved);
        public static StorageError Keychain(int status) => new(Case.Keychain, status);

        public override string Message => Kind switch
        {
            Case.MissingKey => "Vault Test data exists, but its Windows Credential Manager key is unavailable. Existing files were kept.",
            Case.MissingDocument => "The Vault Test document is missing, but other saved data exists. Existing files were kept.",
            Case.InvalidKey => "The Vault Test Windows Credential Manager key is invalid. Existing files were kept.",
            Case.KeyNotSaved => "Vault Test could not verify its saved Windows Credential Manager key. No new vault was created.",
            _ => new KeychainError(Status).Message,
        };

        public bool Equals(StorageError? other) => other is not null && other.Kind == Kind && other.Status == Status;
        public override bool Equals(object? obj) => Equals(obj as StorageError);
        public override int GetHashCode() => HashCode.Combine(Kind, Status);
    }

    /// <summary>
    /// Opens the test vault, creating it when nothing is stored yet. Null delegates mean
    /// <see cref="TestVaultKeychain.Load"/> and <see cref="TestVaultKeychain.Create"/> (Swift's default arguments).
    /// </summary>
    /// <remarks>
    /// Keys, as in <see cref="VaultStorage.Open"/>: this method owns every key the two functions return to
    /// it. On success exactly one is handed out (<see cref="Opened.Key"/>) and any other is erased; when the
    /// method throws, all of them are erased. A caller that keeps a key of its own returns a copy.
    /// </remarks>
    public Opened Open(Func<SymmetricKey?>? loadKey = null, Func<SymmetricKey>? createKey = null)
    {
        loadKey ??= TestVaultKeychain.Load;
        createKey ??= TestVaultKeychain.Create;
        var store = Store;
        // Throws when the folder exists but cannot be listed: then nothing is known about it, and no key is made.
        var hasStoredFiles = VaultStore.FileExists(store.Directory) && Directory.EnumerateFileSystemEntries(store.Directory).Any();
        // Every key the two functions have returned so far (see the remarks).
        var received = new List<SymmetricKey>(3);
        try
        {
            SymmetricKey key;
            if (loadKey() is { } existing)
            {
                received.Add(existing);
                key = existing;
            }
            else
            {
                if (hasStoredFiles) throw StorageError.MissingKey;
                var created = createKey();
                received.Add(created);
                var saved = loadKey();
                if (saved is not null) received.Add(saved);
                if (saved is null || !saved.Equals(created)) throw StorageError.KeyNotSaved;
                key = saved;
            }
            if (key.BitCount != 256) throw StorageError.InvalidKey;
            Opened opened;
            if (store.Exists)
            {
                // Load both before constructing an unlocked model. Never replace a
                // file that could not be read or decrypted with an empty document.
                opened = new Opened(key, store.Load(key), store.LoadHistory(key));
            }
            else
            {
                if (hasStoredFiles) throw StorageError.MissingDocument;
                // Mode 0700: each folder that is created here belongs to the user alone.
                AtomicFileWriter.CreateDirectory(Root);
                var document = new VaultDocument();
                store.Save(document, key);
                opened = new Opened(key, store.Load(key), new HistoryDocument());
            }
            _ = received.RemoveAll(candidate => ReferenceEquals(candidate, key));
            return opened;
        }
        finally
        {
            foreach (var unused in received) unused.Dispose();
        }
    }
}

/// <summary>The test app's own key in Windows Credential Manager, without a user-presence prompt.</summary>
public static class TestVaultKeychain
{
    public const string Service = "local.vault.testing";
    public const string Account = "persistent-master-key";

    /// <summary>The Credential Manager entry: a <see cref="KeychainKey"/> for <see cref="Service"/> and <see cref="Account"/>.</summary>
    public static KeychainKey Identity => new(Service, Account);

    public static VaultRecoveryKeys RecoveryKeys => new(
        load: () => Load() is { } key ? (key, KeyProtection.LoginKeychain) : null,
        create: () => (Create(), KeyProtection.LoginKeychain),
        delete: Delete);

    public static void Delete() => Delete(KeychainClient.Live, AppInfo.Current.IsTestApp);

    /// <summary><see cref="Delete()"/> against the given store, for tests.</summary>
    internal static void Delete(KeychainClient client, bool isTestApp)
    {
        // Swift: precondition(Bundle.main.bundleIdentifier == "local.vault.testing")
        if (!isTestApp) throw new InvalidOperationException("Only the Vault Test app deletes the test key.");
        try { Identity.Delete(client); }
        catch (KeychainError error) { throw TestVaultStorage.StorageError.Keychain(error.Status); }
    }

    /// <summary>The caller owns the returned key and disposes it when done.</summary>
    public static SymmetricKey? Load() => Load(KeychainClient.Live);

    /// <summary><see cref="Load()"/> against the given store, for tests.</summary>
    internal static SymmetricKey? Load(KeychainClient client)
    {
        try
        {
            return Identity.Load(null, client) is { } stored ? stored.Key : null;
        }
        catch (KeychainError error)
        {
            throw TestVaultStorage.StorageError.Keychain(error.Status);
        }
        catch (VaultStorageError error) when (error.Kind == VaultStorageError.Case.InvalidKey)
        {
            // Swift: the stored data is not 32 bytes.
            throw TestVaultStorage.StorageError.InvalidKey;
        }
    }

    public static SymmetricKey Create() => Create(KeychainClient.Live);

    /// <summary><see cref="Create()"/> against the given store, for tests.</summary>
    internal static SymmetricKey Create(KeychainClient client)
    {
        var key = SymmetricKey.Generate(256);
        // A plain Credential Manager entry keeps the test app passwordless. The normal
        // Vault's key and unlock policy are not involved. An entry that already exists is
        // never replaced (SecItemAdd): that is the status "duplicate item".
        var item = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            [SecItem.Class] = SecItem.ClassGenericPassword,
            [SecItem.AttrService] = Service,
            [SecItem.AttrAccount] = Account,
            [SecItem.AttrLabel] = "Vault Test encryption key",
            [SecItem.AttrAccessible] = SecItem.AttrAccessibleWhenUnlockedThisDeviceOnly,
            [SecItem.ValueData] = key,
        };
        var status = client.Add(item);
        if (status != KeychainStatus.Success)
        {
            key.Dispose();
            throw TestVaultStorage.StorageError.Keychain(status);
        }
        return key;
    }
}
#endif
