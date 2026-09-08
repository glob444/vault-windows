import XCTest
import CryptoKit
@testable import VaultCore

final class VaultStorageTests: XCTestCase {
    private final class Fixture {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("vault-startup-\(UUID())")
        var store: VaultStore { VaultStore(directory: root) }
        var savedKey: SymmetricKey?
        var creates = 0
        func load() -> (SymmetricKey, KeyProtection)? { savedKey.map { ($0, .loginKeychain) } }
        func create() -> (SymmetricKey, KeyProtection) {
            creates += 1
            let key = SymmetricKey(size: .bits256)
            savedKey = key
            return (key, .loginKeychain)
        }
        func open() throws -> VaultStorage.Opened {
            try VaultStorage(store: store).open(loadKey: load, createKey: create)
        }
        deinit { try? FileManager.default.removeItem(at: root) }
    }

    func testFirstLaunchAndReopenKeepSameKeyAndData() throws {
        let f = Fixture()
        let first = try f.open()
        let account = Account(displayName: "Fixture", login: "fixture", password: "saved-password")
        try f.store.save(VaultDocument(accounts: [account]), key: first.key)
        let bytes = try Data(contentsOf: f.store.documentURL)
        let next = try f.open()
        XCTAssertEqual(next.key, first.key)
        XCTAssertEqual(next.document.accounts.first?.password, account.password)
        XCTAssertEqual(next.history, HistoryDocument())
        XCTAssertEqual(f.creates, 1)
        XCTAssertEqual(try Data(contentsOf: f.store.documentURL), bytes)
    }

    func testMissingKeyNeverCreatesReplacement() throws {
        let f = Fixture(); _ = try f.open()
        let bytes = try Data(contentsOf: f.store.documentURL)
        f.savedKey = nil
        XCTAssertThrowsError(try f.open()) { XCTAssertEqual($0 as? VaultStorageError, .missingKey) }
        XCTAssertEqual(f.creates, 1)
        XCTAssertNil(f.savedKey)
        XCTAssertEqual(try Data(contentsOf: f.store.documentURL), bytes)
    }

    func testMissingDocumentPreservesHistoryBackupsAttachmentsAndKey() throws {
        for survivor in ["history.bin", "backups/vault-prior.bin", "attachments/blob.bin", ".interrupted.tmp"] {
            let f = Fixture(); let first = try f.open()
            let surviving = f.root.appendingPathComponent(survivor)
            try FileManager.default.createDirectory(at: surviving.deletingLastPathComponent(), withIntermediateDirectories: true)
            let bytes = try Data(contentsOf: f.store.documentURL)
            try bytes.write(to: surviving)
            try FileManager.default.removeItem(at: f.store.documentURL)
            for keyPresent in [true, false] {
                f.savedKey = keyPresent ? first.key : nil
                XCTAssertThrowsError(try f.open())
                XCTAssertEqual(f.creates, 1)
                XCTAssertFalse(f.store.exists)
                XCTAssertEqual(try Data(contentsOf: surviving), bytes)
            }
        }
    }

    func testSurvivingKeyAlonePreventsSilentReset() throws {
        let f = Fixture(); _ = try f.open()
        try FileManager.default.removeItem(at: f.root)
        XCTAssertThrowsError(try f.open()) { XCTAssertEqual($0 as? VaultStorageError, .missingDocument) }
        XCTAssertFalse(f.store.exists)
        XCTAssertEqual(f.creates, 1)
    }

    func testDocumentRemovedDuringKeychainPromptIsNotRecreated() throws {
        let f = Fixture(); _ = try f.open()
        XCTAssertThrowsError(try VaultStorage(store: f.store).open(loadKey: {
            try FileManager.default.removeItem(at: f.store.documentURL)
            return f.load()
        }, createKey: f.create))
        XCTAssertFalse(f.store.exists)
        XCTAssertEqual(f.creates, 1)
    }

    func testUnreadableStoreDoesNotCreateKey() throws {
        let f = Fixture()
        try Data("not a directory".utf8).write(to: f.root)
        XCTAssertThrowsError(try f.open())
        XCTAssertEqual(f.creates, 0)
    }

    func testNewKeyMustBeVerifiedBeforeDocumentCreation() throws {
        let f = Fixture()
        let storage = VaultStorage(store: f.store)
        XCTAssertThrowsError(try storage.open(loadKey: { nil }, createKey: { (SymmetricKey(size: .bits256), .userPresence) })) {
            XCTAssertEqual($0 as? VaultStorageError, .keyNotSaved)
        }
        var reads = 0
        XCTAssertThrowsError(try storage.open(loadKey: {
            reads += 1
            return reads == 1 ? nil : (SymmetricKey(size: .bits256), .loginKeychain)
        }, createKey: f.create)) { XCTAssertEqual($0 as? VaultStorageError, .keyNotSaved) }
        XCTAssertFalse(f.store.exists)
    }

    func testKeychainFailureAndInvalidKeyCannotOverwriteVault() throws {
        let f = Fixture(); _ = try f.open()
        let bytes = try Data(contentsOf: f.store.documentURL)
        XCTAssertThrowsError(try VaultStorage(store: f.store).open(
            loadKey: { throw CocoaError(.userCancelled) }, createKey: f.create))
        f.savedKey = SymmetricKey(data: Data(repeating: 1, count: 16))
        XCTAssertThrowsError(try f.open()) { XCTAssertEqual($0 as? VaultStorageError, .invalidKey) }
        f.savedKey = SymmetricKey(size: .bits256)
        XCTAssertThrowsError(try f.open()) { XCTAssertEqual($0 as? VaultStoreError, .authenticationFailed) }
        XCTAssertEqual(f.creates, 1)
        XCTAssertEqual(try Data(contentsOf: f.store.documentURL), bytes)
    }

    func testCorruptDocumentOrHistoryNeverResetsFiles() throws {
        for corruptHistory in [false, true] {
            let f = Fixture(); _ = try f.open()
            let url = corruptHistory ? f.store.historyURL : f.store.documentURL
            let broken = Data("truncated encrypted file".utf8)
            try broken.write(to: url)
            let documentBytes = try Data(contentsOf: f.store.documentURL)
            XCTAssertThrowsError(try f.open())
            XCTAssertEqual(try Data(contentsOf: url), broken)
            XCTAssertEqual(try Data(contentsOf: f.store.documentURL), documentBytes)
            XCTAssertEqual(f.creates, 1)
        }
    }
}
