import Foundation
import CryptoKit
import CoreFoundation
import Darwin

public enum CargoHandoffError: Error, Equatable, LocalizedError {
    case locked, pairingRequired, invalidPairing, invalidAccount, invalidToken, accountChanged, writeFailed
    public var errorDescription: String? {
        switch self {
        case .locked: return "Unlock Vault to manage Cargo access."
        case .pairingRequired: return "Create a signing key and pin Cargo’s key in Settings → Cargo first."
        case .invalidPairing: return "The pairing key is invalid. Compare and pin the key again."
        case .invalidAccount: return "This account needs its login, password, SteamID and mobile Steam Guard details."
        case .invalidToken: return "Steam did not return valid sessions for this account."
        case .accountChanged: return "The account or network settings changed. Grant access again."
        case .writeFailed: return "Couldn’t save the Cargo grant. Try again."
        }
    }
}

public struct CargoPublicKey: Codable, Equatable, Sendable {
    public enum Role: String, Codable, Sendable { case recipient, signer }
    public let format: String
    public let role: Role
    public let publicKey: Data
    public let fingerprint: String
    public init(role: Role, publicKey: Data) throws {
        guard publicKey.count == 32 else { throw CargoHandoffError.invalidPairing }
        format = "cargo-pairing/1"; self.role = role; self.publicKey = publicKey
        fingerprint = Self.fingerprint(publicKey)
    }
    public init(data: Data, expectedRole: Role) throws {
        guard data.count <= 8192, let value = try? JSONDecoder().decode(Self.self, from: data),
              value.format == "cargo-pairing/1", value.role == expectedRole, value.publicKey.count == 32,
              value.fingerprint == Self.fingerprint(value.publicKey) else { throw CargoHandoffError.invalidPairing }
        self = value
    }
    public func encoded() throws -> Data {
        let encoder = JSONEncoder(); encoder.outputFormatting = [.sortedKeys]
        return try encoder.encode(self)
    }
    public static func fingerprint(_ key: Data) -> String {
        SHA256.hash(data: key).map { String(format: "%02x", $0) }.joined()
    }
    public var displayFingerprint: String {
        let characters = Array(fingerprint.prefix(32))
        return stride(from: 0, to: 32, by: 4).map { String(characters[$0..<$0+4]) }.joined(separator: " ")
    }
}

/// The returned file bytes are ciphertext. Metadata contains no account credentials.
public struct SealedCargoGrant: Sendable {
    public let fileName: String
    public let bytes: Data
    public let metadata: CargoGrant
    fileprivate init(fileName: String, bytes: Data, metadata: CargoGrant) {
        self.fileName = fileName; self.bytes = bytes; self.metadata = metadata
    }
}

/// Vault is the only writer. All credential-bearing data is sealed before reaching file APIs.
public struct CargoHandoff: Sendable {
    public let directory: URL
    var writer = AtomicFileWriter()
    public init(directory: URL = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0].appendingPathComponent("Cargo Handoff", isDirectory: true)) {
        self.directory = directory
    }
    public init(destination: CargoDestination) {
        self.init(directory: FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
            .appendingPathComponent(destination.displayName + " Handoff", isDirectory: true))
    }
    public static var cargoPublicURL: URL { cargoPublicURL(for: .cargo) }
    public static func cargoPublicURL(for destination: CargoDestination) -> URL {
        FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
            .appendingPathComponent(destination.displayName + "/pairing/cargo-recipient.pub")
    }
    public var signingPublicURL: URL { directory.appendingPathComponent("vault-signing.pub") }
    public static func fileName(steamID: String) -> String { CargoPublicKey.fingerprint(Data(steamID.utf8)) + ".grant" }
    private func url(steamID: String) -> URL { directory.appendingPathComponent(Self.fileName(steamID: steamID)) }
    public func exists(steamID: String) -> Bool {
        var metadata = stat()
        return lstat(url(steamID: steamID).path, &metadata) == 0 && metadata.st_mode & S_IFMT == S_IFREG
    }
    public static func signingPublicKey(_ pairing: CargoPairing) throws -> CargoPublicKey {
        guard pairing.signingPrivateKey.count == 32 else { throw CargoHandoffError.invalidPairing }
        return try CargoPublicKey(role: .signer, publicKey: Curve25519.Signing.PrivateKey(rawRepresentation: pairing.signingPrivateKey).publicKey.rawRepresentation)
    }
    public func publishSigner(_ pairing: CargoPairing) throws {
        try validateDirectory(create: true)
        try writer.write(Self.signingPublicKey(pairing).encoded(), to: signingPublicURL)
    }
    public func write(_ grant: SealedCargoGrant) throws {
        try validateDirectory(create: true)
        try writer.write(grant.bytes, to: directory.appendingPathComponent(grant.fileName))
    }
    public func revoke(steamID: String) throws {
        try validateDirectory(create: false)
        if Darwin.unlink(url(steamID: steamID).path) != 0 {
            if errno == ENOENT { return }
            throw CargoHandoffError.writeFailed
        }
        let descriptor = Darwin.open(directory.path, O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC)
        guard descriptor >= 0 else { throw CargoHandoffError.writeFailed }
        defer { Darwin.close(descriptor) }
        try AtomicFileWriter.flush(descriptor)
    }
    private func validateDirectory(create: Bool) throws {
        var metadata = stat()
        if lstat(directory.path, &metadata) == 0 {
            guard metadata.st_mode & S_IFMT == S_IFDIR else { throw CargoHandoffError.writeFailed }
        } else if errno != ENOENT { throw CargoHandoffError.writeFailed }
        else if create {
            try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
        }
    }
    public static func seal(account: Account, clientToken: Data, webToken: Data, pairing: CargoPairing,
                            route: ProxyEndpoint?, grantID: UUID = UUID(), at: Date = Date()) throws -> SealedCargoGrant {
        guard let steamID = account.steamID, steamID.utf8.count == 17, steamID.utf8.allSatisfy({ (48...57).contains($0) }),
              let secrets = account.guardSecrets, secrets.sharedSecretData?.count == 20, secrets.identitySecretData?.count == 20,
              let deviceID = secrets.deviceID, !deviceID.isEmpty else { throw CargoHandoffError.invalidAccount }
        guard let recipientBytes = pairing.cargoPublicKey, let fingerprint = pairing.cargoFingerprint,
              recipientBytes.count == 32, CargoPublicKey.fingerprint(recipientBytes) == fingerprint else { throw CargoHandoffError.pairingRequired }
        let client = try claims(clientToken, steamID: steamID, audiences: ["client", "web"])
        let web = try claims(webToken, steamID: steamID, audiences: ["mobile", "web"])
        let expires = min(client.expires, web.expires), issued = min(client.issued, web.issued)
        guard expires > at else { throw CargoHandoffError.invalidToken }
        let timestamp = ISO8601DateFormatter().string(from: at)
        let grantedAt = ISO8601DateFormatter().date(from: timestamp)!
        let metadata = CargoGrant(grantID: grantID, grantedAt: grantedAt, tokenExpiresAt: expires, destination: pairing.destination)
        let signer = try Curve25519.Signing.PrivateKey(rawRepresentation: pairing.signingPrivateKey)
        let senderFingerprint = CargoPublicKey.fingerprint(signer.publicKey.rawRepresentation)
        let fileName = Self.fileName(steamID: steamID)
        let header = ["cargo-handoff/1", "grant", grantID.uuidString, timestamp, senderFingerprint, fingerprint, String(fileName.dropLast(6))].joined(separator: "\n")
        var payload: [String:Any] = ["steamID":steamID, "vaultAccountID":account.id.uuidString, "label":account.displayName,
            "grantID":grantID.uuidString, "grantedAt":timestamp, "tokenIssuedAt":ISO8601DateFormatter().string(from: issued),
            "tokenExpiresAt":ISO8601DateFormatter().string(from: expires), "refreshTokenClient":String(decoding: clientToken, as: UTF8.self),
            "refreshTokenWeb":String(decoding: webToken, as: UTF8.self),
            "guard":["sharedSecret":secrets.sharedSecret, "identitySecret":secrets.identitySecret, "deviceID":deviceID]]
        if let route {
            _ = try route.validatedURL()
            payload["network"] = ["kind":route.kind.rawValue, "host":route.host, "port":Int(route.port)!, "username":route.username, "password":route.password]
        }
        var plain = try JSONSerialization.data(withJSONObject: payload, options: .sortedKeys)
        defer { plain.resetBytes(in: 0..<plain.count); payload.removeAll() }
        var sender = try HPKE.Sender(recipientKey: Curve25519.KeyAgreement.PublicKey(rawRepresentation: recipientBytes),
                                     ciphersuite: .Curve25519_SHA256_ChachaPoly, info: Data(header.utf8))
        let ciphertext = try sender.seal(plain, authenticating: Data(header.utf8))
        let signature = try signer.signature(for: Data((header + "\n").utf8) + sender.encapsulatedKey + ciphertext)
        let envelope: [String:Any] = ["format":"cargo-handoff/1", "kind":"grant", "grantID":grantID.uuidString, "createdAt":timestamp,
            "sender":senderFingerprint, "recipient":fingerprint, "encapsulatedKey":sender.encapsulatedKey.base64EncodedString(),
            "ciphertext":ciphertext.base64EncodedString(), "signature":signature.base64EncodedString()]
        return SealedCargoGrant(fileName: fileName, bytes: try JSONSerialization.data(withJSONObject: envelope, options: .sortedKeys), metadata: metadata)
    }
    private static func claims(_ token: Data, steamID: String, audiences: Set<String>) throws -> (issued: Date, expires: Date) {
        guard token.count <= 32768, let claims = JWT.payload(token), claims["sub"] as? String == steamID,
              let aud = claims["aud"] as? [String], audiences.isSubset(of: Set(aud)),
              let issuedNumber = claims["iat"] as? NSNumber, let expiresNumber = claims["exp"] as? NSNumber,
              CFGetTypeID(issuedNumber) != CFBooleanGetTypeID(), CFGetTypeID(expiresNumber) != CFBooleanGetTypeID(),
              issuedNumber.doubleValue.isFinite, expiresNumber.doubleValue.isFinite, issuedNumber.doubleValue < expiresNumber.doubleValue else { throw CargoHandoffError.invalidToken }
        return (Date(timeIntervalSince1970: issuedNumber.doubleValue), Date(timeIntervalSince1970: expiresNumber.doubleValue))
    }
}
