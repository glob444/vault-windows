import Foundation
import CryptoKit
import Security

/// A separate code-only grant for user-initiated retries in the launching tab.
/// First use binds the exact login URL; it never authorizes password reads.
public final class GuardRefillTokens {
    public static let lifetime: TimeInterval = 10 * 60
    private struct Record {
        let binding: AssistBinding
        let expiresAt: TimeInterval
        var loginPage: String?
    }
    private var records: [Data: Record] = [:]
    private let pepper: Data
    private let now: () -> TimeInterval
    public let extensionOrigin: String

    public init(extensionID: String, now: @escaping () -> TimeInterval = { ProcessInfo.processInfo.systemUptime }) throws {
        guard extensionID.range(of: "^[a-p]{32}$", options: .regularExpression) != nil else { throw AssistError.invalidConfiguration }
        extensionOrigin = "chrome-extension://" + extensionID
        self.now = now; pepper = try Self.random()
    }
    private static func random() throws -> Data {
        var bytes = [UInt8](repeating: 0, count: 32)
        guard SecRandomCopyBytes(kSecRandomDefault, bytes.count, &bytes) == errSecSuccess else { throw AssistError.unavailable }
        return Data(bytes)
    }
    private func digest(_ token: String) -> Data { Data(SHA256.hash(data: pepper + Data(token.utf8))) }
    public func issue(_ binding: AssistBinding) throws -> String {
        guard BrowserPagePolicy.validAccountName(binding.accountName), BrowserPagePolicy.validSteamID(binding.steamID),
              BrowserAction.allCases.contains(where: { $0.url.absoluteString == binding.pageURL }) else { throw AssistError.invalidConfiguration }
        records = records.filter { $0.value.expiresAt > now() }
        guard records.count < 256 else { throw AssistError.unavailable }
        let token = try Self.random().base64EncodedString().replacingOccurrences(of: "+", with: "-").replacingOccurrences(of: "/", with: "_").replacingOccurrences(of: "=", with: "")
        records[digest(token)] = Record(binding: binding, expiresAt: now() + Self.lifetime)
        return token
    }
    public func validate(_ token: String, binding: AssistBinding, origin: String, page: String, observedSteamID: String?) throws {
        guard token.range(of: "^[A-Za-z0-9_-]{43}$", options: .regularExpression) != nil else { throw AssistError.denied }
        let key = digest(token)
        guard var record = records[key], record.expiresAt > now(), record.binding == binding,
              origin == extensionOrigin, BrowserPagePolicy.isLoginPage(page),
              observedSteamID == nil || observedSteamID == binding.steamID,
              record.loginPage == nil || record.loginPage == page else { throw AssistError.denied }
        record.loginPage = page
        records[key] = record
    }
    public func revoke(accountID: UUID) { records = records.filter { $0.value.binding.accountID != accountID } }
    public func revokeAll() { records.removeAll() }
}
