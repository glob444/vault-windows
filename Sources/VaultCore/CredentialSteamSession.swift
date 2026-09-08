import Foundation

public enum CredentialSteamError: Error, Equatable, LocalizedError {
    case invalidInput, badResponse, sessionExpired, rejected, http(Int)
    public var errorDescription: String? {
        switch self {
        case .invalidInput: "Invalid Steam session input."
        case .badResponse: "Unexpected reply from Steam."
        case .sessionExpired: "The Steam session expired. Grant the account again in Vault."
        case .rejected: "Steam refused the confirmation."
        case .http(let code): "Steam returned HTTP \(code)."
        }
    }
}

extension CredentialJSONDecoder {
    public func decode<T: Decodable>(_ type: T.Type, from bytes: CredentialBytes) throws -> T {
        var owned = bytes.withBytes { Data($0) }
        defer { owned.resetBytes(in: 0..<owned.count) }
        return try decode(type, from: owned)
    }
}

/// Percent encoding directly into an erasable buffer, including opaque binary values.
public enum CredentialForm {
    public static func encode(_ items: [(String, CredentialBytes)]) throws -> CredentialBytes {
        guard items.count <= 1024 else { throw CredentialSteamError.invalidInput }
        let owned = items.map { ($0.0, $0.1.independentCopy()) }
        defer { owned.forEach { $0.1.zeroize() } }
        var count = max(0, owned.count - 1)
        for (name, value) in owned {
            guard !name.isEmpty, name.utf8.allSatisfy({ unreserved($0) || $0 == 91 || $0 == 93 }),
                  name.utf8.count <= 256, value.count <= 8 * 1024 * 1024 else { throw CredentialSteamError.invalidInput }
            count += name.utf8.count + 1 + value.withBytes { $0.reduce(0) { $0 + (unreserved($1) ? 1 : 3) } }
            guard count <= 8 * 1024 * 1024 else { throw CredentialSteamError.invalidInput }
        }
        var result = Data(count: count)
        defer { result.resetBytes(in: 0..<result.count) }
        result.withUnsafeMutableBytes { (target: UnsafeMutableRawBufferPointer) in
            let hex = Array("0123456789ABCDEF".utf8)
            var offset = 0
            for (index, item) in owned.enumerated() {
                if index > 0 { target[offset] = 38; offset += 1 }
                for byte in item.0.utf8 { target[offset] = byte; offset += 1 }
                target[offset] = 61; offset += 1
                item.1.withBytes { bytes in
                    for byte in bytes {
                        if unreserved(byte) { target[offset] = byte; offset += 1 }
                        else { target[offset] = 37; target[offset + 1] = hex[Int(byte >> 4)]; target[offset + 2] = hex[Int(byte & 15)]; offset += 3 }
                    }
                }
            }
        }
        return CredentialBytes(copying: result)
    }
    private static func unreserved(_ byte: UInt8) -> Bool {
        (65...90).contains(byte) || (97...122).contains(byte) || (48...57).contains(byte) || [45,46,95,126].contains(byte)
    }
}

/// Cargo owns refresh tokens separately. This object holds only its current web cookies.
public final class CredentialWebSession: @unchecked Sendable, CustomStringConvertible, CustomReflectable {
    public let steamID: String
    private let mutex = NSLock()
    private var erased = false
    private var accessToken: CredentialBytes
    private var csrf: CredentialBytes

    public init(steamID: String, accessToken: CredentialBytes, sessionID: CredentialBytes? = nil) throws {
        guard steamID.count == 17, steamID.utf8.allSatisfy({ (48...57).contains($0) }), UInt64(steamID) != nil else { throw CredentialSteamError.invalidInput }
        self.steamID = steamID; self.accessToken = accessToken.independentCopy()
        csrf = sessionID?.independentCopy() ?? Self.newSessionID()
        guard Self.validCookie(self.accessToken), Self.validCookie(csrf) else { throw CredentialSteamError.invalidInput }
    }
    public static func newSessionID() -> CredentialBytes {
        let hex = Array("0123456789abcdef".utf8)
        var random = Data(count: 12), encoded = Data(count: 24)
        defer { random.resetBytes(in: 0..<random.count); encoded.resetBytes(in: 0..<encoded.count) }
        for index in random.indices { random[index] = UInt8.random(in: 0...255) }
        for index in random.indices { encoded[index * 2] = hex[Int(random[index] >> 4)]; encoded[index * 2 + 1] = hex[Int(random[index] & 15)] }
        return CredentialBytes(copying: encoded)
    }
    public func sessionID() throws -> CredentialBytes {
        mutex.lock(); defer { mutex.unlock() }
        guard !erased else { throw CredentialHTTPError.erased }
        return csrf.independentCopy()
    }
    public func replaceAccessToken(_ token: CredentialBytes) throws {
        let owned = token.independentCopy()
        mutex.lock(); defer { mutex.unlock() }
        guard !erased, Self.validCookie(owned) else { owned.zeroize(); throw CredentialSteamError.invalidInput }
        accessToken.zeroize(); accessToken = owned
    }
    public func replaceSessionID(_ value: CredentialBytes) throws {
        let owned = value.independentCopy()
        mutex.lock(); defer { mutex.unlock() }
        guard !erased, Self.validCookie(owned) else { owned.zeroize(); throw CredentialSteamError.invalidInput }
        csrf.zeroize(); csrf = owned
    }
    public func cookieHeader(mobile: Bool) throws -> CredentialBytes {
        mutex.lock(); defer { mutex.unlock() }
        guard !erased else { throw CredentialHTTPError.erased }
        let suffix = (mobile ? "; mobileClient=android; mobileClientVersion=777777 3.6.4" : "") + "; Steam_Language=english"
        return CredentialBytes.joined([CredentialBytes(copying: Data(("steamLoginSecure=" + steamID + "%7C%7C").utf8)), accessToken,
            CredentialBytes(copying: Data("; sessionid=".utf8)), csrf, CredentialBytes(copying: Data(suffix.utf8))])
    }
    fileprivate static func validCookie(_ bytes: CredentialBytes) -> Bool {
        bytes.withBytes { !$0.isEmpty && $0.count <= 32768 && $0.allSatisfy { (48...57).contains($0) || (65...90).contains($0) || (97...122).contains($0) || [45,46,95].contains($0) } }
    }
    public func zeroize() {
        mutex.lock(); defer { mutex.unlock() }
        erased = true; accessToken.zeroize(); csrf.zeroize()
    }
    deinit { zeroize() }
    public var description: String { "<CredentialWebSession: redacted>" }
    public var customMirror: Mirror { Mirror(self, children: [:]) }
}

extension SteamAuth {
    /// Same mobile-token minting endpoint and renewal_type=0 as Vault's existing API.
    public static func refreshAccessToken(refreshToken: CredentialBytes, steamID: String,
                                          connection: SteamConnection = .blocked) async throws -> CredentialBytes {
        guard refreshToken.count > 0, refreshToken.count <= 32768, steamID.count == 17,
              steamID.utf8.allSatisfy({ (48...57).contains($0) }) else { throw CredentialSteamError.invalidInput }
        let body = try CredentialForm.encode([("refresh_token", refreshToken), ("steamid", CredentialBytes(copying: Data(steamID.utf8))),
            ("renewal_type", CredentialBytes(copying: Data([48])))])
        defer { body.zeroize() }
        let request = try CredentialHTTPRequest(url: URL(string: base + "GenerateAccessTokenForApp/v1/")!, method: "POST",
            headers: [.init("Content-Type", value: CredentialBytes(copying: Data("application/x-www-form-urlencoded".utf8))),
                      .init("User-Agent", value: CredentialBytes(copying: Data(SteamHTTP.mobileUA.utf8)))], body: body)
        defer { request.zeroize() }
        let response = try await connection.send(request)
        defer { response.zeroize() }
        guard (200..<300).contains(response.statusCode) else { throw CredentialSteamError.http(response.statusCode) }
        struct Envelope: Decodable { struct R: Decodable { let access_token: CredentialBytes? }; let response: R }
        guard let token = try? CredentialJSONDecoder(maximumBytes: 128 * 1024).decode(Envelope.self, from: response.body).response.access_token,
              CredentialWebSession.validCookie(token) else { throw CredentialSteamError.sessionExpired }
        return token
    }
}
