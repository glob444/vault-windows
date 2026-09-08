import XCTest
import CryptoKit
@testable import VaultCore

final class HistoryStoreTests: XCTestCase {
    func testHistoryIsSeparateEncryptedAndOptionalForOlderVaults() throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: root) }
        let store = VaultStore(directory: root)
        let key = SymmetricKey(size: .bits256)
        let account = Account(displayName: "Alice", login: "alice", password: "never-plaintext")
        try store.save(VaultDocument(accounts: [account]), key: key)
        let vaultBytes = try Data(contentsOf: store.documentURL)
        XCTAssertEqual(try store.loadHistory(key: key), HistoryDocument())
        XCTAssertFalse(FileManager.default.fileExists(atPath: store.historyURL.path))
        let history = HistoryDocument(entries: [HistoryEntry(accountID: account.id, kind: .changed, summary: "Password changed", before: account, changedFields: ["Password"])])
        try store.saveHistory(history, key: key)
        let loaded = try store.loadHistory(key: key)
        XCTAssertEqual(loaded.entries[0].before?.password, account.password)
        XCTAssertEqual(loaded.entries[0].accountID, account.id)
        let encrypted = try Data(contentsOf: store.historyURL)
        XCTAssertNil(encrypted.range(of: Data(account.password.utf8)))
        XCTAssertEqual(try FileManager.default.attributesOfItem(atPath: store.historyURL.path)[.posixPermissions] as? Int, 0o600)
        XCTAssertEqual(try Data(contentsOf: store.documentURL), vaultBytes)
        XCTAssertThrowsError(try store.loadHistory(key: SymmetricKey(size: .bits256)))
        try store.save(VaultDocument(accounts: []), key: key)
        XCTAssertEqual(try Data(contentsOf: store.historyURL), encrypted)
    }

    func testHistoryBackupsKeepThreePriorVersionsWithoutPruningEntries() throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: root) }
        let store = VaultStore(directory: root)
        let key = SymmetricKey(size: .bits256)
        var history = HistoryDocument()
        for _ in 0..<7 {
            history.entries.append(HistoryEntry(accountID: UUID(), kind: .created, summary: "Created"))
            try store.saveHistory(history, key: key)
        }
        let backups = try FileManager.default.contentsOfDirectory(at: store.backupsDirectory, includingPropertiesForKeys: nil)
            .filter { $0.lastPathComponent.hasPrefix("history-") }.sorted { $0.path < $1.path }
        let decoder = JSONDecoder(); decoder.dateDecodingStrategy = .iso8601
        XCTAssertEqual(backups.count, 3)
        XCTAssertEqual(try backups.map { try decoder.decode(HistoryDocument.self, from: VaultStore.open(Data(contentsOf: $0), key: key)).entries.count }, [4, 5, 6])
        XCTAssertEqual(try store.loadHistory(key: key).entries.count, 7)
        XCTAssertFalse(store.exists)
    }
}
