import XCTest
import CryptoKit
@testable import VaultCore

final class CargoHandoffTests: XCTestCase {
    func testWriterRoundTripAndSharedVector() throws {
        let fixture = try CargoWriterFixture()
        let sealed = try fixture.seal()
        let opened = try fixture.open(sealed)
        XCTAssertEqual(opened["steamID"] as? String, fixture.account.steamID)
        XCTAssertEqual(opened["grantID"] as? String, sealed.metadata.grantID.uuidString)
        XCTAssertEqual(opened["refreshTokenClient"] as? String, String(decoding: fixture.client, as: UTF8.self))
        XCTAssertEqual(opened["refreshTokenWeb"] as? String, String(decoding: fixture.web, as: UTF8.self))
        for forbidden in ["login", "password", "webSession", "notes", "fields", "attachments", "revocationCode"] { XCTAssertNil(opened[forbidden]) }
        let guardFields = try XCTUnwrap(opened["guard"] as? [String:Any])
        XCTAssertNil(guardFields["revocationCode"])
        let vector: [String:Any] = ["producer":"VaultCore.CargoHandoff", "synthetic":true, "now":1000,
            "recipientPrivateKey":fixture.recipient.rawRepresentation.base64EncodedString(),
            "signerPublicKey":try CargoHandoff.signingPublicKey(fixture.pairing).publicKey.base64EncodedString(),
            "fileName":sealed.fileName, "envelope":try JSONSerialization.jsonObject(with: sealed.bytes),
            "expectedSteamID":fixture.account.steamID!, "expectedLabel":fixture.account.displayName]
        if let destination = ProcessInfo.processInfo.environment["CARGO_VECTOR_OUTPUT"] {
            try JSONSerialization.data(withJSONObject: vector, options: [.sortedKeys, .prettyPrinted]).write(to: URL(fileURLWithPath: destination), options: .atomic)
        }
    }
    func testSharedVectorSignatureAndDecryption() throws {
        let url = try XCTUnwrap(Bundle.module.url(forResource: "cargo-handoff-vectors", withExtension: "json", subdirectory: "Fixtures"))
        let vector = try XCTUnwrap(JSONSerialization.jsonObject(with: Data(contentsOf: url)) as? [String:Any])
        XCTAssertEqual(vector["synthetic"] as? Bool, true)
        XCTAssertEqual(vector["producer"] as? String, "VaultCore.CargoHandoff")
        let envelope = try XCTUnwrap(vector["envelope"] as? [String:Any])
        let fileName = try XCTUnwrap(vector["fileName"] as? String)
        let fields = try ["format", "kind", "grantID", "createdAt", "sender", "recipient"].map { try XCTUnwrap(envelope[$0] as? String) }
        let header = (fields + [String(fileName.dropLast(6))]).joined(separator: "\n")
        func data(_ object: [String:Any], _ key: String) throws -> Data { try XCTUnwrap(Data(base64Encoded: try XCTUnwrap(object[key] as? String))) }
        let encapsulated = try data(envelope, "encapsulatedKey"), ciphertext = try data(envelope, "ciphertext")
        let publicKey = try Curve25519.Signing.PublicKey(rawRepresentation: data(vector, "signerPublicKey"))
        let signed = Data((header + "\n").utf8) + encapsulated + ciphertext
        XCTAssertTrue(try publicKey.isValidSignature(data(envelope, "signature"), for: signed))
        var changed = signed; changed[changed.count - 1] ^= 1
        XCTAssertFalse(try publicKey.isValidSignature(data(envelope, "signature"), for: changed))
        let recipientKey = try Curve25519.KeyAgreement.PrivateKey(rawRepresentation: data(vector, "recipientPrivateKey"))
        var recipient = try HPKE.Recipient(privateKey: recipientKey, ciphersuite: .Curve25519_SHA256_ChachaPoly, info: Data(header.utf8), encapsulatedKey: encapsulated)
        let payload = try XCTUnwrap(JSONSerialization.jsonObject(with: recipient.open(ciphertext, authenticating: Data(header.utf8))) as? [String:Any])
        XCTAssertEqual(payload["steamID"] as? String, vector["expectedSteamID"] as? String)
        XCTAssertEqual(payload["label"] as? String, vector["expectedLabel"] as? String)
    }
    func testFilesContainOnlyEncryptedGrantAndPublicSignerAndRevokeKeepsOtherFiles() throws {
        let fixture = try CargoWriterFixture(), root = FileManager.default.temporaryDirectory.appendingPathComponent("vault-handoff-\(UUID())")
        defer { try? FileManager.default.removeItem(at: root) }
        let handoff = CargoHandoff(directory: root)
        try handoff.publishSigner(fixture.pairing)
        let grant = try fixture.seal()
        try handoff.write(grant)
        XCTAssertTrue(handoff.exists(steamID: fixture.account.steamID!))
        let bytes = try Data(contentsOf: root.appendingPathComponent(grant.fileName))
        for secret in [fixture.client, fixture.web, Data(fixture.account.password.utf8), Data(fixture.account.guardSecrets!.sharedSecret.utf8)] { XCTAssertNil(bytes.range(of: secret)) }
        XCTAssertEqual(try FileManager.default.attributesOfItem(atPath: root.path)[.posixPermissions] as? Int, 0o700)
        XCTAssertEqual(try FileManager.default.attributesOfItem(atPath: root.appendingPathComponent(grant.fileName).path)[.posixPermissions] as? Int, 0o600)
        let publicBefore = try Data(contentsOf: handoff.signingPublicURL)
        try handoff.revoke(steamID: fixture.account.steamID!)
        try handoff.revoke(steamID: fixture.account.steamID!)
        XCTAssertFalse(handoff.exists(steamID: fixture.account.steamID!))
        XCTAssertEqual(try Data(contentsOf: handoff.signingPublicURL), publicBefore)
        XCTAssertEqual(try FileManager.default.contentsOfDirectory(atPath: root.path), ["vault-signing.pub"])
    }
    func testInvalidTokensAndPinsCannotProduceGrant() throws {
        let fixture = try CargoWriterFixture()
        XCTAssertThrowsError(try CargoHandoff.seal(account: fixture.account, clientToken: fixture.web, webToken: fixture.client, pairing: fixture.pairing, route: nil, at: fixture.now))
        let malformedBody = try JSONSerialization.data(withJSONObject: ["sub":fixture.account.steamID!, "aud":["client", "web"], "iat":true, "exp":2000]).base64EncodedString().replacingOccurrences(of: "=", with: "")
        XCTAssertThrowsError(try CargoHandoff.seal(account: fixture.account, clientToken: Data("e30.\(malformedBody).SYNTHETIC".utf8), webToken: fixture.web, pairing: fixture.pairing, route: nil, at: fixture.now))
        var pairing = fixture.pairing; pairing.cargoFingerprint = "wrong"
        XCTAssertThrowsError(try CargoHandoff.seal(account: fixture.account, clientToken: fixture.client, webToken: fixture.web, pairing: pairing, route: nil, at: fixture.now))
        var other = fixture.account; other.steamID = "76561198000000001"
        XCTAssertThrowsError(try CargoHandoff.seal(account: other, clientToken: fixture.client, webToken: fixture.web, pairing: fixture.pairing, route: nil, at: fixture.now))
        XCTAssertThrowsError(try CargoHandoff.seal(account: fixture.account, clientToken: fixture.client, webToken: fixture.web, pairing: fixture.pairing, route: nil, at: Date(timeIntervalSince1970: 2000)))
    }
}

struct CargoWriterFixture {
    let recipient = try! Curve25519.KeyAgreement.PrivateKey(rawRepresentation: Data(repeating: 0x33, count: 32))
    let now = Date(timeIntervalSince1970: 1000)
    let account: Account
    let pairing: CargoPairing
    let client: Data
    let web: Data
    init() throws {
        account = Account(id: UUID(uuidString: "AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE")!, displayName: "Synthetic writer fixture", login: "not-exported", password: "SYNTHETIC-PASSWORD",
            steamID: "76561198000000000", guardSecrets: GuardSecrets(sharedSecret: Data(repeating: 1, count: 20).base64EncodedString(), identitySecret: Data(repeating: 2, count: 20).base64EncodedString(), revocationCode: "NOT-EXPORTED", deviceID: "android:fixture"), notes: "NOT-EXPORTED")
        pairing = CargoPairing(signingPrivateKey: Data(repeating: 0x55, count: 32), cargoPublicKey: recipient.publicKey.rawRepresentation, cargoFingerprint: CargoPublicKey.fingerprint(recipient.publicKey.rawRepresentation))
        func token(_ aud: [String]) throws -> Data {
            let body = try JSONSerialization.data(withJSONObject: ["sub":"76561198000000000", "aud":aud, "iat":900, "exp":2000], options: .sortedKeys).base64EncodedString().replacingOccurrences(of: "+", with: "-").replacingOccurrences(of: "/", with: "_").replacingOccurrences(of: "=", with: "")
            return Data("e30.\(body).SYNTHETIC".utf8)
        }
        client = try token(["client", "web"]); web = try token(["mobile", "web"])
    }
    func seal() throws -> SealedCargoGrant {
        try CargoHandoff.seal(account: account, clientToken: client, webToken: web, pairing: pairing, route: nil, grantID: UUID(uuidString: "11111111-2222-3333-4444-555555555555")!, at: now)
    }
    func open(_ grant: SealedCargoGrant) throws -> [String:Any] {
        let envelope = try XCTUnwrap(JSONSerialization.jsonObject(with: grant.bytes) as? [String:Any])
        let fields = try ["format", "kind", "grantID", "createdAt", "sender", "recipient"].map { try XCTUnwrap(envelope[$0] as? String) }
        let header = (fields + [String(grant.fileName.dropLast(6))]).joined(separator: "\n")
        func bytes(_ field: String) throws -> Data { try XCTUnwrap(Data(base64Encoded: try XCTUnwrap(envelope[field] as? String))) }
        let encapsulated = try bytes("encapsulatedKey"), ciphertext = try bytes("ciphertext")
        let signer = try Curve25519.Signing.PrivateKey(rawRepresentation: pairing.signingPrivateKey).publicKey
        XCTAssertTrue(try signer.isValidSignature(bytes("signature"), for: Data((header + "\n").utf8) + encapsulated + ciphertext))
        var reader = try HPKE.Recipient(privateKey: recipient, ciphersuite: .Curve25519_SHA256_ChachaPoly, info: Data(header.utf8), encapsulatedKey: encapsulated)
        return try XCTUnwrap(JSONSerialization.jsonObject(with: reader.open(ciphertext, authenticating: Data(header.utf8))) as? [String:Any])
    }
}
