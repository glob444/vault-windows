import XCTest
import CryptoKit
@testable import VaultCore

final class VaultStoreTests: XCTestCase {
    var dir: URL!
    var store: VaultStore!
    let key = SymmetricKey(size: .bits256)

    override func setUpWithError() throws {
        dir = FileManager.default.temporaryDirectory.appendingPathComponent("vault-test-\(UUID().uuidString)")
        store = VaultStore(directory: dir)
    }

    override func tearDownWithError() throws {
        try? FileManager.default.removeItem(at: dir)
    }

    func sampleDocument() -> VaultDocument {
        var doc = VaultDocument()
        let ma = try! MaFile.parse(Data(#"{"account_name":"sample","shared_secret":"AAECAwQFBgcICQoLDA0ODxAREhM=","identity_secret":"yMfGxcTDwsHAv769vLu6ubi3trU=","Session":{"SteamID":76561198000000001}}"#.utf8))
        var acct = Account(maFile: ma, rawJSON: "{}", groupID: doc.groups[0].id)
        acct.displayName = "Harbor 01"
        acct.password = "not-a-real-password"
        acct.fields = [Field(label: "Phone number", value: "+31 6 1234 4410")]
        acct.notes = "sample"
        doc.accounts = [acct]
        return doc
    }

    func testRoundTrip() throws {
        XCTAssertFalse(store.exists)
        let doc = sampleDocument()
        try store.save(doc, key: key)
        XCTAssertTrue(store.exists)
        let loaded = try store.load(key: key)
        XCTAssertEqual(loaded.accounts.count, 1)
        XCTAssertEqual(loaded.accounts[0].login, "sample")
        XCTAssertEqual(loaded.accounts[0].displayName, "Harbor 01")
        XCTAssertEqual(loaded.accounts[0].steamID, "76561198000000001")
        XCTAssertEqual(loaded.accounts[0].guardSecrets?.sharedSecret, "AAECAwQFBgcICQoLDA0ODxAREhM=")
        XCTAssertEqual(loaded.groups.map(\.name), ["Runners", "Main", "Holding"])
    }

    func testPlaintextNeverTouchesDisk() throws {
        try store.save(sampleDocument(), key: key)
        let raw = try Data(contentsOf: store.documentURL)
        XCTAssertEqual(raw.prefix(3), Data("VLT".utf8))
        for needle in ["sample", "AAECAwQFBgcI", "not-a-real-password", "+31 6"] {
            XCTAssertNil(raw.range(of: Data(needle.utf8)), "found plaintext \(needle)")
        }
        let perms = try FileManager.default.attributesOfItem(atPath: store.documentURL.path)[.posixPermissions] as? Int
        XCTAssertEqual(perms, 0o600)
    }

    func testWrongKeyAndTamperingAreRejected() throws {
        try store.save(sampleDocument(), key: key)
        XCTAssertThrowsError(try store.load(key: SymmetricKey(size: .bits256))) { e in
            XCTAssertEqual(e as? VaultStoreError, .authenticationFailed)
        }
        var raw = try Data(contentsOf: store.documentURL)
        raw[raw.count - 20] ^= 0xFF
        try raw.write(to: store.documentURL)
        XCTAssertThrowsError(try store.load(key: key)) { e in
            XCTAssertEqual(e as? VaultStoreError, .authenticationFailed)
        }
    }

    func testBadInputs() {
        XCTAssertThrowsError(try VaultStore.open(Data("VLT".utf8), key: key)) { XCTAssertEqual($0 as? VaultStoreError, .tooShort) }
        XCTAssertThrowsError(try VaultStore.open(Data(repeating: 0x41, count: 64), key: key)) { XCTAssertEqual($0 as? VaultStoreError, .badMagic) }
        var v2 = Data("VLT".utf8); v2.append(2); v2.append(Data(repeating: 0, count: 40))
        XCTAssertThrowsError(try VaultStore.open(v2, key: key)) { XCTAssertEqual($0 as? VaultStoreError, .unsupportedVersion(2)) }
    }

    func testAttachments() throws {
        let id = UUID()
        let payload = Data((0..<5000).map { UInt8($0 % 251) })
        try store.saveAttachment(payload, id: id, key: key)
        XCTAssertEqual(try store.loadAttachment(id: id, key: key), payload)
        try store.deleteAttachment(id: id)
        XCTAssertThrowsError(try store.loadAttachment(id: id, key: key))
    }

    private func backupFiles() throws -> [URL] {
        try FileManager.default.contentsOfDirectory(at: store.backupsDirectory, includingPropertiesForKeys: nil)
            .filter { $0.lastPathComponent.hasPrefix("vault-") && $0.pathExtension == "bin" }
            .sorted { $0.lastPathComponent < $1.lastPathComponent }
    }

    private func decodeBackup(_ url: URL) throws -> VaultDocument {
        let decoder = JSONDecoder()
        decoder.dateDecodingStrategy = .iso8601
        return try decoder.decode(VaultDocument.self, from: VaultStore.open(Data(contentsOf: url), key: key))
    }

    func testSecondSaveBacksUpFirstDocumentEncryptedWithPrivatePermissions() throws {
        var document = sampleDocument()
        document.accounts[0].notes = "first version"
        try store.save(document, key: key)
        XCTAssertFalse(FileManager.default.fileExists(atPath: store.backupsDirectory.path))
        let firstBytes = try Data(contentsOf: store.documentURL)
        document.accounts[0].notes = "second version"
        try store.save(document, key: key)
        let backups = try backupFiles()
        XCTAssertEqual(backups.count, 1)
        let backup = try XCTUnwrap(backups.first)
        XCTAssertEqual(try Data(contentsOf: backup), firstBytes)
        XCTAssertEqual(try decodeBackup(backup).accounts[0].notes, "first version")
        XCTAssertEqual(try store.load(key: key).accounts[0].notes, "second version")
        XCTAssertThrowsError(try VaultStore.open(Data(contentsOf: backup), key: SymmetricKey(size: .bits256)))
        XCTAssertEqual(try FileManager.default.attributesOfItem(atPath: backup.path)[.posixPermissions] as? Int, 0o600)
        XCTAssertEqual(try FileManager.default.attributesOfItem(atPath: store.backupsDirectory.path)[.posixPermissions] as? Int, 0o700)
    }

    func testRapidSavesKeepTenNewestBackupsWithoutNameCollisions() throws {
        var document = sampleDocument()
        for version in 0..<12 {
            document.accounts[0].notes = String(version)
            try store.save(document, key: key)
        }
        let backups = try backupFiles()
        XCTAssertEqual(backups.count, 10)
        XCTAssertEqual(try backups.map { try decodeBackup($0).accounts[0].notes }, (1...10).map(String.init))
        XCTAssertEqual(try store.load(key: key).accounts[0].notes, "11")
        for backup in backups {
            XCTAssertEqual(try FileManager.default.attributesOfItem(atPath: backup.path)[.posixPermissions] as? Int, 0o600)
        }
    }

    func testBackupFailureDoesNotReplaceCurrentVault() throws {
        var document = sampleDocument()
        try store.save(document, key: key)
        let original = try Data(contentsOf: store.documentURL)
        try Data("blocked".utf8).write(to: store.backupsDirectory)
        document.accounts[0].password = "new password"
        XCTAssertThrowsError(try store.save(document, key: key))
        XCTAssertEqual(try Data(contentsOf: store.documentURL), original)
    }

    func testBackupRotationLeavesUnrelatedFilesAlone() throws {
        try FileManager.default.createDirectory(at: store.backupsDirectory, withIntermediateDirectories: true)
        let other = store.backupsDirectory.appendingPathComponent("vault-manual.bin")
        try Data("manual backup".utf8).write(to: other)
        for _ in 0..<12 { try store.save(sampleDocument(), key: key) }
        XCTAssertEqual(try Data(contentsOf: other), Data("manual backup".utf8))
    }

    func testInitials() {
        XCTAssertEqual(Account(displayName: "Harbor 01", login: "x").initials, "H1")
        XCTAssertEqual(Account(displayName: "Main", login: "x").initials, "MA")
        XCTAssertEqual(Account(displayName: "Intake A", login: "x").initials, "IA")
        XCTAssertEqual(Account(displayName: "Spare 07", login: "x").initials, "S7")
    }
}
