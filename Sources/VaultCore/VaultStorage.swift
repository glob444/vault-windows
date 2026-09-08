import Foundation
import CryptoKit

public enum VaultStorageError: Error, LocalizedError, Equatable {
    case missingKey, missingDocument, invalidKey, keyNotSaved

    public var errorDescription: String? {
        switch self {
        case .missingKey:
            return "Saved Vault data exists, but its master key is missing from Keychain. No replacement key was created. Choose Recover or reset to restore a passphrase-protected .vaultexport archive, or restore the original Keychain."
        case .missingDocument:
            return "vault.bin is missing, but an existing master key or saved Vault data remains. No empty vault was created. Choose Recover or reset to restore a .vaultexport archive or deliberately start a new vault. You can also restore vault.bin from a backup with its original Keychain."
        case .invalidKey:
            return "The Vault master key is invalid. Existing files and Keychain items were kept."
        case .keyNotSaved:
            return "Vault could not verify its new master key in Keychain. No new vault was created."
        }
    }
}

/// Production startup, kept separate from authentication and UI so every failure
/// path can be exercised without touching the user's Keychain or saved vault.
public struct VaultStorage {
    public let store: VaultStore

    public init(store: VaultStore) { self.store = store }

    public struct Opened {
        public let key: SymmetricKey
        public let protection: KeyProtection
        public let document: VaultDocument
        public let history: HistoryDocument
    }

    public func open(loadKey: () throws -> (SymmetricKey, KeyProtection)?,
                     createKey: () throws -> (SymmetricKey, KeyProtection)) throws -> Opened {
        // A throwing directory read distinguishes a missing directory from one
        // we cannot inspect. Include hidden/temp files and incomplete restores.
        let hasStoredFiles: Bool
        do {
            hasStoredFiles = !(try FileManager.default.contentsOfDirectory(atPath: store.directory.path)).isEmpty
        } catch CocoaError.fileReadNoSuchFile {
            hasStoredFiles = false
        }
        let hasDocument = store.exists
        let existing = try loadKey()
        guard hasDocument || (!hasStoredFiles && existing == nil) else {
            throw VaultStorageError.missingDocument
        }

        let key: SymmetricKey
        let protection: KeyProtection
        if let existing {
            (key, protection) = existing
        } else {
            guard !hasStoredFiles, !hasDocument else { throw VaultStorageError.missingKey }
            let created = try createKey()
            guard let saved = try loadKey(), saved.0 == created.0, saved.1 == created.1 else {
                throw VaultStorageError.keyNotSaved
            }
            (key, protection) = saved
        }
        guard key.bitCount == 256 else { throw VaultStorageError.invalidKey }
        // Do not turn a document removed during the Keychain prompt into a new
        // vault. If it existed at the start, the load below must still succeed.
        if !hasDocument { try store.save(VaultDocument(), key: key) }
        // Publish nothing until both encrypted files have been authenticated.
        return Opened(key: key, protection: protection,
                      document: try store.load(key: key), history: try store.loadHistory(key: key))
    }
}
