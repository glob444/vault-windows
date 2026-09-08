import XCTest
import CryptoKit
@testable import VaultCore

final class CargoMetadataTests: XCTestCase {
    func testLegacyDocumentDecodesWithoutCargoFields() throws {
        let account = Account(displayName: "Fixture", login: "fixture")
        let legacy = VaultDocument(accounts: [account])
        let data = try JSONEncoder().encode(legacy)
        let object = try XCTUnwrap(JSONSerialization.jsonObject(with: data) as? [String:Any])
        XCTAssertNil(object["cargoPairing"])
        let decoded = try JSONDecoder().decode(VaultDocument.self, from: data)
        XCTAssertNil(decoded.cargoPairing)
        XCTAssertNil(decoded.accounts[0].cargoGrant)
        XCTAssertEqual(decoded, legacy)
    }

    func testEncryptedRoundTripAndAccountExportsExcludePairingPrivateKey() throws {
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent("vault-cargo-metadata-\(UUID().uuidString)")
        defer { try? FileManager.default.removeItem(at: directory) }
        let store = VaultStore(directory: directory), key = SymmetricKey(size: .bits256)
        let canary = Data("SYNTHETIC-CARGO-SIGNING-KEY-ONLY".utf8)
        var account = Account(displayName: "Fixture", login: "fixture", notes: "Preserved fixture", createdAt: Date(timeIntervalSince1970: 100), updatedAt: Date(timeIntervalSince1970: 100))
        account.cargoGrant = CargoGrant(grantID: UUID(), grantedAt: Date(timeIntervalSince1970: 100), tokenExpiresAt: Date(timeIntervalSince1970: 200))
        var document = VaultDocument(accounts: [account])
        document.cargoPairing = CargoPairing(signingPrivateKey: canary, cargoPublicKey: Data(repeating: 1, count: 32), cargoFingerprint: "public-fixture")
        try store.save(document, key: key)
        XCTAssertEqual(try store.load(key: key), document)
        let sealed = try Data(contentsOf: store.documentURL)
        XCTAssertNil(sealed.range(of: canary))
        XCTAssertNil(sealed.range(of: Data(canary.base64EncodedString().utf8)))
        let exported = try Exporter(store: store, key: key).bundle(document: document, accounts: document.accounts, includeAttachments: false)
        let exportBytes = try JSONEncoder().encode(exported)
        XCTAssertNil(exportBytes.range(of: Data("cargoPairing".utf8)))
        XCTAssertNil(exportBytes.range(of: Data("cargoGrant".utf8)))
        XCTAssertNil(exportBytes.range(of: Data(canary.base64EncodedString().utf8)))
        let pairing = try XCTUnwrap(document.cargoPairing)
        XCTAssertEqual(String(describing: pairing), "<CargoPairing: redacted>")
        XCTAssertEqual(String(reflecting: pairing), "<CargoPairing: redacted>")
        XCTAssertTrue(Mirror(reflecting: pairing).children.isEmpty)
    }

    func testGrantRegrantAndRevocationLabelsPreserveAllOtherAccountFields() {
        let before = Account(displayName: "Fixture", login: "fixture", password: "synthetic-password", notes: "Preserved notes")
        var granted = before
        granted.cargoGrant = CargoGrant(grantID: UUID(), grantedAt: Date(), tokenExpiresAt: .distantFuture)
        XCTAssertEqual(AccountDiff.changedFields(from: before, to: granted), ["Granted to Cargo"])
        XCTAssertEqual(AccountDiff.summary(from: before, to: granted), "Granted to Cargo")
        var regranted = granted
        regranted.cargoGrant?.grantID = UUID()
        XCTAssertEqual(AccountDiff.summary(from: granted, to: regranted), "Granted to Cargo")
        var revoked = regranted
        revoked.cargoGrant?.revokedAt = Date()
        XCTAssertEqual(AccountDiff.changedFields(from: regranted, to: revoked), ["Revoked from Cargo"])
        XCTAssertEqual(AccountDiff.summary(from: regranted, to: revoked), "Revoked from Cargo")
        revoked.cargoGrant = nil
        XCTAssertEqual(revoked, before)
        XCTAssertFalse(AccountDiff.summary(from: before, to: granted).contains(before.password))
    }
}
