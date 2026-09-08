import Foundation
import CryptoKit
import Security

public enum SteamDetail: String, Codable, CaseIterable, Identifiable, Sendable {
    case tradeURL, apiKey, profileURL, walletCode, gameKey, backpackAPIKey, backpackAccessToken
    public var id: String { rawValue }
    public var label: String {
        switch self {
        case .tradeURL: return "Trade URL"
        case .apiKey: return "Steam API key"
        case .profileURL: return "Profile URL"
        case .walletCode: return "Wallet code"
        case .gameKey: return "Game key"
        case .backpackAPIKey: return "backpack.tf API key"
        case .backpackAccessToken: return "backpack.tf access token"
        }
    }
    public var isRedemption: Bool { self == .walletCode || self == .gameKey }
    public var redeemedLabel: String { self == .gameKey ? "Game key activated " : "Wallet code redeemed " }
    public var kind: FieldKind { self == .apiKey || self == .backpackAPIKey || self == .backpackAccessToken || isRedemption ? .secret : .text }
    public func matches(_ field: Field) -> Bool {
        let label = field.label.lowercased().filter { $0.isLetter || $0.isNumber }
        switch self {
        case .backpackAPIKey: return ["backpacktfapikey", "backpackapikey", "bptfapikey"].contains(label)
        case .backpackAccessToken: return ["backpacktfaccesstoken", "backpackaccesstoken", "bptfaccesstoken", "backpacktftoken", "bptftoken"].contains(label)
        case .tradeURL: return ["tradeurl", "tradelink", "tradeofferurl"].contains(label)
        case .apiKey: return ["apikey", "steamapikey", "webapikey", "steamwebapikey", "api"].contains(label)
        case .profileURL: return ["profile", "profileurl", "steamprofile", "steamprofileurl", "profilelink"].contains(label)
        case .walletCode: return ["walletcode", "steamwalletcode", "redeemedwalletcode"].contains(label) || label.hasPrefix("walletcoderedeemed")
        case .gameKey: return ["gamekey", "steamgamekey", "productkey", "activationkey"].contains(label) || label.hasPrefix("gamekeyactivated")
        }
    }
}

public struct SteamDetailsOptions: Codable, Equatable, Sendable {
    public var enabled = false
    public var selected: Set<SteamDetail> = Set(SteamDetail.allCases)
    public var updateExisting = false
    public init() {}
}

public enum SteamCapturePolicy {
    public static func isBackpackPage(_ page: String) -> Bool {
        guard page.count <= 2000, let url = URLComponents(string: page) else { return false }
        return url.scheme == "https" && ["backpack.tf", "next.backpack.tf"].contains(url.host ?? "") &&
            url.port == nil && url.user == nil && url.password == nil && url.query == nil && url.fragment == nil &&
            ["/account/api-access", "/account/api-access/"].contains(url.path)
    }
    public static func allows(_ detail: SteamDetail, on page: String) -> Bool {
        if isBackpackPage(page) { return detail == .backpackAPIKey || detail == .backpackAccessToken }
        return self.detail(for: page) == detail
    }

    public static func detail(for page: String) -> SteamDetail? {
        if BrowserPagePolicy.isSteamPage(page), let url = URLComponents(string: page),
           url.host == "store.steampowered.com", url.fragment == nil {
            if ["/account/redeemwalletcode", "/account/redeemwalletcode/"].contains(url.path) { return .walletCode }
            if ["/account/registerkey", "/account/registerkey/"].contains(url.path) { return .gameKey }
        }
        guard let url = communityURL(page), url.fragment == nil else { return nil }
        let path = url.path
        if ["/dev/apikey", "/dev/apikey/"].contains(path) { return .apiKey }
        if path.range(of: #"^/(my|profiles/[0-9]{17}|id/[A-Za-z0-9_-]+)/tradeoffers/privacy/?$"#, options: .regularExpression) != nil { return .tradeURL }
        if path.range(of: #"^/(my|profiles/[0-9]{17}|id/[A-Za-z0-9_-]+)/?$"#, options: .regularExpression) != nil { return .profileURL }
        return nil
    }

    public static func validatedValue(_ value: String, detail: SteamDetail, page: String, steamID: String) throws -> String {
        guard value.count <= 1000, BrowserPagePolicy.validSteamID(steamID), self.allows(detail, on: page) else { throw AssistError.denied }
        switch detail {
        case .backpackAPIKey, .backpackAccessToken:
            guard value.count == 24, value.range(of: #"^[A-Fa-f0-9]{24}$"#, options: .regularExpression) != nil else { throw AssistError.denied }
            return value
        case .walletCode, .gameKey:
            guard let code = WalletCode.normalized(value) else { throw AssistError.denied }
            return code
        case .apiKey:
            guard value.range(of: #"^[A-Fa-f0-9]{32}$"#, options: .regularExpression) != nil else { throw AssistError.denied }
            return value
        case .tradeURL:
            guard let url = communityURL(value), url.fragment == nil,
                  ["/tradeoffer/new", "/tradeoffer/new/"].contains(url.path),
                  let items = url.queryItems, items.count == 2,
                  let partner = items.first(where: { $0.name == "partner" })?.value,
                  let token = items.first(where: { $0.name == "token" })?.value,
                  token.range(of: #"^[A-Za-z0-9_-]{6,64}$"#, options: .regularExpression) != nil,
                  let number = UInt64(steamID), number > 76561197960265728,
                  UInt64(partner) == number - 76561197960265728 else { throw AssistError.denied }
            // A numeric profile URL in the source must also belong to this account.
            if let source = communityURL(page), source.path.hasPrefix("/profiles/"),
               !source.path.hasPrefix("/profiles/\(steamID)/") { throw AssistError.denied }
            return "https://steamcommunity.com/tradeoffer/new/?partner=\(partner)&token=\(token)"
        case .profileURL:
            guard let url = communityURL(value), url.query == nil, url.fragment == nil,
                  url.path == "/profiles/\(steamID)" || url.path == "/profiles/\(steamID)/" else { throw AssistError.denied }
            if let source = communityURL(page), source.path.hasPrefix("/profiles/"),
               !["/profiles/\(steamID)", "/profiles/\(steamID)/"].contains(source.path) { throw AssistError.denied }
            return "https://steamcommunity.com/profiles/\(steamID)"
        }
    }

    private static func communityURL(_ value: String) -> URLComponents? {
        guard value.count <= 2000, let url = URLComponents(string: value), url.scheme == "https",
              url.host == "steamcommunity.com", url.port == nil, url.user == nil, url.password == nil else { return nil }
        return url
    }
}

public enum WalletCode {
    public static func normalized(_ value: String) -> String? {
        let code = value.trimmingCharacters(in: .whitespacesAndNewlines).uppercased()
        guard code.range(of: #"^[A-Z0-9][A-Z0-9 -]{8,63}$"#, options: .regularExpression) != nil,
              (10...50).contains(fingerprint(code).count) else { return nil }
        return code
    }
    public static func fingerprint(_ value: String) -> String {
        value.uppercased().filter { $0 != "-" && !$0.isWhitespace }
    }
}

/// A separate write-only capability for one isolated browser profile. It cannot
/// obtain passwords or Guard codes, and is revoked on lock/account changes.
public final class BrowserCaptureTokens {
    public static let lifetime: TimeInterval = 8 * 3600
    private struct Record { let binding: AssistBinding; let expiresAt: TimeInterval }
    private var records: [Data: Record] = [:]
    private let pepper: Data
    private let now: () -> TimeInterval
    public let extensionOrigin: String

    public init(extensionID: String, now: @escaping () -> TimeInterval = { ProcessInfo.processInfo.systemUptime }) throws {
        guard extensionID.range(of: "^[a-p]{32}$", options: .regularExpression) != nil else { throw AssistError.invalidConfiguration }
        self.extensionOrigin = "chrome-extension://" + extensionID
        self.now = now; self.pepper = try Self.random()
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
    public func validate(_ token: String, binding: AssistBinding, origin: String, observedSteamID: String, page: String) throws {
        guard token.range(of: "^[A-Za-z0-9_-]{43}$", options: .regularExpression) != nil,
              let record = records[digest(token)], record.expiresAt > now(), record.binding == binding,
              origin == extensionOrigin, observedSteamID == binding.steamID,
              (SteamCapturePolicy.detail(for: page) != nil || SteamCapturePolicy.isBackpackPage(page)) else { throw AssistError.denied }
    }
    public func revoke(accountID: UUID) { records = records.filter { $0.value.binding.accountID != accountID } }
    public func revokeAll() { records.removeAll() }
}
