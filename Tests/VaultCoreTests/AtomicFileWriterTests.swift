import XCTest
import CryptoKit
@testable import VaultCore

final class AtomicFileWriterTests: XCTestCase {
    private final class Counter: @unchecked Sendable {
        // Each writer runs synchronously; the annotation permits capture by its
        // Sendable I/O closures without global fault-injection state.
        var value = 0
    }

    private func withDirectory(_ body: (URL) throws -> Void) throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("vault-atomic-\(UUID())")
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: root) }
        try body(root)
    }

    private func assertNoTemporaryFiles(_ root: URL, file: StaticString = #filePath, line: UInt = #line) throws {
        let files = try FileManager.default.contentsOfDirectory(atPath: root.path)
        XCTAssertFalse(files.contains { $0.hasSuffix(".tmp") || $0.hasSuffix(".rollback") }, file: file, line: line)
    }

    func testFlushAndReadBackOfStagedAndInstalledBytes() throws {
        try withDirectory { root in
            let target = root.appendingPathComponent("fixture.bin")
            let flushes = Counter(), reads = Counter()
            var writer = AtomicFileWriter()
            writer.synchronize = { fd in flushes.value += 1; try AtomicFileWriter.flush(fd) }
            writer.read = { url in reads.value += 1; return try Data(contentsOf: url) }
            let bytes = Data(repeating: 17, count: 65537)
            try writer.write(bytes, to: target)
            XCTAssertEqual(try Data(contentsOf: target), bytes)
            XCTAssertEqual(flushes.value, 3, "Flush staged bytes, recovery entry, and installed directory entry")
            XCTAssertEqual(reads.value, 2)
            XCTAssertEqual(try FileManager.default.attributesOfItem(atPath: target.path)[.posixPermissions] as? Int, 0o600)
            try assertNoTemporaryFiles(root)
        }
    }

    func testFlushFailuresBeforeAndAfterRenameKeepOriginalBytes() throws {
        for failAt in 1...3 {
            try withDirectory { root in
                let target = root.appendingPathComponent("fixture.bin")
                let original = Data("old encrypted bytes".utf8)
                try AtomicFileWriter().write(original, to: target)
                let flushes = Counter()
                var writer = AtomicFileWriter()
                writer.synchronize = { fd in
                    flushes.value += 1
                    if flushes.value == failAt { throw POSIXError(.EIO) }
                    try AtomicFileWriter.flush(fd)
                }
                XCTAssertThrowsError(try writer.write(Data("new encrypted bytes".utf8), to: target))
                XCTAssertEqual(try Data(contentsOf: target), original)
                try assertNoTemporaryFiles(root)
            }
        }
    }

    func testReadbackMismatchBeforeAndAfterRenameKeepsOriginalBytes() throws {
        for corruptInstalled in [false, true] {
            try withDirectory { root in
                let target = root.appendingPathComponent("fixture.bin")
                let original = Data("old encrypted bytes".utf8)
                try AtomicFileWriter().write(original, to: target)
                var writer = AtomicFileWriter()
                writer.read = { url in
                    if (url == target) == corruptInstalled {
                        // Corrupt the real file so rollback is tested against
                        // changed on-disk bytes, not just a fabricated response.
                        try Data("broken".utf8).write(to: url)
                    }
                    return try Data(contentsOf: url)
                }
                XCTAssertThrowsError(try writer.write(Data("new encrypted bytes".utf8), to: target)) {
                    XCTAssertEqual($0 as? VaultStoreError, .writeVerificationFailed)
                }
                XCTAssertEqual(try Data(contentsOf: target), original)
                try assertNoTemporaryFiles(root)
            }
        }
    }

    func testFailedFirstWriteLeavesNoInstalledFile() throws {
        try withDirectory { root in
            let target = root.appendingPathComponent("fixture.bin")
            var writer = AtomicFileWriter()
            writer.read = { url in
                if url == target { throw POSIXError(.EIO) }
                return try Data(contentsOf: url)
            }
            XCTAssertThrowsError(try writer.write(Data("encrypted fixture".utf8), to: target))
            XCTAssertFalse(FileManager.default.fileExists(atPath: target.path))
            try assertNoTemporaryFiles(root)
        }
    }

    func testRenameFailurePreservesDestinationAndCleansStagedFile() throws {
        try withDirectory { root in
            let target = root.appendingPathComponent("directory.bin")
            try FileManager.default.createDirectory(at: target, withIntermediateDirectories: true)
            XCTAssertThrowsError(try AtomicFileWriter().write(Data("fixture".utf8), to: target))
            XCTAssertTrue(try target.resourceValues(forKeys: [.isDirectoryKey]).isDirectory == true)
            try assertNoTemporaryFiles(root)
        }
    }

    func testStoreReadbackFailurePreservesDocumentAndAllPriorBackups() throws {
        try withDirectory { root in
            var store = VaultStore(directory: root)
            let key = SymmetricKey(size: .bits256)
            for version in 0..<12 {
                try store.save(VaultDocument(accounts: [Account(displayName: "Fixture", login: "fixture", notes: String(version))]), key: key)
            }
            let before = try Data(contentsOf: store.documentURL)
            let backups = try FileManager.default.contentsOfDirectory(at: store.backupsDirectory, includingPropertiesForKeys: nil)
            let backupBytes = try backups.map { try Data(contentsOf: $0) }
            let target = store.documentURL
            store.fileWriter.read = { url in url == target ? Data() : try Data(contentsOf: url) }
            XCTAssertThrowsError(try store.save(VaultDocument(), key: key))
            XCTAssertEqual(try Data(contentsOf: target), before)
            XCTAssertEqual(try backups.map { try Data(contentsOf: $0) }, backupBytes)
            XCTAssertEqual(try store.load(key: key).accounts.first?.notes, "11")
            try assertNoTemporaryFiles(root)
        }
    }

    func testHistoryAttachmentAndBackupWritesAlsoVerifyBytes() throws {
        try withDirectory { root in
            let key = SymmetricKey(size: .bits256)
            var store = VaultStore(directory: root)
            let history = HistoryDocument(entries: [HistoryEntry(accountID: UUID(), kind: .created, summary: "Created")])
            try store.saveHistory(history, key: key)
            let priorHistory = try Data(contentsOf: store.historyURL)
            let id = UUID(), attachment = Data("attachment".utf8)
            try store.saveAttachment(attachment, id: id, key: key)
            try store.save(VaultDocument(), key: key)
            let priorDocument = try Data(contentsOf: store.documentURL)
            // Every staged write fails verification, including a backup made
            // before document or history replacement.
            store.fileWriter.read = { _ in Data() }
            XCTAssertThrowsError(try store.saveHistory(HistoryDocument(), key: key))
            XCTAssertThrowsError(try store.saveAttachment(Data(), id: id, key: key))
            XCTAssertThrowsError(try store.save(VaultDocument(), key: key))
            XCTAssertEqual(try Data(contentsOf: store.historyURL), priorHistory)
            XCTAssertEqual(try Data(contentsOf: store.documentURL), priorDocument)
            XCTAssertEqual(try store.loadAttachment(id: id, key: key), attachment)
        }
    }
}
