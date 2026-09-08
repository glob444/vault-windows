import Foundation

/// Persisted before requesting enrollment, and again before activation. Pending
/// secrets must never be advertised as an active authenticator or discarded.
public struct SteamGuardSetupRecord: Codable, Equatable, Sendable {
    public enum Stage: String, Codable, Sendable { case requesting, phone, phoneEmail, phoneSMS, activation }
    public var stage: Stage = .requesting
    public var deviceID: String
    public var secrets: GuardSecrets?
    public var serverTimeOffset: Int64 = 0
    public var emailHint: String?
    public var phoneNumber: String?
    public var country: String?
    public var startedAt = Date()
    public init(deviceID: String = "android:" + UUID().uuidString.lowercased()) { self.deviceID = deviceID }
}

public enum SteamAuthenticatorError: LocalizedError, Equatable {
    case phoneRequired, alreadyPresent, invalidCode, rejected(Int)
    public var errorDescription: String? {
        switch self {
        case .phoneRequired: return "Steam requires a verified phone number for this account."
        case .alreadyPresent: return "Steam reports an existing authenticator. Import its maFile; Vault will not replace it."
        case .invalidCode: return "Steam rejected the activation code. Check the email or SMS and try again."
        case .rejected(let code): return "Steam could not complete authenticator setup (status \(code))."
        }
    }
}

/// SteamAuth/SDA's enrollment protocol, using Vault's account-specific transport.
/// No access token, password, activation code or secret is placed in a URL.
public struct SteamAuthenticator: Sendable {
    private let send: @Sendable (URLRequest) async throws -> (Data, HTTPURLResponse)
    public init(connection: SteamConnection) { send = { try await connection.send($0) } }
    init(send: @escaping @Sendable (URLRequest) async throws -> (Data, HTTPURLResponse)) { self.send = send }

    public func add(session: WebSession, login: String, record: SteamGuardSetupRecord) async throws -> SteamGuardSetupRecord {
        guard record.secrets == nil, record.stage == .requesting,
              BrowserPagePolicy.validAccountName(login), record.deviceID.hasPrefix("android:") else { throw SteamWebError.badResponse }
        let response = try await call("ITwoFactorService/AddAuthenticator", session: session,
            fields: [("steamid", session.steamID), ("authenticator_type", "1"), ("device_identifier", record.deviceID), ("sms_phone_id", "1"), ("version", "2")])
        let status = Self.number(response["status"])
        if status == 2 { throw SteamAuthenticatorError.phoneRequired }
        if status == 29 { throw SteamAuthenticatorError.alreadyPresent }
        guard status == 1 else { throw SteamAuthenticatorError.rejected(Int(status ?? 0)) }
        guard let shared = response["shared_secret"] as? String, let identity = response["identity_secret"] as? String,
              Data(base64Encoded: shared)?.count == 20, Data(base64Encoded: identity)?.count == 20,
              let revocation = response["revocation_code"] as? String, !revocation.isEmpty,
              let name = response["account_name"] as? String, name.caseInsensitiveCompare(login) == .orderedSame else {
            throw SteamWebError.badResponse
        }
        var raw = response
        raw["device_id"] = record.deviceID; raw["fully_enrolled"] = false
        raw["Session"] = ["SteamID": session.steamID, "AccessToken": session.accessToken, "RefreshToken": session.refreshToken, "SessionID": session.sessionID]
        var result = record
        result.stage = .activation
        result.secrets = GuardSecrets(sharedSecret: shared, identitySecret: identity, revocationCode: revocation,
            deviceID: record.deviceID, maFileJSON: String(decoding: try JSONSerialization.data(withJSONObject: raw, options: [.sortedKeys]), as: UTF8.self))
        if let time = Self.number(response["server_time"]), (946684800...4102444800).contains(time) {
            result.serverTimeOffset = time - Int64(Date().timeIntervalSince1970)
        }
        return result
    }

    public func finalize(session: WebSession, record: SteamGuardSetupRecord, activationCode: String) async throws -> GuardSecrets {
        guard record.stage == .activation, var secrets = record.secrets, let secret = secrets.sharedSecretData,
              secret.count == 20, secrets.deviceID == record.deviceID,
              let json = secrets.maFileJSON,
              var raw = try JSONSerialization.jsonObject(with: Data(json.utf8)) as? [String: Any],
              (raw["Session"] as? [String: Any])?["SteamID"] as? String == session.steamID,
              !activationCode.isEmpty, activationCode.count <= 32 else { throw SteamWebError.badResponse }
        var time = Int64(Date().timeIntervalSince1970) + record.serverTimeOffset
        for _ in 0..<10 {
            try Task.checkCancellation()
            let response = try await call("ITwoFactorService/FinalizeAddAuthenticator", session: session,
                fields: [("steamid", session.steamID), ("authenticator_code", SteamGuard.code(sharedSecret: secret, time: time)),
                         ("authenticator_time", String(time)), ("activation_code", activationCode), ("validate_sms_code", "1")])
            let status = Self.number(response["status"])
            if status == 89 { throw SteamAuthenticatorError.invalidCode }
            guard response["success"] as? Bool == true else { throw SteamAuthenticatorError.rejected(Int(status ?? 0)) }
            if response["want_more"] as? Bool == true {
                let serverTime = Self.number(response["server_time"]) ?? time
                guard (946684800...4102444800).contains(serverTime) else { throw SteamWebError.badResponse }
                time = serverTime + 30
                continue
            }
            raw["fully_enrolled"] = true
            raw["Session"] = ["SteamID": session.steamID, "AccessToken": session.accessToken, "RefreshToken": session.refreshToken, "SessionID": session.sessionID]
            secrets.maFileJSON = String(decoding: try JSONSerialization.data(withJSONObject: raw, options: [.sortedKeys]), as: UTF8.self)
            return secrets
        }
        throw SteamWebError.steam("Steam requested too many clock checks. Your pending authenticator is saved; try activation again.")
    }

    public func phoneVerified(session: WebSession) async throws -> Bool {
        let response = try await call("IPhoneService/AccountPhoneStatus", session: session)
        guard let verified = response["verified_phone"] as? Bool else { throw SteamWebError.badResponse }
        return verified
    }
    public func setPhone(session: WebSession, number: String, country: String) async throws -> String {
        guard number.range(of: "^\\+[1-9][0-9]{6,14}$", options: .regularExpression) != nil,
              country.range(of: "^[A-Z]{2}$", options: .regularExpression) != nil else {
            throw SteamWebError.steam("Enter a phone number with its country prefix, such as +905551234567, and a two-letter country such as TR.")
        }
        let response = try await call("IPhoneService/SetAccountPhoneNumber", session: session,
                                      fields: [("phone_number", number), ("phone_country_code", country)])
        guard let email = response["confirmation_email_address"] as? String, !email.isEmpty else { throw SteamWebError.badResponse }
        return email
    }
    public func awaitingPhoneEmail(session: WebSession) async throws -> Bool {
        let response = try await call("IPhoneService/IsAccountWaitingForEmailConfirmation", session: session)
        guard let waiting = response["awaiting_email_confirmation"] as? Bool else { throw SteamWebError.badResponse }
        return waiting
    }
    public func sendPhoneSMS(session: WebSession) async throws {
        _ = try await call("IPhoneService/SendPhoneVerificationCode", session: session)
    }
    public func verifyPhone(session: WebSession, code: String) async throws {
        guard !code.isEmpty, code.count <= 32 else { throw SteamWebError.badResponse }
        _ = try await call("IPhoneService/VerifyAccountPhoneWithCode", session: session, fields: [("code", code)])
        guard try await phoneVerified(session: session) else { throw SteamWebError.steam("Steam has not verified this phone number. Check the SMS code and try again.") }
    }

    private func call(_ method: String, session: WebSession, fields: [(String, String)] = []) async throws -> [String: Any] {
        guard BrowserPagePolicy.validSteamID(session.steamID), !session.accessToken.isEmpty else { throw SteamWebError.notSignedIn }
        var request = URLRequest(url: URL(string: "https://api.steampowered.com/\(method)/v1/")!)
        request.httpMethod = "POST"
        request.setValue("application/x-www-form-urlencoded", forHTTPHeaderField: "Content-Type")
        request.setValue(SteamHTTP.mobileUA, forHTTPHeaderField: "User-Agent")
        request.httpBody = Data(SteamHTTP.formEncode([("access_token", session.accessToken)] + fields).utf8)
        let (data, http) = try await send(request)
        guard (200..<300).contains(http.statusCode) else { throw SteamWebError.http(http.statusCode) }
        guard data.count < 65536 else { throw SteamWebError.badResponse }
        if let code = http.value(forHTTPHeaderField: "x-eresult").flatMap(Int.init), code != 1 {
            throw SteamWebError.eresult(code, nil)
        }
        guard let envelope = try JSONSerialization.jsonObject(with: data) as? [String: Any],
              let response = envelope["response"] as? [String: Any] else { throw SteamWebError.badResponse }
        return response
    }
    private static func number(_ value: Any?) -> Int64? {
        if let value = value as? String { return Int64(value) }
        return (value as? NSNumber)?.int64Value
    }
}
