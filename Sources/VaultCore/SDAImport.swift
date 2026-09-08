import Foundation
import CommonCrypto

/// Reads a Steam Desktop Authenticator maFiles folder (the SDA mac port and
/// upstream SDA share the layout): `manifest.json` next to one `*.maFile` per
/// account. When the store is encrypted every maFile is base64 AES-256-CBC
/// ciphertext, keyed by PBKDF2-HMAC-SHA1 over the user's passkey with a
/// per-entry salt and IV recorded in the manifest.
public struct SDAManifest: Codable, Equatable, Sendable {
    public struct Entry: Codable, Equatable, Sendable {
        public var filename: String
        public var steamID: String?
        public var encryptionIV: String?
        public var encryptionSalt: String?

        enum CodingKeys: String, CodingKey {
            case filename, steamID = "steamid", encryptionIV = "encryption_iv", encryptionSalt = "encryption_salt"
        }

        public init(filename: String, steamID: String? = nil, encryptionIV: String? = nil, encryptionSalt: String? = nil) {
            self.filename = filename; self.steamID = steamID; self.encryptionIV = encryptionIV; self.encryptionSalt = encryptionSalt
        }

        public init(from decoder: Decoder) throws {
            let c = try decoder.container(keyedBy: CodingKeys.self)
            filename = try c.decode(String.self, forKey: .filename)
            // SDA writes steamid as a number; some forks write a string.
            if let n = try? c.decode(UInt64.self, forKey: .steamID) { steamID = String(n) }
            else { steamID = try? c.decode(String.self, forKey: .steamID) }
            encryptionIV = try c.decodeIfPresent(String.self, forKey: .encryptionIV)
            encryptionSalt = try c.decodeIfPresent(String.self, forKey: .encryptionSalt)
        }

        public func encode(to encoder: Encoder) throws {
            var c = encoder.container(keyedBy: CodingKeys.self)
            try c.encode(filename, forKey: .filename)
            if let s = steamID, let n = UInt64(s) { try c.encode(n, forKey: .steamID) } else { try c.encodeIfPresent(steamID, forKey: .steamID) }
            try c.encodeIfPresent(encryptionIV, forKey: .encryptionIV)
            try c.encodeIfPresent(encryptionSalt, forKey: .encryptionSalt)
        }
    }

    public var encrypted: Bool
    public var entries: [Entry]

    enum CodingKeys: String, CodingKey { case encrypted, entries }

    public init(encrypted: Bool, entries: [Entry]) { self.encrypted = encrypted; self.entries = entries }

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        encrypted = try c.decodeIfPresent(Bool.self, forKey: .encrypted) ?? false
        entries = try c.decodeIfPresent([Entry].self, forKey: .entries) ?? []
    }

    public static func parse(_ data: Data) throws -> SDAManifest {
        do { return try JSONDecoder().decode(SDAManifest.self, from: data) }
        catch { throw SDAImportError.badManifest }
    }
}

public enum SDAImportError: LocalizedError, Equatable {
    case folderNotFound
    case badManifest
    case missingFile(String)
    case notEncryptedEntry(String)
    case wrongPasskey
    case corrupt(String)

    public var errorDescription: String? {
        switch self {
        case .folderNotFound: return "No SDA maFiles folder was found."
        case .badManifest: return "manifest.json could not be read."
        case .missingFile(let f): return "\(f) is listed in the manifest but missing."
        case .notEncryptedEntry(let f): return "\(f) has no encryption salt or IV in the manifest."
        case .wrongPasskey: return "Wrong passkey."
        case .corrupt(let f): return "\(f) could not be decrypted."
        }
    }
}

/// SDA's FileEncryptor scheme: PBKDF2-HMAC-SHA1, 50 000 rounds, 32-byte key,
/// AES-256-CBC with PKCS7 padding. No authentication tag, so a wrong passkey is
/// detected by the padding check and by whether the result parses as JSON.
public enum SDACrypto {
    public static let iterations: UInt32 = 50_000
    public static let saltLength = 8
    public static let ivLength = 16
    public static let keyLength = 32

    public static func deriveKey(passkey: String, salt: Data) -> Data {
        var key = Data(count: keyLength)
        let pass = Array(passkey.utf8)
        let status = key.withUnsafeMutableBytes { keyPtr in
            salt.withUnsafeBytes { saltPtr in
                CCKeyDerivationPBKDF(CCPBKDFAlgorithm(kCCPBKDF2),
                                     pass.map { Int8(bitPattern: $0) }, pass.count,
                                     saltPtr.bindMemory(to: UInt8.self).baseAddress, salt.count,
                                     CCPseudoRandomAlgorithm(kCCPRFHmacAlgSHA1), iterations,
                                     keyPtr.bindMemory(to: UInt8.self).baseAddress, keyLength)
            }
        }
        precondition(status == kCCSuccess, "PBKDF2 failed: \(status)")
        return key
    }

    public static func decrypt(ciphertext: Data, passkey: String, salt: Data, iv: Data) throws -> Data {
        try aes(.decrypt, ciphertext, key: deriveKey(passkey: passkey, salt: salt), iv: iv)
    }

    /// Used by tests and by anyone who wants to write an SDA-compatible store.
    public static func encrypt(plaintext: Data, passkey: String, salt: Data, iv: Data) throws -> Data {
        try aes(.encrypt, plaintext, key: deriveKey(passkey: passkey, salt: salt), iv: iv)
    }

    enum Direction { case encrypt, decrypt }

    private static func aes(_ dir: Direction, _ input: Data, key: Data, iv: Data) throws -> Data {
        guard iv.count == kCCBlockSizeAES128, key.count == keyLength else { throw SDAImportError.wrongPasskey }
        let outCapacity = input.count + kCCBlockSizeAES128
        var out = Data(count: outCapacity)
        var moved = 0
        let status = out.withUnsafeMutableBytes { outPtr in
            input.withUnsafeBytes { inPtr in
                key.withUnsafeBytes { keyPtr in
                    iv.withUnsafeBytes { ivPtr in
                        CCCrypt(CCOperation(dir == .encrypt ? kCCEncrypt : kCCDecrypt),
                                CCAlgorithm(kCCAlgorithmAES), CCOptions(kCCOptionPKCS7Padding),
                                keyPtr.baseAddress, key.count, ivPtr.baseAddress,
                                inPtr.baseAddress, input.count,
                                outPtr.baseAddress, outCapacity, &moved)
                    }
                }
            }
        }
        guard status == kCCSuccess else { throw SDAImportError.wrongPasskey }
        return out.prefix(moved)
    }
}

/// A maFiles folder on disk, read lazily so the passkey is only needed when
/// the store is actually encrypted.
public struct SDAStore: Sendable {
    public let directory: URL
    public let manifest: SDAManifest

    /// Where the SDA mac port keeps its store.
    public static var defaultDirectory: URL {
        FileManager.default.homeDirectoryForCurrentUser
            .appendingPathComponent("Library/Application Support/sda-mac/maFiles", isDirectory: true)
    }

    public static func exists(at url: URL = defaultDirectory) -> Bool {
        FileManager.default.fileExists(atPath: url.appendingPathComponent("manifest.json").path)
    }

    /// Opens `directory`. A folder of plain maFiles without a manifest is also
    /// accepted and treated as unencrypted.
    public init(directory: URL) throws {
        var isDir: ObjCBool = false
        guard FileManager.default.fileExists(atPath: directory.path, isDirectory: &isDir), isDir.boolValue else {
            throw SDAImportError.folderNotFound
        }
        self.directory = directory
        let manifestURL = directory.appendingPathComponent("manifest.json")
        if let data = try? Data(contentsOf: manifestURL) {
            manifest = try SDAManifest.parse(data)
        } else {
            let items = (try? FileManager.default.contentsOfDirectory(at: directory, includingPropertiesForKeys: nil)) ?? []
            let entries = items.filter { $0.pathExtension.lowercased() == "mafile" }
                .map { SDAManifest.Entry(filename: $0.lastPathComponent) }
                .sorted { $0.filename < $1.filename }
            manifest = SDAManifest(encrypted: false, entries: entries)
        }
    }

    public var isEncrypted: Bool { manifest.encrypted }
    public var count: Int { manifest.entries.count }

    /// Decrypted (or plain) maFile JSON for one manifest entry.
    public func maFileData(for entry: SDAManifest.Entry, passkey: String?) throws -> Data {
        let url = directory.appendingPathComponent(entry.filename)
        guard let raw = try? Data(contentsOf: url) else { throw SDAImportError.missingFile(entry.filename) }
        guard manifest.encrypted else { return raw }
        guard let ivB64 = entry.encryptionIV, let saltB64 = entry.encryptionSalt,
              let iv = Data(base64Encoded: ivB64), let salt = Data(base64Encoded: saltB64) else {
            throw SDAImportError.notEncryptedEntry(entry.filename)
        }
        guard let text = String(data: raw, encoding: .utf8),
              let ciphertext = Data(base64Encoded: text.trimmingCharacters(in: .whitespacesAndNewlines)) else {
            throw SDAImportError.corrupt(entry.filename)
        }
        let plain: Data
        do { plain = try SDACrypto.decrypt(ciphertext: ciphertext, passkey: passkey ?? "", salt: salt, iv: iv) }
        catch { throw SDAImportError.wrongPasskey }
        // No MAC in the format: a wrong passkey that survives the padding check yields garbage.
        guard (try? JSONSerialization.jsonObject(with: plain)) != nil else { throw SDAImportError.wrongPasskey }
        return plain
    }

    /// Checks the passkey against the first entry without decrypting everything.
    public func verify(passkey: String) -> Bool {
        guard manifest.encrypted, let first = manifest.entries.first else { return true }
        return (try? maFileData(for: first, passkey: passkey)) != nil
    }
}
