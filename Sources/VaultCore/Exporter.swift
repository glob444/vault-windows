import Foundation
import CryptoKit
import CommonCrypto

/// What an exported account looks like outside the vault: everything a person
/// (or another authenticator) needs to take the account elsewhere.
public struct ExportedAccount: Codable, Equatable, Sendable {
    public var displayName: String
    public var login: String
    public var password: String
    public var steamID: String?
    public var group: String?
    public var archived: Bool
    public var fields: [Field]
    public var notes: String
    public var maFileJSON: String?
    public var attachments: [ExportedAttachment]
}

public struct ExportedAttachment: Codable, Equatable, Sendable {
    public var filename: String
    public var label: String
    public var base64: String
}

public struct ExportBundle: Codable, Equatable, Sendable {
    public var format = "vault-export"
    public var version = 1
    public var exportedAt: Date
    public var accounts: [ExportedAccount]
}

public enum ExportFormat: Sendable, Equatable {
    case quickInfo(fields: Set<QuickExportField>)
    /// A dated folder with one sub-folder per account: account.json, <login>.maFile, attachments/.
    case readableFolder
    /// One `.vaultexport` file sealed with a key derived from the passphrase.
    case encryptedArchive(passphrase: String)
}

public enum ExportError: Error, LocalizedError, Equatable {
    case emptyPassphrase
    case nothingToExport
    case noFieldsSelected
    case nothingToCopy
    case badArchive
    case wrongPassphrase
    public var errorDescription: String? {
        switch self {
        case .emptyPassphrase: return "Choose a passphrase for the encrypted archive."
        case .nothingToExport: return "No accounts selected."
        case .noFieldsSelected: return "Select at least one item to export."
        case .nothingToCopy: return "No saved values in the selected items."
        case .badArchive: return "This is not a Vault export archive."
        case .wrongPassphrase: return "Wrong passphrase, or the archive was altered."
        }
    }
}

public struct Exporter: Sendable {
    public static let archiveMagic = Data("VLTX".utf8)
    public static let archiveVersion: UInt8 = 1
    public static let pbkdf2Iterations: UInt32 = 600_000

    let store: VaultStore
    let key: SymmetricKey

    public init(store: VaultStore, key: SymmetricKey) {
        self.store = store
        self.key = key
    }

    // MARK: Building the bundle

    public func bundle(document: VaultDocument, accounts: [Account], includeAttachments: Bool, now: Date = Date()) throws -> ExportBundle {
        guard !accounts.isEmpty else { throw ExportError.nothingToExport }
        let groupNames = Dictionary(uniqueKeysWithValues: document.groups.map { ($0.id, $0.name) })
        var out: [ExportedAccount] = []
        for a in accounts {
            var atts: [ExportedAttachment] = []
            if includeAttachments {
                for att in a.attachments {
                    let data = try store.loadAttachment(id: att.id, key: key)
                    atts.append(ExportedAttachment(filename: att.filename, label: att.label, base64: data.base64EncodedString()))
                }
            }
            out.append(ExportedAccount(
                displayName: a.displayName, login: a.login, password: a.password, steamID: a.steamID,
                group: a.groupID.flatMap { groupNames[$0] }, archived: a.archived, fields: a.fields, notes: a.notes,
                maFileJSON: a.guardSecrets.flatMap { Self.maFileJSON(for: a, secrets: $0) }, attachments: atts))
        }
        return ExportBundle(exportedAt: now, accounts: out)
    }

    /// The stored maFile verbatim when we have it; otherwise the minimum SDA needs.
    static func maFileJSON(for account: Account, secrets: GuardSecrets) -> String? {
        if let raw = secrets.maFileJSON, !raw.isEmpty { return raw }
        var dict: [String: Any] = [
            "account_name": account.login,
            "shared_secret": secrets.sharedSecret,
            "identity_secret": secrets.identitySecret,
            "fully_enrolled": true,
        ]
        if let r = secrets.revocationCode { dict["revocation_code"] = r }
        if let d = secrets.deviceID { dict["device_id"] = d }
        if let s = account.steamID { dict["Session"] = ["SteamID": s] }
        guard let data = try? JSONSerialization.data(withJSONObject: dict, options: [.prettyPrinted, .sortedKeys]) else { return nil }
        return String(data: data, encoding: .utf8)
    }

    // MARK: Writing

    /// Writes the export under `destination` and returns the folder or file created.
    public func export(document: VaultDocument, accounts: [Account], to destination: URL, format: ExportFormat,
                       includeAttachments: Bool, now: Date = Date()) throws -> URL {
        if case .quickInfo(let fields) = format {
            return try Self.writeQuickInfo(accounts: accounts, fields: fields, to: destination, now: now)
        }
        let bundle = try bundle(document: document, accounts: accounts, includeAttachments: includeAttachments, now: now)
        let stamp = Self.dateStamp(now)
        switch format {
        case .quickInfo: preconditionFailure("Handled before building the full bundle")
        case .readableFolder:
            let folder = Self.uniqueURL(destination.appendingPathComponent("Vault Export \(stamp)", isDirectory: true))
            try writeReadableFolder(bundle, to: folder)
            return folder
        case .encryptedArchive(let passphrase):
            guard !passphrase.isEmpty else { throw ExportError.emptyPassphrase }
            let file = Self.uniqueURL(destination.appendingPathComponent("Vault Export \(stamp).vaultexport"))
            let data = try Self.sealArchive(bundle, passphrase: passphrase)
            try data.write(to: file, options: [.atomic])
            return file
        }
    }

    func writeReadableFolder(_ bundle: ExportBundle, to folder: URL) throws {
        let fm = FileManager.default
        try fm.createDirectory(at: folder, withIntermediateDirectories: true)
        let readme = """
        Vault export, \(ISO8601DateFormatter().string(from: bundle.exportedAt))
        One folder per account. account.json holds login, password, notes and details.
        <login>.maFile is the Steam Guard file for Steam Desktop Authenticator.
        This folder is NOT encrypted. Keep the drive somewhere safe.
        """
        try readme.write(to: folder.appendingPathComponent("README.txt"), atomically: true, encoding: .utf8)
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        encoder.dateEncodingStrategy = .iso8601
        for acct in bundle.accounts {
            let dir = Self.uniqueURL(folder.appendingPathComponent(Self.safeName(acct.login), isDirectory: true))
            try fm.createDirectory(at: dir, withIntermediateDirectories: true)
            var copy = acct
            copy.maFileJSON = nil
            copy.attachments = []
            try encoder.encode(copy).write(to: dir.appendingPathComponent("account.json"))
            if let ma = acct.maFileJSON {
                try Data(ma.utf8).write(to: dir.appendingPathComponent("\(Self.safeName(acct.login)).maFile"))
            }
            if !acct.attachments.isEmpty {
                let attDir = dir.appendingPathComponent("attachments", isDirectory: true)
                try fm.createDirectory(at: attDir, withIntermediateDirectories: true)
                for att in acct.attachments {
                    let url = Self.uniqueURL(attDir.appendingPathComponent(Self.safeName(att.filename)))
                    try (Data(base64Encoded: att.base64) ?? Data()).write(to: url)
                }
            }
        }
    }

    // MARK: Passphrase archive

    /// "VLTX" + version + 16-byte salt + iterations (UInt32 big-endian) + ChaChaPoly combined box.
    public static func sealArchive(_ bundle: ExportBundle, passphrase: String, iterations: UInt32 = pbkdf2Iterations) throws -> Data {
        let encoder = JSONEncoder()
        encoder.dateEncodingStrategy = .iso8601
        let plain = try encoder.encode(bundle)
        var salt = Data(count: 16)
        salt.withUnsafeMutableBytes { _ = SecRandomCopyBytes(kSecRandomDefault, 16, $0.baseAddress!) }
        let key = try deriveKey(passphrase: passphrase, salt: salt, iterations: iterations)
        var out = archiveMagic
        out.append(archiveVersion)
        out.append(salt)
        var iterBE = iterations.bigEndian
        out.append(Data(bytes: &iterBE, count: 4))
        out.append(try ChaChaPoly.seal(plain, using: key).combined)
        return out
    }

    public static func openArchive(_ data: Data, passphrase: String) throws -> ExportBundle {
        let headerLen = archiveMagic.count + 1 + 16 + 4
        guard data.count > headerLen + 28, data.prefix(archiveMagic.count) == archiveMagic, data[archiveMagic.count] == archiveVersion else {
            throw ExportError.badArchive
        }
        var offset = archiveMagic.count + 1
        let salt = data[offset..<offset + 16]; offset += 16
        let iterations = data[offset..<offset + 4].reduce(UInt32(0)) { $0 << 8 | UInt32($1) }; offset += 4
        // The unauthenticated header must not request unbounded work when an
        // archive is selected in the app. Current exports use 600,000 rounds.
        guard iterations > 0, iterations <= 5_000_000 else { throw ExportError.badArchive }
        let key = try deriveKey(passphrase: passphrase, salt: Data(salt), iterations: iterations)
        let plain: Data
        do {
            plain = try ChaChaPoly.open(try ChaChaPoly.SealedBox(combined: data[offset...]), using: key)
        } catch {
            throw ExportError.wrongPassphrase
        }
        let decoder = JSONDecoder()
        decoder.dateDecodingStrategy = .iso8601
        return try decoder.decode(ExportBundle.self, from: plain)
    }

    static func deriveKey(passphrase: String, salt: Data, iterations: UInt32) throws -> SymmetricKey {
        guard !passphrase.isEmpty else { throw ExportError.emptyPassphrase }
        var derived = Data(count: 32)
        let pass = Array(passphrase.utf8)
        let status = derived.withUnsafeMutableBytes { out in
            salt.withUnsafeBytes { s in
                CCKeyDerivationPBKDF(CCPBKDFAlgorithm(kCCPBKDF2), pass.map { Int8(bitPattern: $0) }, pass.count,
                                     s.baseAddress!.assumingMemoryBound(to: UInt8.self), salt.count,
                                     CCPseudoRandomAlgorithm(kCCPRFHmacAlgSHA256), iterations,
                                     out.baseAddress!.assumingMemoryBound(to: UInt8.self), 32)
            }
        }
        guard status == kCCSuccess else { throw ExportError.badArchive }
        return SymmetricKey(data: derived)
    }

    // MARK: Helpers

    static func dateStamp(_ date: Date) -> String {
        let f = DateFormatter()
        f.locale = Locale(identifier: "en_US_POSIX")
        f.dateFormat = "yyyy-MM-dd"
        return f.string(from: date)
    }

    static func safeName(_ s: String) -> String {
        let bad = CharacterSet(charactersIn: "/:\\?%*|\"<>").union(.controlCharacters)
        let cleaned = s.components(separatedBy: bad).joined(separator: "_")
        return cleaned.isEmpty ? "account" : cleaned
    }

    /// Appends " 2", " 3"... when the path already exists.
    static func uniqueURL(_ url: URL) -> URL {
        let fm = FileManager.default
        guard fm.fileExists(atPath: url.path) else { return url }
        let ext = url.pathExtension
        let base = url.deletingPathExtension().lastPathComponent
        let dir = url.deletingLastPathComponent()
        for n in 2...999 {
            var candidate = dir.appendingPathComponent("\(base) \(n)")
            if !ext.isEmpty { candidate = candidate.appendingPathExtension(ext) }
            if !fm.fileExists(atPath: candidate.path) { return candidate }
        }
        return url
    }
}
