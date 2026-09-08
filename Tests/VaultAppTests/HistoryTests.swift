import XCTest
import AppKit
import CryptoKit
import VaultCore
@testable import VaultApp

final class HistoryTests: XCTestCase {
    @MainActor
    private struct Fixture {
        let root: URL
        let key = SymmetricKey(size: .bits256)
        let model: VaultModel
        init(accounts: [Account], history: HistoryDocument = HistoryDocument(),
             preferences: VaultPreferences = VaultPreferences(),
             authenticate: @escaping @MainActor (String) async throws -> Bool = { _ in true }) throws {
            root = FileManager.default.temporaryDirectory.appendingPathComponent("vault-history-test-\(UUID().uuidString)")
            let store = VaultStore(directory: root.appendingPathComponent("store"))
            let doc = VaultDocument(accounts: accounts)
            try store.save(doc, key: key)
            if !history.entries.isEmpty { try store.saveHistory(history, key: key) }
            model = VaultModel(store: store, key: key, document: doc, accountsDirectory: root.appendingPathComponent("inbox"), history: history, preferences: preferences, authenticate: authenticate)
        }
        func cleanUp() { try? FileManager.default.removeItem(at: root) }
        func file(_ name: String, text: String) throws -> URL {
            let url = root.appendingPathComponent(name)
            try Data(text.utf8).write(to: url)
            return url
        }
    }

    private func alice(attachments: [Attachment] = []) -> Account {
        Account(displayName: "Alice", login: "alice", password: "original",
                guardSecrets: GuardSecrets(sharedSecret: "AAECAwQFBgcICQoLDA0ODxAREhM=", identitySecret: "yMfGxcTDwsHAv769vLu6ubi3trU="),
                attachments: attachments)
    }

    @MainActor
    func testTypingCoalescesAndDoesNotWriteHistoryUntilIdle() async throws {
        let original = alice()
        let f = try Fixture(accounts: [original]); defer { f.cleanUp() }
        var edit = original
        edit.password = "a"
        f.model.update(edit)
        edit.password = "a long new password"
        f.model.update(edit)
        XCTAssertTrue(f.model.history?.entries.isEmpty == true)
        XCTAssertFalse(FileManager.default.fileExists(atPath: f.model.store.historyURL.path))
        XCTAssertEqual(try f.model.store.load(key: f.key).accounts[0].password, edit.password)
        try await Task.sleep(for: .milliseconds(2300))
        let entries = try XCTUnwrap(f.model.history?.entries)
        XCTAssertEqual(entries.count, 1)
        XCTAssertEqual(entries[0].kind, .changed)
        XCTAssertEqual(entries[0].before, original)
        XCTAssertEqual(entries[0].summary, "Password changed")
        XCTAssertEqual(try f.model.store.loadHistory(key: f.key).entries.count, 1)
        let bytes = try Data(contentsOf: f.model.store.historyURL)
        f.model.flushAllHistory()
        XCTAssertEqual(try Data(contentsOf: f.model.store.historyURL), bytes)
    }

    @MainActor
    func testNoOpSessionAndRevertedBurstProduceNoHistory() throws {
        let original = alice()
        let f = try Fixture(accounts: [original]); defer { f.cleanUp() }
        f.model.update(original)
        f.model.setSession(WebSession(steamID: "76561198000000001", accessToken: "a", refreshToken: "r"), for: original.id)
        var edit = original; edit.password = "temporary"
        f.model.update(edit)
        f.model.update(original)
        XCTAssertTrue(f.model.flushAllHistory())
        XCTAssertTrue(f.model.history?.entries.isEmpty == true)
        XCTAssertFalse(FileManager.default.fileExists(atPath: f.model.store.historyURL.path))
    }

    @MainActor
    func testSelectionCloseAndQuitFlushPendingEdits() throws {
        let original = alice()
        let bob = Account(displayName: "Bob", login: "bob")
        let f = try Fixture(accounts: [original, bob]); defer { f.cleanUp() }
        f.model.selectedID = original.id
        var edit = original; edit.password = "first"
        f.model.update(edit)
        f.model.selectedID = bob.id
        XCTAssertEqual(f.model.history?.entries.count, 1)
        edit.password = "second"; f.model.update(edit)
        NotificationCenter.default.post(name: NSWindow.willCloseNotification, object: nil)
        XCTAssertEqual(f.model.history?.entries.count, 2)
        edit.password = "third"; f.model.update(edit)
        NotificationCenter.default.post(name: NSApplication.willTerminateNotification, object: nil)
        XCTAssertEqual(try f.model.store.loadHistory(key: f.key).entries.count, 3)
    }

    @MainActor
    func testLockFlushesBeforeClearingHistoryAndSecrets() throws {
        let original = alice()
        let f = try Fixture(accounts: [original]); defer { f.cleanUp() }
        var edit = original; edit.password = "new"
        f.model.update(edit)
        f.model.lock()
        XCTAssertFalse(f.model.unlocked)
        XCTAssertNil(f.model.history)
        XCTAssertNil(f.model.document)
        XCTAssertNil(f.model.key)
        XCTAssertEqual(try f.model.store.loadHistory(key: f.key).entries.first?.before?.password, "original")
    }

    @MainActor
    func testRestoreVersionIsItselfUndoable() throws {
        let original = alice()
        let f = try Fixture(accounts: [original]); defer { f.cleanUp() }
        var edit = original; edit.password = "new"
        f.model.update(edit); f.model.flushAllHistory()
        let first = try XCTUnwrap(f.model.history?.entries.first)
        XCTAssertTrue(f.model.restoreVersion(entry: first))
        XCTAssertEqual(f.model.accounts[0].password, "original")
        XCTAssertEqual(f.model.history?.entries.count, 2)
        let undoRestore = try XCTUnwrap(f.model.history?.entries.last)
        XCTAssertEqual(undoRestore.before?.password, "new")
        XCTAssertTrue(f.model.restoreVersion(entry: undoRestore))
        XCTAssertEqual(f.model.accounts[0].password, "new")
    }

    @MainActor
    func testCreatedAndImportedEntriesUseCorrectBeforeSnapshots() throws {
        let original = Account(displayName: "Alice", login: "alice")
        let f = try Fixture(accounts: [original]); defer { f.cleanUp() }
        let bob = Account(displayName: "Bob", login: "bob")
        XCTAssertTrue(f.model.add(bob))
        XCTAssertEqual(f.model.history?.entries.last?.kind, .created)
        XCTAssertNil(f.model.history?.entries.last?.before)
        let file = try f.file("alice.txt", text: "Login: alice\nPassword: imported")
        XCTAssertEqual(f.model.importFiles(at: [file]).updated, 1)
        XCTAssertEqual(f.model.history?.entries.last?.kind, .imported)
        XCTAssertEqual(f.model.history?.entries.last?.before, original)
        let drop = try f.file("phone.txt", text: "Login: alice\nPhone: 123")
        f.model.absorb(files: [drop], folderName: "alice", into: original)
        XCTAssertEqual(f.model.history?.entries.last?.kind, .imported)
        XCTAssertEqual(f.model.history?.entries.last?.before?.password, "imported")
        XCTAssertFalse(FileManager.default.fileExists(atPath: drop.path))
    }

    @MainActor
    func testImportFlushesTypingAsASeparateChange() throws {
        let original = Account(displayName: "Alice", login: "alice")
        let f = try Fixture(accounts: [original]); defer { f.cleanUp() }
        var edit = original; edit.displayName = "Edited name"
        f.model.update(edit)
        let file = try f.file("alice.txt", text: "Login: alice\nPassword: imported")
        _ = f.model.importFiles(at: [file])
        XCTAssertEqual(f.model.history?.entries.map(\.kind), [.changed, .imported])
        XCTAssertEqual(f.model.history?.entries[0].before?.displayName, "Alice")
        XCTAssertEqual(f.model.history?.entries[1].before?.displayName, "Edited name")
    }

    @MainActor
    func testSoftDeleteRetainsBlobsAndRestoreKeepsIdentityAndGuard() async throws {
        let attachment = Attachment(filename: "file.bin", label: "File", byteCount: 3)
        let original = alice(attachments: [attachment])
        let f = try Fixture(accounts: [original]); defer { f.cleanUp() }
        let data = Data([0, 1, 2])
        try f.model.store.saveAttachment(data, id: attachment.id, key: f.key)
        f.model.selectedID = original.id
        let tick = f.model.accountsChangedTick
        let authorized = await f.model.authorize(.delete(original.id))
        XCTAssertTrue(authorized)
        f.model.delete(original)
        XCTAssertTrue(f.model.accounts.isEmpty)
        XCTAssertGreaterThan(f.model.accountsChangedTick, tick)
        let entry = try XCTUnwrap(f.model.deletedEntries.first)
        XCTAssertEqual(entry.before, original)
        XCTAssertEqual(try f.model.store.loadAttachment(id: attachment.id, key: f.key), data)
        XCTAssertTrue(f.model.restore(entry: entry))
        XCTAssertEqual(f.model.accounts[0].id, original.id)
        XCTAssertEqual(f.model.accounts[0].guardSecrets, original.guardSecrets)
        XCTAssertEqual(f.model.code(for: f.model.accounts[0]), f.model.code(for: original))
        XCTAssertEqual(f.model.selectedID, original.id)
        XCTAssertTrue(f.model.deletedEntries.isEmpty)
        XCTAssertEqual(f.model.history?.entries.last?.kind, .restored)
        XCTAssertFalse(f.model.restore(entry: entry)) // duplicate UUID
    }

    @MainActor
    func testCanceledAuthenticationAndUnauthenticatedDeleteDoNothing() async throws {
        let original = alice()
        let f = try Fixture(accounts: [original], authenticate: { _ in false }); defer { f.cleanUp() }
        f.model.delete(original)
        XCTAssertEqual(f.model.accounts, [original])
        let authorized = await f.model.authorize(.delete(original.id))
        XCTAssertFalse(authorized)
        f.model.delete(original)
        XCTAssertEqual(f.model.accounts, [original])
        XCTAssertTrue(f.model.history?.entries.isEmpty == true)
    }

    @MainActor
    func testAuthenticationApprovalIsBoundToActionAndInvalidatedByLock() async throws {
        let original = alice()
        let f = try Fixture(accounts: [original]); defer { f.cleanUp() }
        let authorized = await f.model.authorize(.delete(original.id))
        XCTAssertTrue(authorized)
        XCTAssertFalse(f.model.clearHistory())
        f.model.lock()
        f.model.delete(original)
        XCTAssertEqual(try f.model.store.load(key: f.key).accounts[0].id, original.id)
    }

    @MainActor
    func testRestoreRefusesCaseInsensitiveLoginConflict() async throws {
        let original = alice()
        let f = try Fixture(accounts: [original]); defer { f.cleanUp() }
        _ = await f.model.authorize(.delete(original.id)); f.model.delete(original)
        let entry = try XCTUnwrap(f.model.deletedEntries.first)
        let conflict = Account(displayName: "Other Alice", login: "ALICE", archived: true)
        XCTAssertTrue(f.model.add(conflict))
        XCTAssertFalse(f.model.restore(entry: entry))
        XCTAssertEqual(f.model.accounts, [conflict])
        XCTAssertTrue(f.model.errorMessage?.contains("Other Alice") == true)
    }

    @MainActor
    func testDeleteForeverRemovesAllSnapshotsAndUnreferencedBlobs() async throws {
        let attachment = Attachment(filename: "file.bin", label: "File", byteCount: 3)
        let original = alice(attachments: [attachment])
        let f = try Fixture(accounts: [original]); defer { f.cleanUp() }
        try f.model.store.saveAttachment(Data([0, 1, 2]), id: attachment.id, key: f.key)
        var edited = original; edited.password = "new"
        f.model.update(edited)
        _ = await f.model.authorize(.delete(original.id)); f.model.delete(original)
        XCTAssertEqual(f.model.history?.entries.map(\.kind), [.changed, .deleted])
        let entry = try XCTUnwrap(f.model.deletedEntries.first)
        XCTAssertFalse(f.model.deleteForever(entry: entry)) // a new authentication is required
        _ = await f.model.authorize(.deleteForever(entry.id))
        XCTAssertTrue(f.model.deleteForever(entry: entry))
        XCTAssertTrue(f.model.history?.entries.isEmpty == true)
        XCTAssertTrue(f.model.deletedEntries.isEmpty)
        XCTAssertThrowsError(try f.model.store.loadAttachment(id: attachment.id, key: f.key))
        XCTAssertFalse(f.model.restore(entry: entry))
    }

    @MainActor
    func testClearHistoryRetainsDeletedSnapshotsAndTheirAttachments() async throws {
        let activeAttachment = Attachment(filename: "a.bin", label: "A", byteCount: 1)
        let deletedAttachment = Attachment(filename: "b.bin", label: "B", byteCount: 1)
        let original = alice(attachments: [activeAttachment])
        let deleted = Account(displayName: "Bob", login: "bob", attachments: [deletedAttachment])
        let deletion = HistoryEntry(accountID: deleted.id, kind: .deleted, summary: "Deleted from no group", before: deleted)
        let f = try Fixture(accounts: [original], history: HistoryDocument(entries: [deletion])); defer { f.cleanUp() }
        for attachment in [activeAttachment, deletedAttachment] { try f.model.store.saveAttachment(Data([0]), id: attachment.id, key: f.key) }
        f.model.removeAttachment(activeAttachment, from: original)
        f.model.flushAllHistory()
        XCTAssertEqual(try f.model.store.loadAttachment(id: activeAttachment.id, key: f.key), Data([0]))
        _ = await f.model.authorize(.clearHistory)
        XCTAssertTrue(f.model.clearHistory())
        XCTAssertEqual(f.model.history?.entries, [deletion])
        XCTAssertThrowsError(try f.model.store.loadAttachment(id: activeAttachment.id, key: f.key))
        XCTAssertEqual(try f.model.store.loadAttachment(id: deletedAttachment.id, key: f.key), Data([0]))
    }

    @MainActor
    func testPurgeKeepsSharedBlobsAndFilesVaultDidNotCreate() async throws {
        let attachment = Attachment(filename: "shared.bin", label: "Shared", byteCount: 1)
        let original = alice(attachments: [attachment])
        let live = Account(displayName: "Bob", login: "bob", attachments: [attachment])
        let entry = HistoryEntry(accountID: original.id, kind: .deleted, summary: "Deleted", before: original)
        let f = try Fixture(accounts: [live], history: HistoryDocument(entries: [entry])); defer { f.cleanUp() }
        try f.model.store.saveAttachment(Data([0]), id: attachment.id, key: f.key)
        let other = f.model.store.attachmentsDirectory.appendingPathComponent("manual.bin")
        try Data("manual".utf8).write(to: other)
        _ = await f.model.authorize(.deleteForever(entry.id))
        XCTAssertTrue(f.model.deleteForever(entry: entry))
        XCTAssertEqual(try f.model.store.loadAttachment(id: attachment.id, key: f.key), Data([0]))
        XCTAssertEqual(try Data(contentsOf: other), Data("manual".utf8))
    }

    @MainActor
    func testRetentionDefaultsToForeverAndOnlyPurgesExpiredDeletedAccountsWhenEnabled() throws {
        let active = alice()
        let oldDeleted = Account(displayName: "Old", login: "old")
        let recentDeleted = Account(displayName: "Recent", login: "recent")
        let now = Date()
        let entries = [
            HistoryEntry(accountID: active.id, kind: .changed, at: now.addingTimeInterval(-500 * 86400), summary: "Password changed", before: active),
            HistoryEntry(accountID: oldDeleted.id, kind: .deleted, at: now.addingTimeInterval(-100 * 86400), summary: "Deleted", before: oldDeleted),
            HistoryEntry(accountID: recentDeleted.id, kind: .deleted, at: now.addingTimeInterval(-20 * 86400), summary: "Deleted", before: recentDeleted)
        ]
        let history = HistoryDocument(entries: entries)
        let forever = try Fixture(accounts: [active], history: history); defer { forever.cleanUp() }
        forever.model.purgeExpiredDeleted(now: now)
        XCTAssertEqual(forever.model.history, history)
        var preferences = VaultPreferences(); preferences.deletedRetentionDays = 90
        let expiring = try Fixture(accounts: [active], history: history, preferences: preferences); defer { expiring.cleanUp() }
        expiring.model.purgeExpiredDeleted(now: now)
        XCTAssertEqual(expiring.model.history?.entries.map(\.accountID), [active.id, recentDeleted.id])
        XCTAssertEqual(expiring.model.accounts, [active])
    }

    @MainActor
    func testNormalExportDoesNotContainPastVersionsOrDeletedAccounts() throws {
        let active = alice()
        var old = active; old.password = "password-only-in-history"
        let deleted = Account(displayName: "Deleted", login: "deleted-only-in-history")
        let history = HistoryDocument(entries: [
            HistoryEntry(accountID: active.id, kind: .changed, summary: "Password changed", before: old),
            HistoryEntry(accountID: deleted.id, kind: .deleted, summary: "Deleted", before: deleted)
        ])
        let f = try Fixture(accounts: [active], history: history); defer { f.cleanUp() }
        let document = try XCTUnwrap(f.model.document)
        let bundle = try Exporter(store: f.model.store, key: f.key).bundle(document: document, accounts: document.accounts, includeAttachments: true)
        let bytes = try JSONEncoder().encode(bundle)
        XCTAssertNil(bytes.range(of: Data(old.password.utf8)))
        XCTAssertNil(bytes.range(of: Data(deleted.login.utf8)))
        XCTAssertEqual(bundle.accounts.count, 1)
    }

    @MainActor
    func testDroppedFilesDoNotAutomaticallyRecreateDeletedAccount() throws {
        let deleted = alice()
        let entry = HistoryEntry(accountID: deleted.id, kind: .deleted, summary: "Deleted", before: deleted)
        let f = try Fixture(accounts: [], history: HistoryDocument(entries: [entry])); defer { f.cleanUp() }
        let folder = f.model.folder(for: deleted)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        let file = folder.appendingPathComponent("alice.txt")
        try Data("Login: alice\nPassword: new".utf8).write(to: file)
        try FileManager.default.setAttributes([.modificationDate: Date().addingTimeInterval(-10)], ofItemAtPath: file.path)
        f.model.scanAccountFolders()
        XCTAssertTrue(f.model.accounts.isEmpty)
        XCTAssertTrue(FileManager.default.fileExists(atPath: file.path))
        XCTAssertTrue(f.model.statusMessage?.contains("restore the deleted account") == true)
    }

    @MainActor
    func testHistorySaveFailureKeepsDroppedFileAndLiveAccount() throws {
        let original = Account(displayName: "Alice", login: "alice")
        let f = try Fixture(accounts: [original]); defer { f.cleanUp() }
        try FileManager.default.createDirectory(at: f.model.store.historyURL, withIntermediateDirectories: true)
        let file = try f.file("alice.txt", text: "Login: alice\nPassword: new")
        f.model.absorb(files: [file], folderName: "alice", into: original)
        XCTAssertTrue(FileManager.default.fileExists(atPath: file.path))
        XCTAssertEqual(f.model.accounts, [original])
        XCTAssertTrue(f.model.history?.entries.isEmpty == true)
    }
}
