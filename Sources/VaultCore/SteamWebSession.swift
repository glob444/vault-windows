import Foundation

/// Tokens for one Steam account's web session, stored inside the encrypted vault.
public struct WebSession: Codable, Equatable, Sendable {
    public var steamID: String
    public var accessToken: String
    public var refreshToken: String
    public var sessionID: String
    public var accessTokenSetAt: Date
    public var signedInAt: Date

    public init(steamID: String, accessToken: String, refreshToken: String, sessionID: String = WebSession.newSessionID(),
                accessTokenSetAt: Date = Date(), signedInAt: Date = Date()) {
        self.steamID = steamID; self.accessToken = accessToken; self.refreshToken = refreshToken
        self.sessionID = sessionID; self.accessTokenSetAt = accessTokenSetAt; self.signedInAt = signedInAt
    }

    public static func newSessionID() -> String {
        (0..<12).map { _ in String(format: "%02x", UInt8.random(in: 0...255)) }.joined()
    }

    public var refreshTokenExpiry: Date? { JWT.expiry(refreshToken) }
    public var refreshTokenExpired: Bool { (refreshTokenExpiry ?? .distantPast) < Date() }
    /// Expired, or expiring within a day.
    public var refreshTokenAboutToExpire: Bool { (refreshTokenExpiry ?? .distantPast) < Date().addingTimeInterval(24 * 3600) }
    public var accessTokenStale: Bool {
        if let exp = JWT.expiry(accessToken), exp < Date().addingTimeInterval(60) { return true }
        return Date().timeIntervalSince(accessTokenSetAt) > 10 * 60
    }

    /// Cookie header for steamcommunity.com, the way the mobile app sends it.
    public var cookieHeader: String { cookieHeader(mobile: true) }

    /// Website trade endpoints require cookies without mobile-client flags.
    /// Existing authenticator callers retain the mobile variant above.
    public func cookieHeader(mobile: Bool) -> String {
        let client = mobile ? "; mobileClient=android; mobileClientVersion=777777 3.6.4" : ""
        return "steamLoginSecure=\(steamID)%7C%7C\(accessToken); sessionid=\(sessionID)\(client); Steam_Language=english"
    }
}

public enum JWT {
    public static func payload(_ token: String) -> [String: Any]? {
        let parts = token.split(separator: ".")
        guard parts.count >= 2 else { return nil }
        var b64 = String(parts[1]).replacingOccurrences(of: "-", with: "+").replacingOccurrences(of: "_", with: "/")
        while b64.count % 4 != 0 { b64 += "=" }
        guard let data = Data(base64Encoded: b64) else { return nil }
        return (try? JSONSerialization.jsonObject(with: data)) as? [String: Any]
    }
    /// Decode claims without converting an entire credential buffer to String.
    public static func payload(_ token: Data) -> [String: Any]? {
        let parts = token.split(separator: 46, omittingEmptySubsequences: false)
        guard parts.count == 3, parts.allSatisfy({ !$0.isEmpty }) else { return nil }
        var encoded = Data(parts[1].map { $0 == 45 ? 43 : ($0 == 95 ? 47 : $0) })
        defer { encoded.resetBytes(in: 0..<encoded.count) }
        while encoded.count % 4 != 0 { encoded.append(61) }
        guard var decoded = Data(base64Encoded: encoded) else { return nil }
        defer { decoded.resetBytes(in: 0..<decoded.count) }
        return (try? JSONSerialization.jsonObject(with: decoded)) as? [String: Any]
    }
    public static func expiry(_ token: String) -> Date? {
        guard let exp = payload(token)?["exp"] else { return nil }
        if let n = exp as? NSNumber { return Date(timeIntervalSince1970: n.doubleValue) }
        return nil
    }
    public static func subject(_ token: String) -> String? { payload(token)?["sub"] as? String }
}

public enum SteamWebError: Error, LocalizedError, Equatable {
    case http(Int)
    case eresult(Int, String?)
    case badResponse
    case invalidPassword
    case guardCodeRejected
    case needsEmailCode(String?)
    case timedOut
    case notSignedIn
    case sessionExpired
    case steam(String)

    public var errorDescription: String? {
        switch self {
        case .http(let c): return "Steam returned HTTP \(c)."
        case .eresult(let r, let m): return m.map { "Steam error \(r): \($0)" } ?? "Steam error \(r)."
        case .badResponse: return "Unexpected reply from Steam."
        case .invalidPassword: return "Steam rejected the password."
        case .guardCodeRejected: return "Steam rejected the Guard code. Check the clock or the shared secret."
        case .needsEmailCode(let mail): return "This account uses email Steam Guard (\(mail ?? "hidden")); Vault only handles mobile authenticators."
        case .timedOut: return "Steam did not finish the sign-in in time."
        case .notSignedIn: return "Not signed in to Steam for this account."
        case .sessionExpired: return "The Steam session expired. Sign in again."
        case .steam(let m): return m
        }
    }
}

/// Auth and confirmations share the explicitly routed, cookie-less transport.
enum SteamHTTP {
    static let mobileUA = "Dalvik/2.1.0 (Linux; U; Android 9; Valve Steam App Version/3)"
    static func formEncode(_ items: [(String, String)]) -> String {
        var allowed = CharacterSet.alphanumerics
        allowed.insert(charactersIn: "-._~")
        return items.map { k, v in
            "\(k)=\(v.addingPercentEncoding(withAllowedCharacters: allowed) ?? v)"
        }.joined(separator: "&")
    }

    static func send(_ request: URLRequest, using connection: SteamConnection) async throws -> (Data, HTTPURLResponse) {
        try await connection.send(request)
    }
}
