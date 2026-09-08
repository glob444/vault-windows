import Foundation
import CryptoKit
import Security
import VaultCore

#if DEBUG
/// Separate, persistent storage for the passwordless test app. No production
/// paths or Keychain queries are used by this type.
struct TestVaultStorage {
    static var defaultRoot: URL {
        FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
            .appendingPathComponent("Vault Test", isDirectory: true)
    }

    let root: URL
    var store: VaultStore { VaultStore(directory: root.appendingPathComponent("Store", isDirectory: true)) }
    var accountsDirectory: URL { root.appendingPathComponent("Accounts", isDirectory: true) }

    struct Opened {
        let key: SymmetricKey
        let document: VaultDocument
        let history: HistoryDocument
    }

    enum StorageError: LocalizedError {
        case missingKey, missingDocument, invalidKey, keyNotSaved
        case keychain(OSStatus)
        var errorDescription: String? {
            switch self {
            case .missingKey: return "Vault Test data exists, but its Keychain key is unavailable. Existing files were kept."
            case .missingDocument: return "The Vault Test document is missing, but other saved data exists. Existing files were kept."
            case .invalidKey: return "The Vault Test Keychain key is invalid. Existing files were kept."
            case .keyNotSaved: return "Vault Test could not verify its saved Keychain key. No new vault was created."
            case .keychain(let status): return (SecCopyErrorMessageString(status, nil) as String?) ?? "Keychain error \(status)"
            }
        }
    }

    func open(loadKey: () throws -> SymmetricKey? = TestVaultKeychain.load,
              createKey: () throws -> SymmetricKey = TestVaultKeychain.create) throws -> Opened {
        let fm = FileManager.default
        let hasStoredFiles = fm.fileExists(atPath: store.directory.path)
            ? !(try fm.contentsOfDirectory(atPath: store.directory.path)).isEmpty : false
        let key: SymmetricKey
        if let existing = try loadKey() {
            key = existing
        } else {
            guard !hasStoredFiles else { throw StorageError.missingKey }
            let created = try createKey()
            guard let saved = try loadKey(), saved == created else { throw StorageError.keyNotSaved }
            key = saved
        }
        guard key.bitCount == 256 else { throw StorageError.invalidKey }
        if store.exists {
            // Load both before constructing an unlocked model. Never replace a
            // file that could not be read or decrypted with an empty document.
            return Opened(key: key, document: try store.load(key: key), history: try store.loadHistory(key: key))
        }
        guard !hasStoredFiles else { throw StorageError.missingDocument }
        try fm.createDirectory(at: root, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
        let document = VaultDocument()
        try store.save(document, key: key)
        return Opened(key: key, document: try store.load(key: key), history: HistoryDocument())
    }
}

enum TestVaultKeychain {
    static let service = "local.vault.testing"
    static let account = "persistent-master-key"

    static var identity: [String: Any] {
        [kSecClass as String: kSecClassGenericPassword,
         kSecAttrService as String: service, kSecAttrAccount as String: account,
         kSecUseDataProtectionKeychain as String: false]
    }

    static var recoveryKeys: VaultRecoveryKeys {
        VaultRecoveryKeys(load: { try load().map { ($0, .loginKeychain) } },
                          create: { (try create(), .loginKeychain) }, delete: { try delete() })
    }

    static func delete() throws {
        precondition(Bundle.main.bundleIdentifier == "local.vault.testing")
        let status = SecItemDelete(identity as CFDictionary)
        guard status == errSecSuccess || status == errSecItemNotFound else { throw TestVaultStorage.StorageError.keychain(status) }
    }

    static func load() throws -> SymmetricKey? {
        let query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: service,
            kSecAttrAccount as String: account,
            kSecReturnData as String: true,
            kSecMatchLimit as String: kSecMatchLimitOne,
        ]
        var result: CFTypeRef?
        let status = SecItemCopyMatching(query as CFDictionary, &result)
        if status == errSecItemNotFound { return nil }
        guard status == errSecSuccess else { throw TestVaultStorage.StorageError.keychain(status) }
        guard let data = result as? Data, data.count == 32 else { throw TestVaultStorage.StorageError.invalidKey }
        return SymmetricKey(data: data)
    }

    static func create() throws -> SymmetricKey {
        let key = SymmetricKey(size: .bits256)
        // A login-Keychain item keeps the test app passwordless. The normal
        // Vault's user-presence key and unlock policy are not involved.
        let item: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: service,
            kSecAttrAccount as String: account,
            kSecAttrLabel as String: "Vault Test encryption key",
            kSecAttrAccessible as String: kSecAttrAccessibleWhenUnlockedThisDeviceOnly,
            kSecValueData as String: key.withUnsafeBytes { Data($0) },
        ]
        let status = SecItemAdd(item as CFDictionary, nil)
        guard status == errSecSuccess else { throw TestVaultStorage.StorageError.keychain(status) }
        return key
    }
}
#endif
