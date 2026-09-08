import Foundation
import CryptoKit

public enum VaultStoreError: Error, LocalizedError, Equatable {
    case badMagic
    case tooShort
    case authenticationFailed
    case unsupportedVersion(UInt8)
    case writeVerificationFailed
    case writeRecoveryFailed

    public var errorDescription: String? {
        switch self {
        case .badMagic: return "This is not a Vault file."
        case .tooShort: return "The Vault file is truncated."
        case .authenticationFailed: return "The Vault file could not be decrypted. Wrong key or the file was altered."
        case .unsupportedVersion(let v): return "Vault file version \(v) is not supported."
        case .writeVerificationFailed: return "Vault could not verify the encrypted file after writing it. The save was not accepted."
        case .writeRecoveryFailed: return "Vault could not complete the save or confirm restoration of the previous file. Stop editing and preserve the Vault folder, including hidden recovery files, before restoring a backup."
        }
    }
}

/// Encrypted on-disk store. One document file plus one blob per attachment,
/// all sealed with ChaCha20-Poly1305 under the same 256-bit key.
///
/// File layout: "VLT" + version byte (1) + 12-byte nonce + ciphertext + 16-byte tag.
/// Writes go to a temp file then rename, so a crash never leaves a half-written vault.
public struct VaultStore: Sendable {
    public static let magic = Data("VLT".utf8)
    public static let formatVersion: UInt8 = 1

    public let directory: URL
    var fileWriter = AtomicFileWriter()
    public var documentURL: URL { directory.appendingPathComponent("vault.bin") }
    public var historyURL: URL { directory.appendingPathComponent("history.bin") }
    public var attachmentsDirectory: URL { directory.appendingPathComponent("attachments", isDirectory: true) }
    public var backupsDirectory: URL { directory.appendingPathComponent("backups", isDirectory: true) }

    public init(directory: URL) {
        self.directory = directory
    }

    /// Default location: ~/Library/Application Support/Vault
    public static func defaultLocation() -> VaultStore {
        let base = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
        return VaultStore(directory: base.appendingPathComponent("Vault", isDirectory: true))
    }

    public var exists: Bool { FileManager.default.fileExists(atPath: documentURL.path) }

    // MARK: Sealing

    public static func seal(_ plaintext: Data, key: SymmetricKey) throws -> Data {
        let box = try ChaChaPoly.seal(plaintext, using: key)
        var out = magic
        out.append(formatVersion)
        out.append(box.combined) // nonce (12) + ciphertext + tag (16)
        return out
    }

    public static func open(_ blob: Data, key: SymmetricKey) throws -> Data {
        guard blob.count >= magic.count + 1 + 12 + 16 else { throw VaultStoreError.tooShort }
        guard blob.prefix(magic.count) == magic else { throw VaultStoreError.badMagic }
        let version = blob[magic.count]
        guard version == formatVersion else { throw VaultStoreError.unsupportedVersion(version) }
        let body = blob.dropFirst(magic.count + 1)
        do {
            let box = try ChaChaPoly.SealedBox(combined: body)
            return try ChaChaPoly.open(box, using: key)
        } catch {
            throw VaultStoreError.authenticationFailed
        }
    }

    // MARK: Document

    public func load(key: SymmetricKey) throws -> VaultDocument {
        let blob = try Data(contentsOf: documentURL)
        let plain = try Self.open(blob, key: key)
        let decoder = JSONDecoder()
        decoder.dateDecodingStrategy = .iso8601
        return try decoder.decode(VaultDocument.self, from: plain)
    }

    public func save(_ document: VaultDocument, key: SymmetricKey) throws {
        let encoder = JSONEncoder()
        encoder.dateEncodingStrategy = .iso8601
        encoder.outputFormatting = [.sortedKeys]
        let plain = try encoder.encode(document)
        let sealed = try Self.seal(plain, key: key)
        let obsolete = exists ? try backUp(documentURL, keeping: 10) : []
        try writeAtomically(sealed, to: documentURL)
        // Retention is maintenance after a successful commit. Failed saves
        // must not rotate out prior versions, nor turn a good save into failure.
        for old in obsolete { try? FileManager.default.removeItem(at: old) }
    }

    public func loadHistory(key: SymmetricKey) throws -> HistoryDocument {
        guard FileManager.default.fileExists(atPath: historyURL.path) else { return HistoryDocument() }
        let decoder = JSONDecoder()
        decoder.dateDecodingStrategy = .iso8601
        return try decoder.decode(HistoryDocument.self, from: Self.open(Data(contentsOf: historyURL), key: key))
    }

    public func saveHistory(_ history: HistoryDocument, key: SymmetricKey) throws {
        let encoder = JSONEncoder()
        encoder.dateEncodingStrategy = .iso8601
        encoder.outputFormatting = [.sortedKeys]
        let sealed = try Self.seal(encoder.encode(history), key: key)
        let obsolete = FileManager.default.fileExists(atPath: historyURL.path) ? try backUp(historyURL, keeping: 3) : []
        try writeAtomically(sealed, to: historyURL)
        for old in obsolete { try? FileManager.default.removeItem(at: old) }
    }

    /// Copy encrypted bytes before replacement. Any backup failure leaves the
    /// current vault intact. Monotonic timestamps also handle rapid saves and
    /// a system clock that has moved backwards.
    private func backUp(_ source: URL, keeping count: Int) throws -> [URL] {
        let fm = FileManager.default
        let prefix = source.deletingPathExtension().lastPathComponent + "-"
        try fm.createDirectory(at: backupsDirectory, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
        let formatter = ISO8601DateFormatter()
        formatter.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        let backups = try fm.contentsOfDirectory(at: backupsDirectory, includingPropertiesForKeys: [.isRegularFileKey, .isSymbolicLinkKey])
            .filter { url in
                guard url.lastPathComponent.hasPrefix(prefix), url.pathExtension == "bin",
                      formatter.date(from: String(url.deletingPathExtension().lastPathComponent.dropFirst(prefix.count))) != nil,
                      let values = try? url.resourceValues(forKeys: [.isRegularFileKey, .isSymbolicLinkKey]) else { return false }
                return values.isRegularFile == true && values.isSymbolicLink != true
            }
            .sorted { $0.lastPathComponent > $1.lastPathComponent }
        let latest = backups.first.flatMap {
            formatter.date(from: String($0.deletingPathExtension().lastPathComponent.dropFirst(prefix.count)))
        } ?? .distantPast
        // Leave two milliseconds to avoid rounding back to the previous name.
        let date = max(Date(), latest.addingTimeInterval(0.002))
        let backup = backupsDirectory.appendingPathComponent("\(prefix)\(formatter.string(from: date)).bin")
        try writeAtomically(Data(contentsOf: source), to: backup)
        return Array(backups.dropFirst(count - 1))
    }

    // MARK: Attachments

    public func saveAttachment(_ data: Data, id: UUID, key: SymmetricKey) throws {
        try writeAtomically(try Self.seal(data, key: key), to: attachmentURL(id))
    }

    public func loadAttachment(id: UUID, key: SymmetricKey) throws -> Data {
        try Self.open(try Data(contentsOf: attachmentURL(id)), key: key)
    }

    public func deleteAttachment(id: UUID) throws {
        let url = attachmentURL(id)
        if FileManager.default.fileExists(atPath: url.path) { try FileManager.default.removeItem(at: url) }
    }

    private func attachmentURL(_ id: UUID) -> URL {
        attachmentsDirectory.appendingPathComponent(id.uuidString + ".bin")
    }

    // MARK: Files

    private func writeAtomically(_ data: Data, to url: URL) throws {
        try fileWriter.write(data, to: url)
    }
}
