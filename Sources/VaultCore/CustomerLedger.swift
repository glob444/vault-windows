import Foundation
import CryptoKit

/// One person you deal with: who they are, how to reach them, what you know
/// about them, and screenshots. Not a Steam account Vault signs in to.
public struct Customer: Codable, Equatable, Identifiable, Sendable {
    public var id: UUID
    public var name: String
    /// SteamID64 or a profile link, as typed.
    public var steam: String
    public var discord: String
    /// Comma-separated, e.g. "vip, repeat buyer". Kept as typed so editing never fights the cursor.
    public var tags: String
    public var fields: [Field]
    public var notes: String
    public var attachments: [Attachment]
    public var createdAt: Date
    public var updatedAt: Date

    public init(id: UUID = UUID(), name: String, steam: String = "", discord: String = "", tags: String = "",
                fields: [Field] = [], notes: String = "", attachments: [Attachment] = [],
                createdAt: Date = Date(), updatedAt: Date = Date()) {
        self.id = id; self.name = name; self.steam = steam; self.discord = discord; self.tags = tags
        self.fields = fields; self.notes = notes; self.attachments = attachments
        self.createdAt = createdAt; self.updatedAt = updatedAt
    }

    /// Missing keys get defaults, so a ledger written by a later Vault still opens.
    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        id = try c.decode(UUID.self, forKey: .id)
        name = try c.decodeIfPresent(String.self, forKey: .name) ?? ""
        steam = try c.decodeIfPresent(String.self, forKey: .steam) ?? ""
        discord = try c.decodeIfPresent(String.self, forKey: .discord) ?? ""
        tags = try c.decodeIfPresent(String.self, forKey: .tags) ?? ""
        fields = try c.decodeIfPresent([Field].self, forKey: .fields) ?? []
        notes = try c.decodeIfPresent(String.self, forKey: .notes) ?? ""
        attachments = try c.decodeIfPresent([Attachment].self, forKey: .attachments) ?? []
        createdAt = try c.decodeIfPresent(Date.self, forKey: .createdAt) ?? Date(timeIntervalSince1970: 0)
        updatedAt = try c.decodeIfPresent(Date.self, forKey: .updatedAt) ?? createdAt
    }

    public var displayName: String {
        let trimmed = name.trimmingCharacters(in: .whitespacesAndNewlines)
        return trimmed.isEmpty ? "Unnamed customer" : trimmed
    }

    public var tagList: [String] {
        tags.split(separator: ",").map { $0.trimmingCharacters(in: .whitespaces) }.filter { !$0.isEmpty }
    }

    /// Case-insensitive match on everything typed about the customer.
    public func matches(_ query: String) -> Bool {
        let q = query.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !q.isEmpty else { return true }
        let haystack = [name, steam, discord, tags, notes] + fields.map(\.value) + attachments.map(\.label)
        return haystack.contains { $0.range(of: q, options: [.caseInsensitive, .diacriticInsensitive]) != nil }
    }

    /// Opens the Steam field in a browser: a SteamID64 becomes its profile link, a typed link opens as is.
    public var steamProfileURL: URL? {
        let s = steam.trimmingCharacters(in: .whitespacesAndNewlines)
        if s.count == 17, s.hasPrefix("7656"), s.allSatisfy(\.isASCIIDigit) {
            return URL(string: "https://steamcommunity.com/profiles/\(s)")
        }
        if s.lowercased().hasPrefix("steamcommunity.com/") { return URL(string: "https://" + s) }
        guard let url = URL(string: s), let scheme = url.scheme?.lowercased(), scheme == "https" || scheme == "http",
              url.host?.isEmpty == false else { return nil }
        return url
    }

    /// Extra details a customer can get beyond Steam, Discord and tags.
    public static let detailPresets = ["Telegram", "Email", "Trade URL", "Wallet address", "Website", "Real name", "Country"]
}

private extension Character {
    var isASCIIDigit: Bool { ("0"..."9").contains(self) }
}

/// The customer ledger: its own sealed file (customers.bin) beside vault.bin,
/// with screenshots in customer-files/. Kept out of VaultDocument so account
/// saves, restores and the account attachment purge never touch it.
public struct CustomerLedger: Codable, Equatable, Sendable {
    public var version: Int
    public var customers: [Customer]

    public init(version: Int = 1, customers: [Customer] = []) {
        self.version = version; self.customers = customers
    }

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        version = try c.decodeIfPresent(Int.self, forKey: .version) ?? 1
        customers = try c.decodeIfPresent([Customer].self, forKey: .customers) ?? []
    }

    public var fileIDs: Set<UUID> { Set(customers.flatMap(\.attachments).map(\.id)) }
}

extension VaultStore {
    public var customersURL: URL { directory.appendingPathComponent("customers.bin") }
    public var customerFilesDirectory: URL { directory.appendingPathComponent("customer-files", isDirectory: true) }

    /// No file yet means an empty ledger. A file that exists but does not open throws,
    /// so the caller can refuse to save over it.
    public func loadCustomers(key: SymmetricKey) throws -> CustomerLedger {
        guard FileManager.default.fileExists(atPath: customersURL.path) else { return CustomerLedger() }
        let decoder = JSONDecoder()
        decoder.dateDecodingStrategy = .iso8601
        return try decoder.decode(CustomerLedger.self, from: Self.open(Data(contentsOf: customersURL), key: key))
    }

    /// The ledger saves on every keystroke, so it keeps at most one backup per
    /// `backupEvery` (10 minutes by default): the 10 backups then reach back hours,
    /// not ten keystrokes. `forceBackup` takes one now, before a removal.
    public func saveCustomers(_ ledger: CustomerLedger, key: SymmetricKey, forceBackup: Bool = false,
                              backupEvery: TimeInterval = 600, now: Date = Date()) throws {
        let encoder = JSONEncoder()
        encoder.dateEncodingStrategy = .iso8601
        encoder.outputFormatting = [.sortedKeys]
        let sealed = try Self.seal(encoder.encode(ledger), key: key)
        var obsolete: [URL] = []
        if FileManager.default.fileExists(atPath: customersURL.path) {
            let due = forceBackup || latestCustomersBackup().map { now.timeIntervalSince($0) >= backupEvery } ?? true
            if due { obsolete = try backUp(customersURL, keeping: 10) }
        }
        try writeAtomically(sealed, to: customersURL)
        for old in obsolete { try? FileManager.default.removeItem(at: old) }
    }

    /// When the newest customers-<date>.bin backup was taken, if there is one.
    func latestCustomersBackup() -> Date? {
        let prefix = customersURL.deletingPathExtension().lastPathComponent + "-"
        let formatter = ISO8601DateFormatter()
        formatter.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        let names = (try? FileManager.default.contentsOfDirectory(atPath: backupsDirectory.path)) ?? []
        return names.compactMap { name -> Date? in
            guard name.hasPrefix(prefix), name.hasSuffix(".bin") else { return nil }
            return formatter.date(from: String(name.dropFirst(prefix.count).dropLast(4)))
        }.max()
    }

    public func saveCustomerFile(_ data: Data, id: UUID, key: SymmetricKey) throws {
        try writeAtomically(Self.seal(data, key: key), to: customerFileURL(id))
    }

    public func loadCustomerFile(id: UUID, key: SymmetricKey) throws -> Data {
        try Self.open(Data(contentsOf: customerFileURL(id)), key: key)
    }

    public func deleteCustomerFile(id: UUID) throws {
        let url = customerFileURL(id)
        if FileManager.default.fileExists(atPath: url.path) { try FileManager.default.removeItem(at: url) }
    }

    private func customerFileURL(_ id: UUID) -> URL {
        customerFilesDirectory.appendingPathComponent(id.uuidString + ".bin")
    }
}
