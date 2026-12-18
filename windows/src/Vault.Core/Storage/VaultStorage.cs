namespace Vault.Core;

// Port of Sources/VaultCore/VaultStorage.swift.

/// <summary>Port of Swift's <c>enum VaultStorageError: Error, LocalizedError, Equatable</c>.</summary>
public sealed class VaultStorageError : Exception, IEquatable<VaultStorageError>
{
    public enum Case { MissingKey, MissingDocument, InvalidKey, KeyNotSaved }

    public Case Kind { get; }

    private VaultStorageError(Case kind) { Kind = kind; }

    public static VaultStorageError MissingKey => new(Case.MissingKey);
    public static VaultStorageError MissingDocument => new(Case.MissingDocument);
    public static VaultStorageError InvalidKey => new(Case.InvalidKey);
    public static VaultStorageError KeyNotSaved => new(Case.KeyNotSaved);

    /// <summary>Swift's <c>errorDescription</c>, with "Keychain" worded as "Windows Credential Manager".</summary>
    public override string Message => Kind switch
    {
        Case.MissingKey =>
            "Saved Vault data exists, but its master key is missing from Windows Credential Manager. No replacement key was created. Choose Recover or reset to restore a passphrase-protected .vaultexport archive, or restore the original Windows Credential Manager.",
        Case.MissingDocument =>
            "vault.bin is missing, but an existing master key or saved Vault data remains. No empty vault was created. Choose Recover or reset to restore a .vaultexport archive or deliberately start a new vault. You can also restore vault.bin from a backup with its original Windows Credential Manager.",
        Case.InvalidKey =>
            "The Vault master key is invalid. Existing files and Windows Credential Manager items were kept.",
        _ =>
            "Vault could not verify its new master key in Windows Credential Manager. No new vault was created.",
    };

    public bool Equals(VaultStorageError? other) => other is not null && other.Kind == Kind;
    public override bool Equals(object? obj) => Equals(obj as VaultStorageError);
    public override int GetHashCode() => (int)Kind;
    public static bool operator ==(VaultStorageError? left, VaultStorageError? right) => left is null ? right is null : left.Equals(right);
    public static bool operator !=(VaultStorageError? left, VaultStorageError? right) => !(left == right);
}

/// <summary>
/// Production startup, kept separate from authentication and UI so every failure
/// path can be exercised without touching the user's Credential Manager entry or saved vault.
/// </summary>
public sealed class VaultStorage
{
    public VaultStore Store { get; }

    public VaultStorage(VaultStore store) { Store = store; }

    public sealed class Opened
    {
        public SymmetricKey Key { get; }
        public KeyProtection Protection { get; }
        public VaultDocument Document { get; }
        public HistoryDocument History { get; }

        internal Opened(SymmetricKey key, KeyProtection protection, VaultDocument document, HistoryDocument history)
        {
            Key = key;
            Protection = protection;
            Document = document;
            History = history;
        }
    }

    /// <remarks>
    /// Keys: a Swift <c>SymmetricKey</c> erases itself when the last copy goes out of scope; a key
    /// object here has to be told. So this method owns every key that <paramref name="loadKey"/>
    /// and <paramref name="createKey"/> return to it. On success exactly one of them is handed out
    /// (<see cref="Opened.Key"/>, for the caller to dispose when the vault is locked) and any other
    /// is erased; when the method throws, all of them are erased. A caller that wants to keep a
    /// key of its own (a test double, for example) returns a copy, as a Swift value would be.
    /// </remarks>
    public Opened Open(Func<(SymmetricKey Key, KeyProtection Protection)?> loadKey,
                       Func<(SymmetricKey Key, KeyProtection Protection)> createKey)
    {
        // A throwing directory read distinguishes a missing directory from one
        // we cannot inspect. Include hidden/temp files and incomplete restores.
        bool hasStoredFiles;
        try
        {
            hasStoredFiles = Directory.EnumerateFileSystemEntries(Store.Directory).Any();
        }
        catch (DirectoryNotFoundException) when (IsNoSuchFile(Store.Directory))
        {
            hasStoredFiles = false;
        }
        var hasDocument = Store.Exists;
        // Every key the two functions have returned so far (see the remarks).
        var received = new List<SymmetricKey>(3);
        try
        {
            var existing = loadKey();
            if (existing is { } loaded) received.Add(loaded.Key);
            if (!(hasDocument || (!hasStoredFiles && existing is null)))
            {
                throw VaultStorageError.MissingDocument;
            }

            SymmetricKey key;
            KeyProtection protection;
            if (existing is { } found)
            {
                (key, protection) = found;
            }
            else
            {
                if (hasStoredFiles || hasDocument) throw VaultStorageError.MissingKey;
                var created = createKey();
                received.Add(created.Key);
                var reread = loadKey();
                if (reread is { } read) received.Add(read.Key);
                if (reread is not { } saved || !saved.Key.Equals(created.Key) || saved.Protection != created.Protection)
                {
                    throw VaultStorageError.KeyNotSaved;
                }
                (key, protection) = saved;
            }
            if (key.BitCount != 256) throw VaultStorageError.InvalidKey;
            // Do not turn a document removed during the Credential Manager prompt into a new
            // vault. If it existed at the start, the load below must still succeed.
            if (!hasDocument) Store.Save(new VaultDocument(), key);
            // Publish nothing until both encrypted files have been authenticated.
            var document = Store.Load(key);
            var history = Store.LoadHistory(key);
            var opened = new Opened(key, protection, document, history);
            _ = received.RemoveAll(candidate => ReferenceEquals(candidate, key));
            return opened;
        }
        finally
        {
            foreach (var unused in received) unused.Dispose();
        }
    }

    /// <summary>
    /// Swift catches <c>CocoaError.fileReadNoSuchFile</c> only: the folder, or a folder on the way
    /// to it, does not exist (ENOENT). Windows reports "path not found" also when something on the
    /// way is a file (ENOTDIR on the Mac, which Swift does not catch): that store cannot be
    /// inspected, and no key may be created for it.
    /// </summary>
    private static bool IsNoSuchFile(string directory)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        // Something has the name after all: it is there, but could not be listed.
        if (Directory.Exists(full) || File.Exists(full)) return false;
        for (var current = Path.GetDirectoryName(full); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
        {
            if (Directory.Exists(current)) return true;
            if (File.Exists(current)) return false;
        }
        return true;
    }
}
