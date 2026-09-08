import XCTest
import CryptoKit
@testable import VaultCore

final class VaultRecoveryTests: XCTestCase {
    private final class Fixture {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("vault-recovery-\(UUID())")
        var store: VaultStore { VaultStore(directory: root.appendingPathComponent("Vault")) }
        var inbox: URL { root.appendingPathComponent("Accounts") }
        var recovery: VaultRecovery { VaultRecovery(store: store, accountsDirectory: inbox) }
        var key: SymmetricKey? = SymmetricKey(size: .bits256)
        var creates = 0, deletes = 0
        func load() -> (SymmetricKey, KeyProtection)? { key.map { ($0, .loginKeychain) } }
        func create() -> (SymmetricKey, KeyProtection) {
            creates += 1; key = SymmetricKey(size: .bits256)
            return (key!, .loginKeychain)
        }
        func delete() { deletes += 1; key = nil }
        func seed(inbox: Bool = true) throws {
            try store.save(VaultDocument(accounts: [Account(displayName: "Before", login: "before", password: "old")]), key: key!)
            if inbox {
                try FileManager.default.createDirectory(at: self.inbox, withIntermediateDirectories: true)
                try Data("pending inbox bytes".utf8).write(to: self.inbox.appendingPathComponent("pending.txt"))
            }
        }
        func archive() throws -> ArchiveRestore {
            try ArchiveRestore(bundle: ExportBundle(exportedAt: Date(), accounts: [ExportedAccount(
                displayName: "Restored", login: "restored", password: "recovered", steamID: nil, group: "Group",
                archived: false, fields: [], notes: "restored notes", maFileJSON: nil,
                attachments: [ExportedAttachment(filename: "proof.txt", label: "Proof", base64: Data("proof".utf8).base64EncodedString())])]))
        }
        func restore() throws -> VaultRecovery.Result { try recovery.restore(archive(), loadKey: load, createKey: create) }
        func reset() throws -> VaultRecovery.Result { try recovery.reset(loadKey: load, createKey: create, deleteKey: delete) }
        deinit { try? FileManager.default.removeItem(at: root) }
    }

    func testRestoreKeepsOriginalKeyFilesAndInboxThenReopensNormally() throws {
        let f = Fixture(); try f.seed()
        let oldKey = f.key, oldBytes = try Data(contentsOf: f.store.documentURL)
        let result = try f.restore()
        XCTAssertEqual(f.key, oldKey); XCTAssertEqual(f.creates, 0); XCTAssertEqual(f.deletes, 0)
        XCTAssertEqual(result.preservedDirectories.count, 2)
        let previous = VaultStore(directory: result.preservedDirectories[0])
        XCTAssertEqual(try Data(contentsOf: previous.documentURL), oldBytes)
        XCTAssertEqual(try Data(contentsOf: result.preservedDirectories[1].appendingPathComponent("pending.txt")), Data("pending inbox bytes".utf8))
        XCTAssertFalse(FileManager.default.fileExists(atPath: f.inbox.path))
        let reopened = try VaultStorage(store: f.store).open(loadKey: f.load, createKey: f.create)
        XCTAssertEqual(reopened.document.accounts.first?.password, "recovered")
        XCTAssertEqual(reopened.history, HistoryDocument())
        let attachment = try XCTUnwrap(reopened.document.accounts.first?.attachments.first)
        XCTAssertEqual(try f.store.loadAttachment(id: attachment.id, key: reopened.key), Data("proof".utf8))
    }

    func testRestoreWorksWithMissingKeyOrMissingFolder() throws {
        for missingKey in [false, true] {
            let f = Fixture(); try f.seed()
            if missingKey { f.key = nil }
            else { try FileManager.default.removeItem(at: f.store.directory) }
            _ = try f.restore()
            XCTAssertEqual(try f.store.load(key: f.key!).accounts.first?.login, "restored")
            XCTAssertEqual(f.creates, missingKey ? 1 : 0)
            XCTAssertEqual(f.deletes, 0)
        }
    }

    func testFailedStagingLeavesCurrentVaultAndInboxUntouched() throws {
        let f = Fixture(); try f.seed()
        let before = try Data(contentsOf: f.store.documentURL)
        var recovery = f.recovery
        recovery.makeStore = { directory in
            var store = VaultStore(directory: directory)
            store.fileWriter.synchronize = { _ in throw POSIXError(.ENOSPC) }
            return store
        }
        XCTAssertThrowsError(try recovery.restore(f.archive(), loadKey: f.load, createKey: f.create))
        XCTAssertEqual(try Data(contentsOf: f.store.documentURL), before)
        XCTAssertTrue(FileManager.default.fileExists(atPath: f.inbox.appendingPathComponent("pending.txt").path))
        XCTAssertEqual(try FileManager.default.contentsOfDirectory(atPath: f.root.path).sorted(), ["Accounts", "Vault"])
    }

    func testInstallFailureRestoresInboxAndPreservesOriginalVault() throws {
        let f = Fixture(); try f.seed()
        let before = try Data(contentsOf: f.store.documentURL)
        var recovery = f.recovery
        let move = recovery.move
        recovery.move = { from, to, swap in
            if to == f.store.directory { throw POSIXError(.EIO) }
            try move(from, to, swap)
        }
        XCTAssertThrowsError(try recovery.restore(f.archive(), loadKey: f.load, createKey: f.create))
        XCTAssertEqual(try Data(contentsOf: f.store.documentURL), before)
        XCTAssertTrue(FileManager.default.fileExists(atPath: f.inbox.appendingPathComponent("pending.txt").path))
    }

    func testFailureAfterSwapRollsBackOriginalDirectory() throws {
        let f = Fixture(); try f.seed(inbox: false)
        let before = try Data(contentsOf: f.store.documentURL)
        var recovery = f.recovery
        let synchronize = recovery.synchronize
        var calls = 0
        recovery.synchronize = { directory in
            calls += 1
            if calls == 1 { throw POSIXError(.EIO) }
            try synchronize(directory)
        }
        XCTAssertThrowsError(try recovery.restore(f.archive(), loadKey: f.load, createKey: f.create))
        XCTAssertEqual(try Data(contentsOf: f.store.documentURL), before)
        XCTAssertEqual(try FileManager.default.contentsOfDirectory(atPath: f.root.path), ["Vault"])
    }

    func testResetHandlesBothMissingKeyAndMissingFolder() throws {
        for missing in ["key", "folder", "neither"] {
            let f = Fixture(); try f.seed()
            let originalKey = f.key
            if missing == "key" { f.key = nil }
            if missing == "folder" { try FileManager.default.removeItem(at: f.store.directory) }
            let result = try f.reset()
            XCTAssertEqual(f.deletes, 1); XCTAssertEqual(f.creates, 1)
            XCTAssertNotEqual(f.key, originalKey)
            XCTAssertTrue(try f.store.load(key: f.key!).accounts.isEmpty)
            XCTAssertFalse(result.preservedDirectories.isEmpty)
            XCTAssertFalse(FileManager.default.fileExists(atPath: f.inbox.path))
            _ = try VaultStorage(store: f.store).open(loadKey: f.load, createKey: f.create)
            XCTAssertEqual(f.creates, 1)
        }
    }

    func testKeyDeletionFailureKeepsFilesAndDoesNotCreateKey() throws {
        let f = Fixture(); try f.seed()
        let before = try Data(contentsOf: f.store.documentURL), key = f.key
        XCTAssertThrowsError(try f.recovery.reset(loadKey: f.load, createKey: f.create,
                                                 deleteKey: { throw CocoaError(.userCancelled) }))
        XCTAssertEqual(f.key, key); XCTAssertEqual(f.creates, 0)
        XCTAssertEqual(try Data(contentsOf: f.store.documentURL), before)
        XCTAssertTrue(FileManager.default.fileExists(atPath: f.inbox.path))
        XCTAssertThrowsError(try f.recovery.reset(loadKey: f.load, createKey: f.create, deleteKey: {})) {
            XCTAssertEqual($0 as? VaultRecoveryError, .keyNotDeleted)
        }
        XCTAssertEqual(try Data(contentsOf: f.store.documentURL), before)
    }

    func testResetCreationFailurePreservesOldFilesAndCanBeRetried() throws {
        let f = Fixture(); try f.seed()
        let originalBytes = try Data(contentsOf: f.store.documentURL)
        XCTAssertThrowsError(try f.recovery.reset(loadKey: f.load,
            createKey: { throw POSIXError(.EIO) }, deleteKey: f.delete))
        XCTAssertFalse(f.store.exists)
        let folders = try FileManager.default.contentsOfDirectory(at: f.root, includingPropertiesForKeys: nil)
        let oldVault = try XCTUnwrap(folders.first { $0.lastPathComponent.hasPrefix("Vault Before Recovery") })
        XCTAssertEqual(try Data(contentsOf: oldVault.appendingPathComponent("vault.bin")), originalBytes)
        _ = try f.reset()
        XCTAssertTrue(try f.store.load(key: f.key!).accounts.isEmpty)
    }

    func testUnreadableOrUnverifiedKeyDoesNotReplaceExistingFiles() throws {
        let f = Fixture(); try f.seed()
        let before = try Data(contentsOf: f.store.documentURL)
        XCTAssertThrowsError(try f.recovery.restore(f.archive(), loadKey: { throw CocoaError(.userCancelled) }, createKey: f.create))
        XCTAssertThrowsError(try f.recovery.restore(f.archive(), loadKey: { nil }, createKey: f.create))
        XCTAssertEqual(try Data(contentsOf: f.store.documentURL), before)
    }
}
