import Foundation
import CryptoKit
import Security
import LocalAuthentication

public enum KeyProtection: String, Sendable {
    /// Keychain item guarded by an access-control list: reading it requires Touch ID or the password.
    case userPresence
    /// Plain login-keychain item; Vault gates access with its own Touch ID prompt.
    case loginKeychain
}

public struct KeychainError: Error, LocalizedError {
    public let status: OSStatus
    public var errorDescription: String? {
        (SecCopyErrorMessageString(status, nil) as String?) ?? "Keychain error \(status)"
    }
}

/// Injectable Security calls; tests never query or mutate the real master key.
struct KeychainClient {
    var copy: ([String: Any]) -> (OSStatus, [String: Any]?)
    var add: ([String: Any]) -> OSStatus
    var delete: ([String: Any]) -> OSStatus

    static let live = KeychainClient(copy: { query in
        var result: CFTypeRef?
        let status = SecItemCopyMatching(query as CFDictionary, &result)
        return (status, result as? [String: Any])
    }, add: { SecItemAdd($0 as CFDictionary, nil) }, delete: { SecItemDelete($0 as CFDictionary) })
}

/// A namespaced 256-bit Keychain key. Defaults preserve Vault's existing identity.
public struct KeychainKey: Sendable {
    public static let defaultService = "local.vault"
    public static let defaultAccount = "master-key"
    public let service: String
    public let account: String

    public init(service: String = KeychainKey.defaultService, account: String = KeychainKey.defaultAccount) {
        self.service = service; self.account = account
    }

    /// Returns the key if one exists. Passing an authenticated `LAContext` avoids a second prompt.
    public func load(context: LAContext? = nil) throws -> (SymmetricKey, KeyProtection)? {
        try load(context: context, client: .live)
    }

    private func identity(dataProtection: Bool) -> [String: Any] {
        [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: service,
            kSecAttrAccount as String: account,
            kSecUseDataProtectionKeychain as String: dataProtection,
        ]
    }

    func load(context: LAContext? = nil, client: KeychainClient) throws -> (SymmetricKey, KeyProtection)? {
        // Preserve the existing login-Keychain installation. If absent, query
        // the same data-protection store used by access-controlled creation.
        for dataProtection in [false, true] {
            var query = identity(dataProtection: dataProtection)
            query[kSecReturnData as String] = true
            query[kSecReturnAttributes as String] = true
            query[kSecMatchLimit as String] = kSecMatchLimitOne
            if let context { query[kSecUseAuthenticationContext as String] = context }
            let (status, dict) = client.copy(query)
            if status == errSecItemNotFound { continue }
            if dataProtection && unavailableDataProtection(status) { continue }
            guard status == errSecSuccess else { throw KeychainError(status: status) }
            guard let dict, let data = dict[kSecValueData as String] as? Data, data.count == 32 else {
                throw VaultStorageError.invalidKey
            }
            let protection: KeyProtection = dict[kSecAttrAccessControl as String] != nil ? .userPresence : .loginKeychain
            return (SymmetricKey(data: data), protection)
        }
        return nil
    }

    private func unavailableDataProtection(_ status: OSStatus) -> Bool {
        status == errSecMissingEntitlement || status == errSecUnimplemented
    }

    /// Creates a fresh key. Tries the access-controlled (Touch ID) form first; falls back to a
    /// plain login-keychain item when the app's signature does not permit that (ad hoc builds).
    public func create(context: LAContext? = nil) throws -> (SymmetricKey, KeyProtection) {
        try create(context: context, client: .live)
    }

    func create(context: LAContext? = nil, client: KeychainClient) throws -> (SymmetricKey, KeyProtection) {
        // Never create a second key in the other store, even if called outside
        // startup or after a previous initialization failed partway through.
        if let existing = try load(context: context, client: client) { return existing }
        let key = SymmetricKey(size: .bits256)
        let keyData = key.withUnsafeBytes { Data($0) }
        var base = identity(dataProtection: false)
        base[kSecAttrLabel as String] = service == Self.defaultService && account == Self.defaultAccount ? "Vault master key" : "\(service) / \(account)"
        base[kSecValueData as String] = keyData
        if let context { base[kSecUseAuthenticationContext as String] = context }

        var cfError: Unmanaged<CFError>?
        if let access = SecAccessControlCreateWithFlags(nil, kSecAttrAccessibleWhenUnlockedThisDeviceOnly, [.userPresence], &cfError) {
            var protected = base
            protected[kSecAttrAccessControl as String] = access
            protected[kSecUseDataProtectionKeychain as String] = true
            let status = client.add(protected)
            if status == errSecSuccess { return (key, .userPresence) }
            // Cancellation, locked Keychain, and duplicate items are failures,
            // never reasons to silently store a different or weaker key.
            guard unavailableDataProtection(status) else { throw KeychainError(status: status) }
        } else {
            if let cfError { throw cfError.takeRetainedValue() as Error }
            throw KeychainError(status: errSecParam)
        }
        base[kSecAttrAccessible as String] = kSecAttrAccessibleWhenUnlockedThisDeviceOnly
        let status = client.add(base)
        guard status == errSecSuccess else { throw KeychainError(status: status) }
        return (key, .loginKeychain)
    }

    /// Removes the key. Only for tests and for a deliberate "erase vault" action.
    public func delete() throws {
        try delete(client: .live)
    }

    func delete(client: KeychainClient) throws {
        for dataProtection in [true, false] {
            let status = client.delete(identity(dataProtection: dataProtection))
            if dataProtection && unavailableDataProtection(status) { continue }
            guard status == errSecSuccess || status == errSecItemNotFound else { throw KeychainError(status: status) }
        }
    }

    // Source-compatible entry points keep Vault's existing callers on its own key.
    public static func load(context: LAContext? = nil) throws -> (SymmetricKey, KeyProtection)? {
        try Self().load(context: context)
    }
    public static func create(context: LAContext? = nil) throws -> (SymmetricKey, KeyProtection) {
        try Self().create(context: context)
    }
    public static func delete() throws { try Self().delete() }

    static func load(context: LAContext? = nil, client: KeychainClient) throws -> (SymmetricKey, KeyProtection)? {
        try Self().load(context: context, client: client)
    }
    static func create(context: LAContext? = nil, client: KeychainClient) throws -> (SymmetricKey, KeyProtection) {
        try Self().create(context: context, client: client)
    }
    static func delete(client: KeychainClient) throws { try Self().delete(client: client) }
}
