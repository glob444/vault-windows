import Foundation
import CryptoKit
import Security

public enum AssistPurpose: String, Codable, Sendable { case bind, login, guardCode }

public struct AssistBinding: Equatable, Sendable {
    public let accountID: UUID
    public let accountName: String
    public let steamID: String
    public let pageURL: String
    public init(accountID: UUID, accountName: String, steamID: String, pageURL: String) {
        self.accountID = accountID; self.accountName = accountName; self.steamID = steamID; self.pageURL = pageURL
    }
}

public struct AssistGrant: Sendable {
    public let binding: AssistBinding
    public let expiresAt: TimeInterval
}

public enum AssistError: Error, LocalizedError {
    case denied, invalidConfiguration, unavailable
    public var errorDescription: String? {
        switch self {
        case .denied: return "Login assistance expired or was rejected. Reopen this account’s browser from Vault."
        case .invalidConfiguration: return "This account needs a valid Steam login name and SteamID64 for login assistance."
        case .unavailable: return "Unlock Vault and save this account’s password and Steam Guard details first."
        }
    }
}

/// Main-actor callers serialize all reads. Only peppered hashes are retained;
/// recognized tokens are burned BEFORE checking any caller-supplied binding.
public final class LoginAssistTokens {
    private struct Record { let binding: AssistBinding; let purpose: AssistPurpose; let expiresAt: TimeInterval }
    private let now: () -> TimeInterval
    private let pepper: Data
    private var records: [Data: Record] = [:]
    public let extensionOrigin: String
    public let ttl: TimeInterval

    public init(extensionID: String, ttl: TimeInterval = 120, now: @escaping () -> TimeInterval = { ProcessInfo.processInfo.systemUptime }) throws {
        guard extensionID.range(of: "^[a-p]{32}$", options: .regularExpression) != nil, (1...300).contains(ttl) else { throw AssistError.invalidConfiguration }
        self.extensionOrigin = "chrome-extension://" + extensionID
        self.ttl = ttl; self.now = now; self.pepper = try Self.random()
    }
    private static func random() throws -> Data {
        var bytes = [UInt8](repeating: 0, count: 32)
        guard SecRandomCopyBytes(kSecRandomDefault, bytes.count, &bytes) == errSecSuccess else { throw AssistError.unavailable }
        return Data(bytes)
    }
    private func digest(_ token: String) -> Data { Data(SHA256.hash(data: pepper + Data(token.utf8))) }
    public var activeCount: Int { records.count }
    public func issue(_ binding: AssistBinding, purpose: AssistPurpose, expiresAt: TimeInterval? = nil) throws -> String {
        guard BrowserPagePolicy.validAccountName(binding.accountName), BrowserPagePolicy.validSteamID(binding.steamID),
              BrowserPagePolicy.isSteamPage(binding.pageURL),
              purpose == .bind || BrowserPagePolicy.isLoginPage(binding.pageURL) else { throw AssistError.invalidConfiguration }
        let current = now()
        records = records.filter { $0.value.expiresAt > current }
        guard records.count < 256 else { throw AssistError.unavailable }
        let expiry = min(expiresAt ?? current + ttl, current + ttl)
        guard expiry > current else { throw AssistError.denied }
        let token = try Self.random().base64EncodedString().replacingOccurrences(of: "+", with: "-").replacingOccurrences(of: "/", with: "_").replacingOccurrences(of: "=", with: "")
        records[digest(token)] = Record(binding: binding, purpose: purpose, expiresAt: expiry)
        return token
    }
    public func consume(_ token: String, binding: AssistBinding, purpose: AssistPurpose, origin: String, observedSteamID: String? = nil) throws -> AssistGrant {
        guard token.range(of: "^[A-Za-z0-9_-]{43}$", options: .regularExpression) != nil,
              let record = records.removeValue(forKey: digest(token)) else { throw AssistError.denied }
        guard now() < record.expiresAt, origin == extensionOrigin, binding == record.binding, purpose == record.purpose,
              observedSteamID == nil || observedSteamID == binding.steamID else { throw AssistError.denied }
        return AssistGrant(binding: record.binding, expiresAt: record.expiresAt)
    }
    public func revoke(accountID: UUID) { records = records.filter { $0.value.binding.accountID != accountID } }
    public func revokeAll() { records.removeAll() }
}
