import XCTest
import CryptoKit
@testable import VaultCore

final class ArchiveRestoreTests: XCTestCase {
    private func fixture() -> ExportBundle {
        let raw = #"{"account_name":"alice","shared_secret":"AQEBAQEBAQEBAQEBAQEBAQEBAQE=","identity_secret":"AgICAgICAgICAgICAgICAgICAgI=","revocation_code":"R12345","device_id":"android:fixture","Session":{"SteamID":"76561198000000001"},"extra":"keep verbatim"}"#
        return ExportBundle(exportedAt: Date(timeIntervalSince1970: 100), accounts: [
            ExportedAccount(displayName: "Alice", login: "alice", password: "fixture-password", steamID: "76561198000000001",
                            group: "Main", archived: true,
                            fields: [Field(label: "Wallet code · 2026-09-07", value: "AAAAA-BBBBB-CCCCC", kind: .secret)],
                            notes: "saved notes", maFileJSON: raw,
                            attachments: [ExportedAttachment(filename: "../../proof.bin", label: "Proof", base64: Data([0, 1, 255]).base64EncodedString()),
                                          ExportedAttachment(filename: "../../proof.bin", label: "Second proof", base64: Data([2, 3]).base64EncodedString())])])
    }

    func testRoundTripPreservesAllExportedValuesAndUsesSafeAttachmentPaths() throws {
        let bundle = fixture()
        let data = try Exporter.sealArchive(bundle, passphrase: "archive passphrase", iterations: 1000)
        let restored = try ArchiveRestore.open(data, passphrase: "archive passphrase")
        let account = try XCTUnwrap(restored.document.accounts.first)
        XCTAssertEqual(account.login, "alice")
        XCTAssertEqual(account.password, "fixture-password")
        XCTAssertTrue(account.archived)
        XCTAssertEqual(account.fields, bundle.accounts[0].fields)
        XCTAssertEqual(account.notes, "saved notes")
        XCTAssertEqual(account.guardSecrets?.maFileJSON, bundle.accounts[0].maFileJSON)
        XCTAssertEqual(account.guardSecrets?.revocationCode, "R12345")
        XCTAssertEqual(account.guardSecrets?.deviceID, "android:fixture")
        XCTAssertEqual(account.steamID, "76561198000000001")
        XCTAssertEqual(restored.document.groups.first?.name, "Main")
        XCTAssertEqual(restored.attachments.count, 2)
        XCTAssertEqual(Set(account.attachments.map(\.id)).count, 2)
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent("vault-archive-\(UUID())")
        defer { try? FileManager.default.removeItem(at: directory) }
        let store = VaultStore(directory: directory), key = SymmetricKey(size: .bits256)
        try restored.save(to: store, key: key)
        try restored.verify(in: store, key: key)
        let files = try FileManager.default.contentsOfDirectory(atPath: store.attachmentsDirectory.path)
        XCTAssertEqual(Set(files), Set(account.attachments.map { $0.id.uuidString + ".bin" }))
        let exportedAgain = try Exporter(store: store, key: key).bundle(document: restored.document, accounts: [account], includeAttachments: true)
        XCTAssertEqual(exportedAgain.accounts, bundle.accounts)
    }

    func testWrongPassphraseTamperingAndUnboundedKDFAreRejected() throws {
        let data = try Exporter.sealArchive(fixture(), passphrase: "correct", iterations: 1000)
        XCTAssertThrowsError(try ArchiveRestore.open(data, passphrase: "wrong"))
        var broken = data; broken[broken.count - 1] ^= 1
        XCTAssertThrowsError(try ArchiveRestore.open(broken, passphrase: "correct"))
        for byte: UInt8 in [0, 255] {
            broken = data
            broken.replaceSubrange(21..<25, with: Data(repeating: byte, count: 4))
            XCTAssertThrowsError(try ArchiveRestore.open(broken, passphrase: "correct")) {
                XCTAssertEqual($0 as? ExportError, .badArchive)
            }
        }
    }

    func testInvalidBundleVersionsDuplicatesAndAttachmentDataAreRejected() throws {
        var broken = fixture(); broken.version = 2
        XCTAssertThrowsError(try ArchiveRestore(bundle: broken))
        broken = fixture(); broken.format = "unrelated"
        XCTAssertThrowsError(try ArchiveRestore(bundle: broken))
        broken = fixture(); broken.accounts = []
        XCTAssertThrowsError(try ArchiveRestore(bundle: broken))
        broken = fixture(); broken.accounts.append(broken.accounts[0]); broken.accounts[1].login = "ALICE"
        XCTAssertThrowsError(try ArchiveRestore(bundle: broken))
        broken = fixture(); broken.accounts[0].attachments[0].base64 = "%%%"
        XCTAssertThrowsError(try ArchiveRestore(bundle: broken))
        broken = fixture(); broken.accounts[0].fields.append(broken.accounts[0].fields[0])
        XCTAssertThrowsError(try ArchiveRestore(bundle: broken))
    }

    func testMismatchedAuthenticatorIdentityDoesNotSilentlyImport() throws {
        var broken = fixture(); broken.accounts[0].login = "bob"
        XCTAssertThrowsError(try ArchiveRestore(bundle: broken))
        broken = fixture(); broken.accounts[0].steamID = "76561198000000002"
        XCTAssertThrowsError(try ArchiveRestore(bundle: broken))
        broken = fixture(); broken.accounts[0].maFileJSON = "truncated"
        XCTAssertThrowsError(try ArchiveRestore(bundle: broken))
    }

    func testGroupsArchivedAccountsAndAccountsWithoutGuardAreRestored() throws {
        var bundle = fixture()
        var other = bundle.accounts[0]
        other.login = "bob"; other.steamID = nil; other.maFileJSON = nil; other.archived = false
        bundle.accounts.append(other)
        let restored = try ArchiveRestore(bundle: bundle)
        XCTAssertEqual(restored.document.groups.count, 1)
        XCTAssertEqual(restored.document.accounts[0].groupID, restored.document.accounts[1].groupID)
        XCTAssertNil(restored.document.accounts[1].guardSecrets)
        XCTAssertFalse(restored.document.accounts[1].archived)
    }
}
