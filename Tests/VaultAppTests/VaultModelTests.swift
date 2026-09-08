import XCTest
import CryptoKit
@testable import VaultCore
@testable import VaultApp

final class VaultModelTests: XCTestCase {
    @MainActor
    func testFailedInstalledReadbackKeepsModelAndDiskOnPreviousVersion() throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("vault-model-readback-\(UUID())")
        defer { try? FileManager.default.removeItem(at: root) }
        var store = VaultStore(directory: root)
        let key = SymmetricKey(size: .bits256)
        let account = Account(displayName: "Fixture", login: "fixture", password: "original")
        let document = VaultDocument(accounts: [account])
        try store.save(document, key: key)
        let original = try Data(contentsOf: store.documentURL)
        let target = store.documentURL
        store.fileWriter.read = { url in url == target ? Data() : try Data(contentsOf: url) }
        let model = VaultModel(store: store, key: key, document: document, accountsDirectory: root.appendingPathComponent("inbox"))
        var proposed = document
        proposed.accounts[0].password = "unsaved change"
        XCTAssertFalse(model.persist(proposed))
        XCTAssertEqual(model.accounts[0].password, "original")
        XCTAssertEqual(model.errorMessage, VaultStoreError.writeVerificationFailed.localizedDescription)
        XCTAssertEqual(try Data(contentsOf: target), original)
        XCTAssertEqual(try store.load(key: key).accounts[0].password, "original")
    }

    @MainActor
    private func withModel(accounts: [Account], _ body: (VaultModel, URL, SymmetricKey) throws -> Void) throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("vault-model-test-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: root) }
        let key = SymmetricKey(size: .bits256)
        let store = VaultStore(directory: root.appendingPathComponent("store"))
        let document = VaultDocument(accounts: accounts)
        try store.save(document, key: key)
        let model = VaultModel(store: store, key: key, document: document, accountsDirectory: root.appendingPathComponent("inbox"))
        try body(model, root, key)
    }

    private func file(_ name: String, data: Data, in root: URL) throws -> URL {
        let url = root.appendingPathComponent(name)
        try data.write(to: url)
        return url
    }

    private func maFile(login: String, shared: String = "AAECAwQFBgcICQoLDA0ODxAREhM=") -> Data {
        Data("""
        {"account_name":"\(login)","shared_secret":"\(shared)","identity_secret":"yMfGxcTDwsHAv769vLu6ubi3trU=","Session":{"SteamID":"76561198000000001"}}
        """.utf8)
    }

    @MainActor
    func testWrongLoginMaFileStaysInFolderAndNamesItsOwner() throws {
        let alice = Account(displayName: "Alice", login: "alice")
        let bob = Account(displayName: "Bob", login: "bob")
        try withModel(accounts: [alice, bob]) { model, root, _ in
            let url = try file("bob.maFile", data: maFile(login: "bob"), in: root)
            model.absorb(files: [url], folderName: "alice", into: alice)
            XCTAssertEqual(model.accounts, [alice, bob])
            XCTAssertTrue(FileManager.default.fileExists(atPath: url.path))
            XCTAssertTrue(model.failedFolderFiles.contains(url.path))
            XCTAssertTrue(model.statusMessage?.contains("it belongs to bob") == true)
            XCTAssertTrue(model.statusMessage?.contains("Bob's folder") == true)
        }
    }

    @MainActor
    func testMatchingLoginIgnoresCase() throws {
        let alice = Account(displayName: "Alice", login: "Alice")
        try withModel(accounts: [alice]) { model, root, key in
            let url = try file("alice.maFile", data: maFile(login: "alice"), in: root)
            model.absorb(files: [url], folderName: "Alice", into: alice)
            XCTAssertFalse(FileManager.default.fileExists(atPath: url.path))
            let saved = try model.store.load(key: key).accounts[0]
            XCTAssertEqual(saved.id, alice.id)
            XCTAssertEqual(saved.login, "Alice")
            XCTAssertNotNil(saved.guardSecrets)
        }
    }

    @MainActor
    func testSecondGuardFileIsKept() throws {
        let alice = Account(displayName: "Alice", login: "alice", steamID: "76561198000000001",
                            guardSecrets: GuardSecrets(sharedSecret: "old", identitySecret: "old"))
        try withModel(accounts: [alice]) { model, root, _ in
            let url = try file("alice.maFile", data: maFile(login: "alice"), in: root)
            model.absorb(files: [url], folderName: "alice", into: alice)
            XCTAssertTrue(FileManager.default.fileExists(atPath: url.path))
            XCTAssertEqual(model.accounts, [alice])
            XCTAssertTrue(model.statusMessage?.contains("already have those values") == true)
        }
    }

    @MainActor
    func testNewFolderUsesParsedLoginAndRejectsAnotherLogin() throws {
        try withModel(accounts: []) { model, root, _ in
            let alice = try file("alice.maFile", data: maFile(login: "alice"), in: root)
            let bob = try file("bob.txt", data: Data("Login: bob\nPassword: b".utf8), in: root)
            model.absorb(files: [alice, bob], folderName: "Nickname", into: nil)
            XCTAssertEqual(model.accounts.count, 1)
            XCTAssertEqual(model.accounts[0].login, "alice")
            XCTAssertEqual(model.accounts[0].displayName, "Nickname")
            XCTAssertTrue(model.accounts[0].password.isEmpty)
            XCTAssertFalse(FileManager.default.fileExists(atPath: alice.path))
            XCTAssertTrue(FileManager.default.fileExists(atPath: bob.path))
        }
    }

    @MainActor
    func testDuplicateAddAndRenameAreRejectedIncludingArchivedAccounts() throws {
        let alice = Account(displayName: "Alice", login: "alice", archived: true)
        let bob = Account(displayName: "Bob", login: "bob")
        try withModel(accounts: [alice, bob]) { model, _, key in
            XCTAssertFalse(model.add(Account(displayName: "Another Alice", login: "ALICE")))
            XCTAssertTrue(model.errorMessage?.contains("already exists (Alice)") == true)
            var renamed = bob
            renamed.login = "Alice"
            model.update(renamed)
            XCTAssertEqual(model.accounts, [alice, bob])
            XCTAssertEqual(try model.store.load(key: key).accounts.map(\.login), ["alice", "bob"])
        }
    }

    @MainActor
    func testLoginConflictIgnoresCaseEmptyLoginsAndOwnID() throws {
        let alice = Account(displayName: "Alice", login: "alice")
        let blank = Account(displayName: "Blank", login: "")
        try withModel(accounts: [alice, blank]) { model, _, _ in
            XCTAssertEqual(model.loginConflict("ALICE")?.id, alice.id)
            XCTAssertEqual(model.loginConflict(" alice ")?.id, alice.id)
            XCTAssertNil(model.loginConflict("Alice", excluding: alice.id))
            XCTAssertNil(model.loginConflict(""))
            XCTAssertNil(model.loginConflict("  "))
            XCTAssertTrue(model.add(Account(displayName: "Bob", login: "bob")))
            XCTAssertEqual(model.accounts.count, 3)
        }
    }

    @MainActor
    func testLegacyDuplicateWarningAppearsOnlyOnceAndDoesNotMergeAccounts() throws {
        let accounts = [Account(displayName: "First", login: "alice"), Account(displayName: "Second", login: "Alice")]
        try withModel(accounts: accounts) { model, root, _ in
            model.warnAboutDuplicateLogins()
            XCTAssertTrue(model.errorMessage?.contains("alice (First, Second)") == true)
            model.errorMessage = nil
            model.warnAboutDuplicateLogins()
            XCTAssertNil(model.errorMessage)
            let url = try file("alice.txt", data: Data("Login: alice\nPassword: x".utf8), in: root)
            let summary = model.importFiles(at: [url])
            XCTAssertEqual(summary.failed.count, 1)
            XCTAssertEqual(model.accounts, accounts)
            model.absorb(files: [url], folderName: "alice", into: accounts[0])
            XCTAssertEqual(model.accounts, accounts)
            XCTAssertTrue(FileManager.default.fileExists(atPath: url.path))
        }
    }

    @MainActor
    func testNewNicknameFolderCannotCreateDuplicateLogin() throws {
        let alice = Account(displayName: "Alice", login: "alice")
        try withModel(accounts: [alice]) { model, root, _ in
            let url = try file("alice.maFile", data: maFile(login: "alice"), in: root)
            model.absorb(files: [url], folderName: "Nickname", into: nil)
            XCTAssertEqual(model.accounts, [alice])
            XCTAssertTrue(FileManager.default.fileExists(atPath: url.path))
            XCTAssertTrue(model.statusMessage?.contains("already belongs to Alice") == true)
        }
    }

    @MainActor
    func testSelectedAccountRefreshesAfterImportAndUnchangedUpdateDoesNotSave() throws {
        let alice = Account(displayName: "Alice", login: "alice", updatedAt: Date(timeIntervalSince1970: 100))
        try withModel(accounts: [alice]) { model, root, key in
            model.selectedID = alice.id
            let tick = model.accountsChangedTick
            let url = try file("alice.txt", data: Data("Login: alice\nPassword: x\nPhone: 123".utf8), in: root)
            XCTAssertEqual(model.importFiles(at: [url]).updated, 1)
            let fresh = try XCTUnwrap(model.selected)
            XCTAssertEqual(fresh.password, "x")
            XCTAssertEqual(fresh.fields.first?.value, "123")
            XCTAssertGreaterThan(model.accountsChangedTick, tick)
            let afterImport = model.accountsChangedTick
            let stored = try Data(contentsOf: model.store.documentURL)
            var copy = fresh
            copy.updatedAt = .distantPast
            model.update(copy)
            XCTAssertEqual(model.selected?.updatedAt, fresh.updatedAt)
            XCTAssertEqual(model.accountsChangedTick, afterImport)
            XCTAssertEqual(try Data(contentsOf: model.store.documentURL), stored)
            copy.notes = "Typed after the editor reloaded"
            model.update(copy)
            XCTAssertEqual(try model.store.load(key: key).accounts[0].password, "x")
            XCTAssertEqual(model.selected?.fields, fresh.fields)
        }
    }

    @MainActor
    func testModelMutationsNotifyEditorsAndPreserveCurrentSession() throws {
        let alice = Account(displayName: "Alice", login: "alice")
        try withModel(accounts: [alice]) { model, root, _ in
            model.selectedID = alice.id
            var tick = model.accountsChangedTick
            let session = WebSession(steamID: "76561198000000001", accessToken: "access", refreshToken: "refresh")
            model.setSession(session, for: alice.id)
            XCTAssertGreaterThan(model.accountsChangedTick, tick)
            tick = model.accountsChangedTick
            model.update(alice) // a stale session alone must not trigger a save
            XCTAssertEqual(model.selected?.webSession, session)
            XCTAssertEqual(model.accountsChangedTick, tick)
            var archived = try XCTUnwrap(model.selected)
            archived.archived = true
            model.update(archived)
            XCTAssertGreaterThan(model.accountsChangedTick, tick)
            tick = model.accountsChangedTick
            model.updateGroups([])
            XCTAssertGreaterThan(model.accountsChangedTick, tick)
            tick = model.accountsChangedTick
            let url = try file("alice.txt", data: Data("Login: alice\nPhone: 123".utf8), in: root)
            model.absorb(files: [url], folderName: "alice", into: alice)
            XCTAssertGreaterThan(model.accountsChangedTick, tick)
            tick = model.accountsChangedTick
            XCTAssertEqual(model.importMaFileData([(name: "bob.maFile", data: maFile(login: "bob"))]).imported, 1)
            XCTAssertGreaterThan(model.accountsChangedTick, tick)
        }
    }

    @MainActor
    func testRenameRemovesEmptyOldFolder() throws {
        let alice = Account(displayName: "Alice", login: "alice")
        try withModel(accounts: [alice]) { model, _, key in
            let source = model.folder(for: alice)
            try FileManager.default.createDirectory(at: source, withIntermediateDirectories: true)
            var renamed = alice
            renamed.login = "newalice"
            model.update(renamed)
            XCTAssertFalse(FileManager.default.fileExists(atPath: source.path))
            XCTAssertEqual(try model.store.load(key: key).accounts[0].login, "newalice")
        }
    }

    @MainActor
    func testRenameMovesNonemptyFolderAndClearsSkippedPaths() throws {
        let alice = Account(displayName: "Alice", login: "alice")
        try withModel(accounts: [alice]) { model, _, _ in
            let source = model.folder(for: alice)
            try FileManager.default.createDirectory(at: source, withIntermediateDirectories: true)
            let payload = Data("keep these bytes".utf8)
            let url = try file("pending.txt", data: payload, in: source)
            model.failedFolderFiles.insert(url.path)
            var renamed = alice
            renamed.login = "newalice"
            model.update(renamed)
            XCTAssertFalse(FileManager.default.fileExists(atPath: source.path))
            XCTAssertEqual(try Data(contentsOf: model.folder(for: renamed).appendingPathComponent("pending.txt")), payload)
            XCTAssertFalse(model.failedFolderFiles.contains(url.path))
        }
    }

    @MainActor
    func testRenameDoesNotOverwriteAnExistingDestinationFolder() throws {
        let alice = Account(displayName: "Alice", login: "alice")
        try withModel(accounts: [alice]) { model, _, _ in
            var renamed = alice
            renamed.login = "newalice"
            for account in [alice, renamed] {
                try FileManager.default.createDirectory(at: model.folder(for: account), withIntermediateDirectories: true)
                try Data(account.login.utf8).write(to: model.folder(for: account).appendingPathComponent("pending.txt"))
            }
            model.update(renamed)
            for account in [alice, renamed] {
                XCTAssertEqual(try Data(contentsOf: model.folder(for: account).appendingPathComponent("pending.txt")), Data(account.login.utf8))
            }
            XCTAssertTrue(model.statusMessage?.contains("already exists") == true)
        }
    }

    @MainActor
    func testFolderMatchingUsesIdentifiersAndRejectsAmbiguousSanitizedNames() throws {
        let alice = Account(displayName: "Nickname", login: "alice", steamID: "76561198000000001")
        let blank = Account(displayName: "Another Nickname", login: "")
        let first = Account(displayName: "First", login: "a/b")
        let second = Account(displayName: "Second", login: "a:b")
        try withModel(accounts: [alice, blank, first, second]) { model, _, _ in
            XCTAssertTrue(model.accountsMatchingFolder("Nickname").isEmpty)
            XCTAssertTrue(model.accountsMatchingFolder("Another Nickname").isEmpty)
            XCTAssertEqual(model.accountsMatchingFolder("ALICE").map(\.id), [alice.id])
            XCTAssertEqual(model.accountsMatchingFolder("76561198000000001").map(\.id), [alice.id])
            XCTAssertEqual(model.accountsMatchingFolder(VaultModel.folderName(for: blank)).map(\.id), [blank.id])
            let source = model.folder(for: first)
            try FileManager.default.createDirectory(at: source, withIntermediateDirectories: true)
            let url = try file("wallet.txt", data: Data("wallet-code".utf8), in: source)
            try FileManager.default.setAttributes([.modificationDate: Date().addingTimeInterval(-10)], ofItemAtPath: url.path)
            model.scanAccountFolders()
            XCTAssertTrue(FileManager.default.fileExists(atPath: url.path))
            XCTAssertTrue(model.accounts.allSatisfy { $0.fields.isEmpty })
            XCTAssertTrue(model.statusMessage?.contains("multiple accounts match") == true)
            var renamed = first
            renamed.login = "newlogin"
            model.update(renamed)
            XCTAssertTrue(FileManager.default.fileExists(atPath: url.path))
        }
    }

    @MainActor
    func testFailedAddUpdateAndImportDoNotPublishUnsavedChanges() throws {
        let alice = Account(displayName: "Alice", login: "alice")
        try withModel(accounts: [alice]) { model, root, key in
            try Data("blocked".utf8).write(to: model.store.backupsDirectory)
            let tick = model.accountsChangedTick
            XCTAssertFalse(model.add(Account(displayName: "Bob", login: "bob")))
            var changed = alice
            changed.password = "new"
            model.update(changed)
            let url = try file("alice.txt", data: Data("Login: alice\nPassword: x".utf8), in: root)
            let summary = model.importFiles(at: [url])
            XCTAssertEqual(summary.imported, 0)
            XCTAssertEqual(summary.updated, 0)
            XCTAssertFalse(summary.failed.isEmpty)
            let sda = model.importMaFileData([(name: "bob.maFile", data: maFile(login: "bob"))])
            XCTAssertEqual(sda.imported, 0)
            XCTAssertFalse(sda.failed.isEmpty)
            XCTAssertEqual(model.accounts, [alice])
            XCTAssertEqual(model.accountsChangedTick, tick)
            XCTAssertEqual(try model.store.load(key: key).accounts[0].password, "")
            XCTAssertTrue(FileManager.default.fileExists(atPath: url.path))
        }
    }

    @MainActor
    func testSkippedImportsDoNotWriteOrRotateBackups() throws {
        let alice = Account(displayName: "Alice", login: "alice", password: "x")
        try withModel(accounts: [alice]) { model, root, _ in
            let original = try Data(contentsOf: model.store.documentURL)
            let url = try file("alice.txt", data: Data("Login: alice\nPassword: y".utf8), in: root)
            XCTAssertEqual(model.importFiles(at: [url]).skipped, 1)
            XCTAssertEqual(try Data(contentsOf: model.store.documentURL), original)
            XCTAssertFalse(FileManager.default.fileExists(atPath: model.store.backupsDirectory.path))
        }
    }

    @MainActor
    func testMultiAccountSheetImportsByLoginAndKeepsOriginalWhenSomeValuesAreSkipped() throws {
        let alice = Account(displayName: "Alice", login: "alice", password: "original")
        try withModel(accounts: [alice]) { model, root, key in
            let url = try file("accounts.txt", data: Data("Login: alice\nPassword: replacement\nLogin: bob\nPassword: b".utf8), in: root)
            model.absorb(files: [url], folderName: "alice", into: alice)
            XCTAssertTrue(FileManager.default.fileExists(atPath: url.path))
            XCTAssertTrue(model.failedFolderFiles.contains(url.path))
            XCTAssertEqual(model.accounts.first { $0.id == alice.id }?.password, "original")
            XCTAssertEqual(try model.store.load(key: key).accounts.first { $0.login == "bob" }?.password, "b")
            XCTAssertTrue(model.statusMessage?.contains("original kept") == true)
        }
    }

    @MainActor
    func testAttachmentSaveFailureKeepsFileAndDoesNotAddMetadata() throws {
        let alice = Account(displayName: "Alice", login: "alice")
        try withModel(accounts: [alice]) { model, root, _ in
            try Data("blocked".utf8).write(to: model.store.attachmentsDirectory)
            let data = Data([0, 1, 2, 3])
            let url = try file("image.png", data: data, in: root)
            model.absorb(files: [url], folderName: "alice", into: alice)
            XCTAssertEqual(try Data(contentsOf: url), data)
            XCTAssertEqual(model.accounts, [alice])
            XCTAssertTrue(model.statusMessage?.contains("could not save the attachment") == true)
        }
    }

    @MainActor
    func testAbsorbKeepsFileWhenNoValuesWereStored() throws {
        let alice = Account(displayName: "Alice", login: "alice", password: "x")
        try withModel(accounts: [alice]) { model, root, key in
            let url = try file("alice.txt", data: Data("Login: alice\nPassword: y".utf8), in: root)
            let status = model.absorb(files: [url], folderName: "alice", into: alice)
            XCTAssertTrue(FileManager.default.fileExists(atPath: url.path))
            XCTAssertTrue(model.failedFolderFiles.contains(url.path))
            XCTAssertTrue(status?.contains("alice.txt") == true)
            XCTAssertTrue(status?.contains("already have those values") == true)
            XCTAssertEqual(model.accounts, [alice])
            XCTAssertEqual(try model.store.load(key: key).accounts.first?.password, "x")
        }
    }

    @MainActor
    func testAbsorbConsumesOnlySavedFilesInTheBatch() throws {
        let alice = Account(displayName: "Alice", login: "alice", password: "x")
        try withModel(accounts: [alice]) { model, root, key in
            let skipped = try file("password.txt", data: Data("Login: alice\nPassword: y".utf8), in: root)
            let saved = try file("phone.txt", data: Data("Login: alice\nPhone: 123".utf8), in: root)
            model.absorb(files: [skipped, saved], folderName: "alice", into: alice)
            XCTAssertTrue(FileManager.default.fileExists(atPath: skipped.path))
            XCTAssertFalse(FileManager.default.fileExists(atPath: saved.path))
            XCTAssertEqual(try model.store.load(key: key).accounts[0].fields.first?.value, "123")
        }
    }

    @MainActor
    func testAbsorbKeepsPartiallyMergedFile() throws {
        let alice = Account(displayName: "Alice", login: "alice", password: "x")
        try withModel(accounts: [alice]) { model, root, _ in
            let url = try file("alice.txt", data: Data("Login: alice\nPassword: y\nPhone: 123".utf8), in: root)
            model.absorb(files: [url], folderName: "alice", into: alice)
            XCTAssertTrue(FileManager.default.fileExists(atPath: url.path))
            XCTAssertEqual(model.accounts[0].password, "x")
            XCTAssertEqual(model.accounts[0].fields.first?.value, "123")
        }
    }

    @MainActor
    func testAttachmentIsEncryptedBeforeOriginalIsRemoved() throws {
        let alice = Account(displayName: "Alice", login: "alice")
        try withModel(accounts: [alice]) { model, root, key in
            let data = Data([0, 1, 2, 3, 4])
            let url = try file("image.png", data: data, in: root)
            model.absorb(files: [url], folderName: "alice", into: alice)
            XCTAssertFalse(FileManager.default.fileExists(atPath: url.path))
            let attachment = try XCTUnwrap(try model.store.load(key: key).accounts[0].attachments.first)
            XCTAssertEqual(try model.store.loadAttachment(id: attachment.id, key: key), data)
            try data.write(to: url)
            model.absorb(files: [url], folderName: "alice", into: alice)
            XCTAssertTrue(FileManager.default.fileExists(atPath: url.path))
            XCTAssertEqual(model.accounts[0].attachments.count, 1)
        }
    }

    @MainActor
    func testFailedSaveKeepsSourceAndModelUnchanged() throws {
        let alice = Account(displayName: "Alice", login: "alice")
        try withModel(accounts: [alice]) { model, root, _ in
            let url = try file("alice.txt", data: Data("Login: alice\nPassword: x".utf8), in: root)
            try FileManager.default.removeItem(at: model.store.directory)
            try Data().write(to: model.store.directory) // deterministically prevent saving
            model.absorb(files: [url], folderName: "alice", into: alice)
            XCTAssertTrue(FileManager.default.fileExists(atPath: url.path))
            XCTAssertEqual(model.accounts, [alice])
            XCTAssertTrue(model.statusMessage?.contains("could not save the vault") == true)
        }
    }
}
