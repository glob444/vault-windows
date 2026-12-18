using System.IO;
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
    public static string DefaultRoot => throw new NotImplementedException();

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
    public Opened Open(Func<SymmetricKey?>? loadKey = null, Func<SymmetricKey>? createKey = null) =>
        throw new NotImplementedException();
}

/// <summary>The test app's own key in Windows Credential Manager, without a user-presence prompt.</summary>
public static class TestVaultKeychain
{
    public const string Service = "local.vault.testing";
    public const string Account = "persistent-master-key";

    /// <summary>The Credential Manager entry: a <see cref="KeychainKey"/> for <see cref="Service"/> and <see cref="Account"/>.</summary>
    public static KeychainKey Identity => throw new NotImplementedException();

    public static VaultRecoveryKeys RecoveryKeys => throw new NotImplementedException();

    public static void Delete() => throw new NotImplementedException();

    public static SymmetricKey? Load() => throw new NotImplementedException();

    public static SymmetricKey Create() => throw new NotImplementedException();
}
#endif
