import XCTest
import CryptoKit
import Security
import VaultCore
@testable import VaultApp

final class TestVaultStorageTests: XCTestCase {
    private final class Fixture {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("vault-persistence-test-\(UUID())")
        var savedKey: Data?
        var creates = 0
        var storage: TestVaultStorage { TestVaultStorage(root: root) }
        func load() -> SymmetricKey? { savedKey.map { SymmetricKey(data: $0) } }
        func create() -> SymmetricKey {
            creates += 1
            let key = SymmetricKey(size: .bits256)
            savedKey = key.withUnsafeBytes { Data($0) }
            return key
        }
        func open() throws -> TestVaultStorage.Opened { try storage.open(loadKey: load, createKey: create) }
        deinit { try? FileManager.default.removeItem(at: root) }
    }

    func testReopeningPreservesAccountsDraftsAuthenticatorHistoryAndAttachments() throws {
        let f = Fixture()
        let first = try f.open()
        let attachment = Attachment(filename: "fixture.txt", label: "Fixture", byteCount: 13)
        let secrets = GuardSecrets(sharedSecret: Data(repeating: 1, count: 20).base64EncodedString(),
                                   identitySecret: Data(repeating: 2, count: 20).base64EncodedString(),
                                   revocationCode: "R12345", deviceID: "android:fixture", maFileJSON: "fixture-maFile")
        var active = Account(displayName: "Saved fixture", login: "saved_fixture", password: "fixture-password",
                             steamID: "76561198000000001", guardSecrets: secrets, attachments: [attachment])
        active.webSession = WebSession(steamID: "76561198000000001", accessToken: "fixture-access", refreshToken: "fixture-refresh")
        var pending = Account(displayName: "Pending fixture", login: "pending_fixture", password: "pending-password")
        var setup = SteamGuardSetupRecord(); setup.stage = .activation; setup.secrets = secrets
        pending.steamGuardSetup = setup
        var draft = Account(displayName: "New account", login: "")
        var registration = SteamRegistration(); registration.login = "draft_fixture"; registration.password = "draft-password"
        registration.email = "fixture@example.test"; registration.country = "TR"
        draft.steamRegistration = registration
        let document = VaultDocument(accounts: [active, pending, draft])
        let history = HistoryDocument(entries: [HistoryEntry(accountID: active.id, kind: .changed, summary: "Fixture history", before: active)])
        try f.storage.store.save(document, key: first.key)
        try f.storage.store.saveHistory(history, key: first.key)
        try f.storage.store.saveAttachment(Data("fixture bytes".utf8), id: attachment.id, key: first.key)
        let savedDocument = try f.storage.store.load(key: first.key)
        let savedHistory = try f.storage.store.loadHistory(key: first.key)
        let encryptedBytes = try Data(contentsOf: f.storage.store.documentURL)

        // Construct a new storage object and recover a key from persisted bytes,
        // as a fresh app process would, without relying on the first open's key.
        let reopened = try TestVaultStorage(root: f.root).open(loadKey: f.load, createKey: f.create)
        XCTAssertEqual(f.creates, 1)
        XCTAssertEqual(reopened.document, savedDocument)
        XCTAssertEqual(reopened.history, savedHistory)
        XCTAssertEqual(try f.storage.store.loadAttachment(id: attachment.id, key: reopened.key), Data("fixture bytes".utf8))
        XCTAssertEqual(try Data(contentsOf: f.storage.store.documentURL), encryptedBytes, "Opening must not overwrite the saved document")
        XCTAssertNil(encryptedBytes.range(of: Data("fixture-password".utf8)))
        XCTAssertEqual((try FileManager.default.attributesOfItem(atPath: f.storage.store.documentURL.path)[.posixPermissions] as? NSNumber)?.intValue, 0o600)
    }

    func testMissingKeyNeverCreatesReplacementForExistingData() throws {
        let f = Fixture(); _ = try f.open()
        let before = try Data(contentsOf: f.storage.store.documentURL)
        f.savedKey = nil
        XCTAssertThrowsError(try f.open())
        XCTAssertEqual(f.creates, 1)
        XCTAssertEqual(try Data(contentsOf: f.storage.store.documentURL), before)
    }

    func testWrongKeyAndCorruptDocumentDoNotResetStore() throws {
        let f = Fixture(); _ = try f.open()
        let before = try Data(contentsOf: f.storage.store.documentURL)
        let originalKey = f.savedKey
        f.savedKey = Data(repeating: 42, count: 32)
        XCTAssertThrowsError(try f.open())
        XCTAssertEqual(try Data(contentsOf: f.storage.store.documentURL), before)
        f.savedKey = originalKey
        let broken = Data("corrupt fixture".utf8)
        try broken.write(to: f.storage.store.documentURL)
        XCTAssertThrowsError(try f.open())
        XCTAssertEqual(try Data(contentsOf: f.storage.store.documentURL), broken)
        XCTAssertEqual(f.creates, 1)
    }

    func testMissingDocumentWithSurvivingHistoryDoesNotCreateEmptyVault() throws {
        let f = Fixture(); let opened = try f.open()
        try f.storage.store.saveHistory(HistoryDocument(), key: opened.key)
        try FileManager.default.removeItem(at: f.storage.store.documentURL)
        let before = try Data(contentsOf: f.storage.store.historyURL)
        XCTAssertThrowsError(try f.open())
        XCTAssertFalse(f.storage.store.exists)
        XCTAssertEqual(try Data(contentsOf: f.storage.store.historyURL), before)
    }

    func testCorruptHistoryStopsOpeningWithoutReplacingFiles() throws {
        let f = Fixture(); _ = try f.open()
        let before = try Data(contentsOf: f.storage.store.documentURL)
        let broken = Data("corrupt history fixture".utf8)
        try broken.write(to: f.storage.store.historyURL)
        XCTAssertThrowsError(try f.open())
        XCTAssertEqual(try Data(contentsOf: f.storage.store.documentURL), before)
        XCTAssertEqual(try Data(contentsOf: f.storage.store.historyURL), broken)
    }

    func testKeyMustBeSavedAndReadableBeforeCreatingDocument() throws {
        let f = Fixture()
        XCTAssertThrowsError(try f.storage.open(loadKey: { nil }, createKey: { SymmetricKey(size: .bits256) }))
        XCTAssertFalse(f.storage.store.exists)
        XCTAssertThrowsError(try f.storage.open(loadKey: { throw CocoaError(.fileReadNoPermission) }, createKey: f.create))
        XCTAssertEqual(f.creates, 0)
        XCTAssertFalse(f.storage.store.exists)
        f.savedKey = Data(repeating: 1, count: 16)
        XCTAssertThrowsError(try f.open())
        XCTAssertFalse(f.storage.store.exists)
    }

    func testDefaultPathsAndKeychainIdentityAreSeparateFromProduction() {
        let storage = TestVaultStorage(root: TestVaultStorage.defaultRoot)
        XCTAssertNotEqual(storage.store.directory, VaultStore.defaultLocation().directory)
        XCTAssertFalse(storage.root.path.hasPrefix(VaultStore.defaultLocation().directory.path + "/"))
        XCTAssertEqual(storage.accountsDirectory.deletingLastPathComponent(), storage.root)
        XCTAssertNotEqual(TestVaultKeychain.service, KeychainKey.defaultService)
        XCTAssertEqual(TestVaultKeychain.identity[kSecAttrService as String] as? String, "local.vault.testing")
        XCTAssertEqual(TestVaultKeychain.identity[kSecAttrAccount as String] as? String, "persistent-master-key")
        XCTAssertEqual(TestVaultKeychain.identity[kSecUseDataProtectionKeychain as String] as? Bool, false)
    }

    @MainActor
    func testFailedOpenModelIsLockedAndCannotMutateSavedData() throws {
        let f = Fixture(); _ = try f.open()
        let before = try Data(contentsOf: f.storage.store.documentURL)
        let model = VaultModel(store: f.storage.store, key: nil, document: nil, accountsDirectory: f.storage.accountsDirectory)
        XCTAssertFalse(model.unlocked)
        XCTAssertNil(model.key)
        XCTAssertNil(model.document)
        XCTAssertFalse(model.add(Account(displayName: "Must not save", login: "blocked_fixture")))
        XCTAssertEqual(try Data(contentsOf: f.storage.store.documentURL), before)
    }
}
