import Foundation
import Security

/// Signs in to Steam the way the mobile app does (IAuthenticationService over
/// protobuf) using the login, password and a Guard code from the vault.
public struct SteamAuth: Sendable {
    private let connection: SteamConnection
    private let send: @Sendable (URLRequest) async throws -> (Data, HTTPURLResponse)
    public init(connection: SteamConnection = .blocked) {
        self.connection = connection
        send = { try await SteamHTTP.send($0, using: connection) }
    }
    init(send: @escaping @Sendable (URLRequest) async throws -> (Data, HTTPURLResponse)) {
        connection = .blocked; self.send = send
    }

    static let base = "https://api.steampowered.com/IAuthenticationService/"
    static let mobileCookie = "mobileClient=android; mobileClientVersion=777777 3.10.3"

    public struct Tokens: Sendable, Equatable {
        public var steamID: String
        public var accessToken: String
        public var refreshToken: String
        public var accountName: String
    }

    /// Full credentials flow. `code` is called when Steam asks for the device code
    /// and should return a fresh Guard code computed at Steam time.
    public func signIn(accountName: String, password: String,
                       emailCode: (@Sendable (String?) async throws -> String)? = nil,
                       code: @Sendable () async -> String?) async throws -> Tokens {
        let rsa = try await rsaKey(accountName: accountName)
        let encrypted = try RSA.encryptPKCS1(Data(password.utf8), modulusHex: rsa.modulus, exponentHex: rsa.exponent)

        var details = ProtobufWriter()
        details.string(1, "Galaxy S25")
        details.varint(2, 3)       // platform_type MobileApp
        details.varint(3, UInt64(bitPattern: Int64(-500)))  // os_type AndroidUnknown (int32 -500)
        details.varint(4, 528)     // gaming_device_type
        var begin = ProtobufWriter()
        begin.string(2, accountName)
        begin.string(3, encrypted.base64EncodedString())
        begin.varint(4, rsa.timestamp)
        begin.bool(5, true)
        begin.varint(7, 1)         // persistence Persistent
        begin.string(8, "Mobile")
        begin.message(9, details)
        let started = try await call("BeginAuthSessionViaCredentials", body: begin) { r in
            switch r {
            case 5: throw SteamWebError.invalidPassword
            case 84, 87: throw SteamWebError.steam("Steam is rate limiting sign-ins for this account. Try again in a few minutes.")
            default: break
            }
        }
        guard var clientID = started.uint64(1), let requestID = started.data(2), let steamID = started.uint64(5) else {
            throw SteamWebError.steam(started.string(8) ?? "Steam did not start a sign-in session.")
        }
        let interval = max(1.0, Double(started.float(3) ?? 5))
        let allowed = started.messages(4).compactMap { $0.uint64(1) }

        if allowed.contains(3) {
            guard let guardCode = await code() else { throw SteamWebError.steam("This account has no Guard secret in the vault.") }
            var upd = ProtobufWriter()
            upd.varint(1, clientID)
            upd.fixed64(2, steamID)
            upd.string(3, guardCode)
            upd.varint(4, 3)       // code_type DeviceCode
            _ = try await call("UpdateAuthSessionWithSteamGuardCode", body: upd) { r in
                if r == 88 { throw SteamWebError.guardCodeRejected }
            }
        } else if allowed.contains(2) {
            let mail = started.messages(4).first { $0.uint64(1) == 2 }?.string(2)
            try await completeEmailChallenge(clientID: clientID, steamID: steamID, hint: mail, emailCode: emailCode)
        }

        let deadline = Date().addingTimeInterval(90)
        while Date() < deadline {
            var poll = ProtobufWriter()
            poll.varint(1, clientID)
            poll.bytes(2, requestID)
            let status = try await call("PollAuthSessionStatus", body: poll)
            if let newID = status.uint64(1), newID != 0 { clientID = newID }
            if let refresh = status.string(3), !refresh.isEmpty {
                var access = status.string(4) ?? ""
                if access.isEmpty {
                    access = try await SteamAuth.refreshAccessToken(refreshToken: refresh, steamID: String(steamID), connection: connection)
                }
                return Tokens(steamID: String(steamID), accessToken: access, refreshToken: refresh,
                              accountName: status.string(6) ?? accountName)
            }
            try await Task.sleep(nanoseconds: UInt64(interval * 1_000_000_000))
        }
        throw SteamWebError.timedOut
    }

    /// Trades a refresh token for a fresh access token (form + JSON, as SDA does).
    public static func refreshAccessToken(refreshToken: String, steamID: String, connection: SteamConnection = .blocked) async throws -> String {
        var req = URLRequest(url: URL(string: base + "GenerateAccessTokenForApp/v1/")!)
        req.httpMethod = "POST"
        req.setValue("application/x-www-form-urlencoded", forHTTPHeaderField: "Content-Type")
        req.setValue(SteamHTTP.mobileUA, forHTTPHeaderField: "User-Agent")
        req.httpBody = Data(SteamHTTP.formEncode([("refresh_token", refreshToken), ("steamid", steamID), ("renewal_type", "0")]).utf8)
        let (data, http) = try await SteamHTTP.send(req, using: connection)
        guard (200..<300).contains(http.statusCode) else { throw SteamWebError.http(http.statusCode) }
        struct Envelope: Decodable { struct R: Decodable { let access_token: String? }; let response: R }
        guard let token = try? JSONDecoder().decode(Envelope.self, from: data).response.access_token, !token.isEmpty else {
            throw SteamWebError.sessionExpired
        }
        return token
    }

    // MARK: internals

    func completeEmailChallenge(clientID: UInt64, steamID: UInt64, hint: String?,
                                emailCode: (@Sendable (String?) async throws -> String)?) async throws {
        guard let emailCode else { throw SteamWebError.needsEmailCode(hint) }
        let value = try await emailCode(hint)
        try Task.checkCancellation()
        guard !value.isEmpty, value.count <= 32 else { throw SteamWebError.guardCodeRejected }
        var upd = ProtobufWriter()
        upd.varint(1, clientID); upd.fixed64(2, steamID); upd.string(3, value); upd.varint(4, 2)
        _ = try await call("UpdateAuthSessionWithSteamGuardCode", body: upd) { result in
            if result == 65 || result == 88 { throw SteamWebError.steam("Steam rejected the email sign-in code. Start setup again for a fresh code.") }
        }
    }

    struct RSAInfo { let modulus: String; let exponent: String; let timestamp: UInt64 }

    func rsaKey(accountName: String) async throws -> RSAInfo {
        var w = ProtobufWriter()
        w.string(1, accountName)
        let b64 = w.data.base64EncodedString()
        var comps = URLComponents(string: SteamAuth.base + "GetPasswordRSAPublicKey/v1/")!
        comps.queryItems = [URLQueryItem(name: "input_protobuf_encoded", value: b64), URLQueryItem(name: "origin", value: "SteamMobile")]
        comps.percentEncodedQuery = comps.percentEncodedQuery?.replacingOccurrences(of: "+", with: "%2B")
        var req = URLRequest(url: comps.url!)
        SteamAuth.decorate(&req)
        let r = try SteamAuth.parse(try await send(req), onError: { _ in })
        guard let mod = r.string(1), let exp = r.string(2), let ts = r.uint64(3) else { throw SteamWebError.badResponse }
        return RSAInfo(modulus: mod, exponent: exp, timestamp: ts)
    }

    func call(_ method: String, body: ProtobufWriter, onError: @Sendable (Int) throws -> Void = { _ in }) async throws -> ProtobufReader {
        var req = URLRequest(url: URL(string: SteamAuth.base + method + "/v1/")!)
        req.httpMethod = "POST"
        req.setValue("application/x-www-form-urlencoded", forHTTPHeaderField: "Content-Type")
        req.httpBody = Data(SteamHTTP.formEncode([("input_protobuf_encoded", body.data.base64EncodedString())]).utf8)
        SteamAuth.decorate(&req)
        return try SteamAuth.parse(try await send(req), onError: onError)
    }

    static func decorate(_ req: inout URLRequest) {
        req.setValue("okhttp/4.9.2", forHTTPHeaderField: "User-Agent")
        req.setValue(mobileCookie, forHTTPHeaderField: "Cookie")
        req.setValue("application/json, text/plain, */*", forHTTPHeaderField: "Accept")
    }

    static func parse(_ result: (Data, HTTPURLResponse), onError: (Int) throws -> Void) throws -> ProtobufReader {
        let (data, http) = result
        let eresult = (http.value(forHTTPHeaderField: "x-eresult")).flatMap { Int($0) } ?? (http.statusCode == 200 ? 1 : 2)
        if eresult != 1 {
            try onError(eresult)
            throw SteamWebError.eresult(eresult, http.value(forHTTPHeaderField: "x-error_message"))
        }
        guard (200..<300).contains(http.statusCode) else { throw SteamWebError.http(http.statusCode) }
        return try ProtobufReader(data)
    }
}

/// RSA PKCS#1 v1.5 encryption with a key given as hex modulus and exponent.
public enum RSA {
    public static func encryptPKCS1(_ plaintext: Data, modulusHex: String, exponentHex: String) throws -> Data {
        guard let n = Data(hex: modulusHex), let e = Data(hex: exponentHex) else { throw SteamWebError.badResponse }
        let der = derSequence([derInteger(n), derInteger(e)])
        let attrs: [CFString: Any] = [kSecAttrKeyType: kSecAttrKeyTypeRSA, kSecAttrKeyClass: kSecAttrKeyClassPublic,
                                      kSecAttrKeySizeInBits: n.count * 8]
        var err: Unmanaged<CFError>?
        guard let key = SecKeyCreateWithData(der as CFData, attrs as CFDictionary, &err) else {
            throw SteamWebError.steam("Could not build Steam's RSA key: \(err?.takeRetainedValue().localizedDescription ?? "unknown")")
        }
        guard let out = SecKeyCreateEncryptedData(key, .rsaEncryptionPKCS1, plaintext as CFData, &err) else {
            throw SteamWebError.steam("RSA encryption failed: \(err?.takeRetainedValue().localizedDescription ?? "unknown")")
        }
        return out as Data
    }

    static func derInteger(_ raw: Data) -> Data {
        var body = Data(raw.drop { $0 == 0 })
        if body.isEmpty { body = Data([0]) }
        if body[body.startIndex] & 0x80 != 0 { body.insert(0, at: body.startIndex) }
        return Data([0x02]) + derLength(body.count) + body
    }
    static func derSequence(_ items: [Data]) -> Data {
        let body = items.reduce(Data(), +)
        return Data([0x30]) + derLength(body.count) + body
    }
    static func derLength(_ n: Int) -> Data {
        if n < 0x80 { return Data([UInt8(n)]) }
        var bytes: [UInt8] = []
        var v = n
        while v > 0 { bytes.insert(UInt8(v & 0xFF), at: 0); v >>= 8 }
        return Data([0x80 | UInt8(bytes.count)] + bytes)
    }
}

extension Data {
    init?(hex: String) {
        let s = hex.count % 2 == 1 ? "0" + hex : hex
        var out = Data(capacity: s.count / 2)
        var i = s.startIndex
        while i < s.endIndex {
            let j = s.index(i, offsetBy: 2)
            guard let b = UInt8(s[i..<j], radix: 16) else { return nil }
            out.append(b); i = j
        }
        self = out
    }
}
