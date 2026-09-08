import XCTest
@testable import VaultCore

/// All data here is invented. The tests build an SDA-style store in a temp
/// folder with the same PBKDF2 + AES-CBC scheme and read it back.
final class SDAImportTests: XCTestCase {
    let sampleMaFile = """
    {"shared_secret":"AAECAwQFBgcICQoLDA0ODxAREhMU","serial_number":"1234567890","revocation_code":"R12345",
     "uri":"otpauth://totp/Steam:harbor01?secret=AAAA&issuer=Steam","server_time":1700000000,
     "account_name":"harbor01","token_gid":"abc","identity_secret":"FBQTEhEQDw4NDAsKCQgHBgUEAwIBAA=",
     "secret_1":"x","status":1,"device_id":"android:ca748b58-133d-73d0-adcd-109baa02c0fa","fully_enrolled":true,
     "Session":{"SteamID":76561198000000001}}
    """

    func makeStore(encrypted: Bool, passkey: String = "hunter2") throws -> URL {
        let dir = FileManager.default.temporaryDirectory.appendingPathComponent("vault-sda-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        let plain = Data(sampleMaFile.utf8)
        var entry = SDAManifest.Entry(filename: "76561198000000001.maFile", steamID: "76561198000000001")
        if encrypted {
            let salt = Data((0..<8).map { _ in UInt8.random(in: 0...255) })
            let iv = Data((0..<16).map { _ in UInt8.random(in: 0...255) })
            let ct = try SDACrypto.encrypt(plaintext: plain, passkey: passkey, salt: salt, iv: iv)
            entry.encryptionSalt = salt.base64EncodedString()
            entry.encryptionIV = iv.base64EncodedString()
            try Data(ct.base64EncodedString().utf8).write(to: dir.appendingPathComponent(entry.filename))
        } else {
            try plain.write(to: dir.appendingPathComponent(entry.filename))
        }
        let manifest = SDAManifest(encrypted: encrypted, entries: [entry])
        try JSONEncoder().encode(manifest).write(to: dir.appendingPathComponent("manifest.json"))
        return dir
    }

    func testDeriveKeyIsDeterministicAnd32Bytes() {
        let salt = Data([1, 2, 3, 4, 5, 6, 7, 8])
        let a = SDACrypto.deriveKey(passkey: "pass", salt: salt)
        let b = SDACrypto.deriveKey(passkey: "pass", salt: salt)
        XCTAssertEqual(a, b)
        XCTAssertEqual(a.count, 32)
        XCTAssertNotEqual(a, SDACrypto.deriveKey(passkey: "pass2", salt: salt))
    }

    func testEncryptDecryptRoundTrip() throws {
        let salt = Data(repeating: 7, count: 8), iv = Data(repeating: 9, count: 16)
        let ct = try SDACrypto.encrypt(plaintext: Data("hello sda".utf8), passkey: "k", salt: salt, iv: iv)
        XCTAssertEqual(ct.count, 16) // one padded block
        let pt = try SDACrypto.decrypt(ciphertext: ct, passkey: "k", salt: salt, iv: iv)
        XCTAssertEqual(String(decoding: pt, as: UTF8.self), "hello sda")
    }

    func testManifestParsesNumericAndStringSteamID() throws {
        let json = """
        {"encrypted":true,"first_run":false,"entries":[
          {"encryption_iv":"aXY=","encryption_salt":"c2FsdA==","filename":"a.maFile","steamid":76561198000000001},
          {"encryption_iv":null,"encryption_salt":null,"filename":"b.maFile","steamid":"76561198000000002"}]}
        """
        let m = try SDAManifest.parse(Data(json.utf8))
        XCTAssertTrue(m.encrypted)
        XCTAssertEqual(m.entries.map(\.steamID), ["76561198000000001", "76561198000000002"])
        XCTAssertEqual(m.entries[0].encryptionIV, "aXY=")
        XCTAssertNil(m.entries[1].encryptionSalt)
    }

    func testPlainStoreReads() throws {
        let dir = try makeStore(encrypted: false)
        defer { try? FileManager.default.removeItem(at: dir) }
        let store = try SDAStore(directory: dir)
        XCTAssertFalse(store.isEncrypted)
        XCTAssertEqual(store.count, 1)
        let data = try store.maFileData(for: store.manifest.entries[0], passkey: nil)
        let ma = try MaFile.parse(data)
        XCTAssertEqual(ma.accountName, "harbor01")
        XCTAssertEqual(ma.steamID, "76561198000000001")
    }

    func testEncryptedStoreReadsWithPasskey() throws {
        let dir = try makeStore(encrypted: true, passkey: "correct horse")
        defer { try? FileManager.default.removeItem(at: dir) }
        let store = try SDAStore(directory: dir)
        XCTAssertTrue(store.isEncrypted)
        XCTAssertTrue(store.verify(passkey: "correct horse"))
        XCTAssertFalse(store.verify(passkey: "battery staple"))
        let data = try store.maFileData(for: store.manifest.entries[0], passkey: "correct horse")
        XCTAssertEqual(try MaFile.parse(data).sharedSecret, "AAECAwQFBgcICQoLDA0ODxAREhMU")
        XCTAssertThrowsError(try store.maFileData(for: store.manifest.entries[0], passkey: "nope")) {
            XCTAssertEqual($0 as? SDAImportError, .wrongPasskey)
        }
    }

    func testFolderWithoutManifestIsAccepted() throws {
        let dir = FileManager.default.temporaryDirectory.appendingPathComponent("vault-sda-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: dir) }
        try Data(sampleMaFile.utf8).write(to: dir.appendingPathComponent("x.maFile"))
        try Data("junk".utf8).write(to: dir.appendingPathComponent("notes.txt"))
        let store = try SDAStore(directory: dir)
        XCTAssertFalse(store.isEncrypted)
        XCTAssertEqual(store.manifest.entries.map(\.filename), ["x.maFile"])
    }

    func testMissingFolderThrows() {
        XCTAssertThrowsError(try SDAStore(directory: URL(fileURLWithPath: "/nonexistent/vault-sda-test"))) {
            XCTAssertEqual($0 as? SDAImportError, .folderNotFound)
        }
    }
}
