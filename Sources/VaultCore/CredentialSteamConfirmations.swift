import Foundation
import CryptoKit

/// Cargo needs correlation IDs and type only; display prose is intentionally ignored.
public struct CredentialConfirmation: Decodable, Sendable, CustomStringConvertible, CustomReflectable {
    public let id: String
    public let nonce: CredentialBytes
    public let creatorID: String
    public let type: Int
    public var kind: Confirmation.Kind { Confirmation.Kind(rawValue: type) ?? .invalid }
    enum CodingKeys: String, CodingKey { case id, nonce, creatorID = "creator_id", type }
    public init(id: String, nonce: CredentialBytes, creatorID: String = "", type: Int) {
        self.id = id; self.nonce = nonce.independentCopy(); self.creatorID = creatorID; self.type = type
    }
    public init(from decoder: Decoder) throws {
        let values = try decoder.container(keyedBy: CodingKeys.self)
        func publicID(_ key: CodingKeys) throws -> String {
            if let text = try? values.decode(CredentialBytes.self, forKey: key) {
                defer { text.zeroize() }
                guard text.withBytes({ !$0.isEmpty && $0.count <= 20 && $0.allSatisfy { (48...57).contains($0) } }) else { throw CredentialSteamError.badResponse }
                return text.withBytes { String(decoding: $0, as: UTF8.self) }
            }
            return String(try values.decode(UInt64.self, forKey: key))
        }
        id = try publicID(.id)
        nonce = try values.decode(ConfirmationNonce.self, forKey: .nonce).bytes
        if values.contains(.creatorID), !(try values.decodeNil(forKey: .creatorID)) { creatorID = try publicID(.creatorID) }
        else { creatorID = "" }
        if let number = try? values.decode(Int.self, forKey: .type) { type = number }
        else if let text = try? values.decode(String.self, forKey: .type), let number = Int(text) { type = number }
        else { type = 0 }
    }
    public func zeroize() { nonce.zeroize() }
    public var description: String { "<CredentialConfirmation: redacted>" }
    public var customMirror: Mirror { Mirror(self, children: [:]) }
}

private struct ConfirmationNonce: Decodable {
    let bytes: CredentialBytes
    init(from decoder: Decoder) throws {
        let container = try decoder.singleValueContainer()
        if let text = try? container.decode(CredentialBytes.self) { bytes = text; return }
        var number = try container.decode(UInt64.self)
        var data = Data(repeating: 48, count: 20)
        defer { data.resetBytes(in: 0..<data.count) }
        var index = 20
        repeat { index -= 1; data[index] = UInt8(number % 10) + 48; number /= 10 } while number > 0
        bytes = data.withUnsafeBytes { CredentialBytes(copying: UnsafeRawBufferPointer(rebasing: $0[index..<20])) }
    }
}

extension SteamGuard {
    public static func confirmationKey(identitySecret: CredentialBytes, time: Int64, tag: String) throws -> CredentialBytes {
        guard time >= 0, identitySecret.count > 0, identitySecret.count <= 1024 else { throw CredentialSteamError.invalidInput }
        var timestamp = UInt64(time).bigEndian
        var message = Data(bytes: &timestamp, count: 8)
        message.append(contentsOf: tag.utf8.prefix(32)) // Public timestamp and protocol tag.
        var digest = identitySecret.withBytes { Data(HMAC<Insecure.SHA1>.authenticationCode(for: message, using: SymmetricKey(data: $0))) }
        defer { digest.resetBytes(in: 0..<digest.count) }
        var encoded = digest.base64EncodedData()
        defer { encoded.resetBytes(in: 0..<encoded.count) }
        return CredentialBytes(copying: encoded)
    }
}

public final class CredentialSteamConfirmations: @unchecked Sendable, CustomStringConvertible, CustomReflectable {
    private let session: CredentialWebSession
    private let identitySecret: CredentialBytes
    private let deviceID: String
    private let connection: SteamConnection
    public init(session: CredentialWebSession, identitySecret: CredentialBytes, deviceID: String, connection: SteamConnection = .blocked) {
        self.session = session; self.identitySecret = identitySecret.independentCopy(); self.deviceID = deviceID; self.connection = connection
    }
    public func zeroize() { identitySecret.zeroize() }
    deinit { zeroize() }
    public var description: String { "<CredentialSteamConfirmations: redacted>" }
    public var customMirror: Mirror { Mirror(self, children: [:]) }

    func queryItems(tag: String, time: Int64) throws -> [(String, CredentialBytes)] {
        let key = try SteamGuard.confirmationKey(identitySecret: identitySecret, time: time, tag: tag)
        return [("p", publicBytes(deviceID)), ("a", publicBytes(session.steamID)), ("k", key),
                ("t", publicBytes(String(time))), ("m", publicBytes("react")), ("tag", publicBytes(tag))]
    }
    public func fetch(time: Int64) async throws -> [CredentialConfirmation] {
        let items = try queryItems(tag: "conf", time: time)
        defer { items.forEach { $0.1.zeroize() } }
        let query = try CredentialForm.encode(items)
        defer { query.zeroize() }
        let fields = try headers()
        defer { fields.forEach { $0.value.zeroize() } }
        let request = try CredentialHTTPRequest(url: URL(string: SteamConfirmations.base + "getlist")!, query: query, headers: fields)
        defer { request.zeroize() }
        let response = try await connection.send(request)
        defer { response.zeroize() }
        try checkAuth(response)
        struct Envelope: Decodable { let needauth: Bool?; let success: Bool?; let conf: [CredentialConfirmation]? }
        let envelope: Envelope
        do { envelope = try CredentialJSONDecoder().decode(Envelope.self, from: response.body) }
        catch { throw CredentialSteamError.badResponse }
        if envelope.needauth == true { throw CredentialSteamError.sessionExpired }
        guard envelope.success == true else { throw CredentialSteamError.rejected }
        return envelope.conf ?? []
    }
    /// Preserves Vault's single-confirmation GET and multi-confirmation POST behavior.
    public func respond(_ confirmations: [CredentialConfirmation], accept: Bool, time: Int64) async throws {
        guard !confirmations.isEmpty else { return }
        var items = [("op", publicBytes(accept ? "allow" : "cancel"))]
        defer { items.forEach { $0.1.zeroize() } }
        items += try queryItems(tag: accept ? "accept" : "reject", time: time)
        for confirmation in confirmations {
            guard !confirmation.id.isEmpty, confirmation.nonce.count > 0 else { throw CredentialSteamError.invalidInput }
            items.append((confirmations.count == 1 ? "cid" : "cid[]", publicBytes(confirmation.id)))
            items.append((confirmations.count == 1 ? "ck" : "ck[]", confirmation.nonce.independentCopy()))
        }
        let form = try CredentialForm.encode(items)
        defer { form.zeroize() }
        var fields = try headers()
        defer { fields.forEach { $0.value.zeroize() } }
        if confirmations.count > 1 {
            fields += [.init("Content-Type", value: publicBytes("application/x-www-form-urlencoded; charset=UTF-8")),
                       .init("Origin", value: publicBytes("https://steamcommunity.com"))]
        }
        let request = try CredentialHTTPRequest(url: URL(string: SteamConfirmations.base + (confirmations.count == 1 ? "ajaxop" : "multiajaxop"))!,
            query: confirmations.count == 1 ? form : nil, method: confirmations.count == 1 ? "GET" : "POST", headers: fields,
            body: confirmations.count == 1 ? nil : form)
        defer { request.zeroize() }
        let response = try await connection.send(request)
        defer { response.zeroize() }
        try checkAuth(response)
        struct Envelope: Decodable { let needauth: Bool?; let success: Bool? }
        let envelope: Envelope
        do { envelope = try CredentialJSONDecoder().decode(Envelope.self, from: response.body) }
        catch { throw CredentialSteamError.badResponse }
        if envelope.needauth == true { throw CredentialSteamError.sessionExpired }
        guard envelope.success == true else { throw CredentialSteamError.rejected }
    }
    private func headers() throws -> [CredentialHTTPHeader] {
        [.init("User-Agent", value: publicBytes(SteamHTTP.mobileUA)),
         .init("Cookie", value: try session.cookieHeader(mobile: true)),
         .init("Accept", value: publicBytes("application/json, text/javascript, */*; q=0.01"))]
    }
    private func publicBytes(_ value: String) -> CredentialBytes { CredentialBytes(copying: Data(value.utf8)) }
    private func checkAuth(_ response: CredentialHTTPResponse) throws {
        if response.statusCode == 401 || response.statusCode == 403 { throw CredentialSteamError.sessionExpired }
        if (300..<400).contains(response.statusCode) {
            let locations = try response.headerValues(named: "Location")
            defer { locations.forEach { $0.zeroize() } }
            let needle = Array("/login".utf8)
            let login = locations.contains { value in
                value.withBytes { bytes in
                    guard bytes.count >= needle.count else { return false }
                    return (0...(bytes.count - needle.count)).contains { start in
                        (0..<needle.count).allSatisfy { bytes[start + $0] == needle[$0] }
                    }
                }
            }
            if login { throw CredentialSteamError.sessionExpired }
        }
        guard (200..<300).contains(response.statusCode) else { throw CredentialSteamError.http(response.statusCode) }
    }
}
