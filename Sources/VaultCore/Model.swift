import Foundation

/// Everything Vault stores, as one document. Encrypted as a whole on disk.
public struct VaultDocument: Codable, Equatable, Sendable {
    public var version: Int = 1
    public var groups: [Group]
    public var accounts: [Account]
    public var proxySettings: ProxySettings?
    public var cargoPairing: CargoPairing?

    public init(groups: [Group] = Group.defaults, accounts: [Account] = []) {
        self.groups = groups
        self.accounts = accounts
    }
}

/// Kept separately from VaultDocument so editing an account never rewrites its history.
public struct HistoryDocument: Codable, Equatable, Sendable {
    public var version: Int = 1
    public var entries: [HistoryEntry]

    public init(entries: [HistoryEntry] = []) { self.entries = entries }
}

public enum HistoryKind: String, Codable, Sendable {
    case changed, deleted, restored, created, imported
}

public struct HistoryEntry: Codable, Equatable, Identifiable, Sendable {
    public var id: UUID
    public var accountID: UUID
    public var kind: HistoryKind
    public var at: Date
    public var summary: String
    /// Full state before the change. Attachment bytes stay in the encrypted blob store.
    public var before: Account?
    public var changedFields: [String]

    public init(id: UUID = UUID(), accountID: UUID, kind: HistoryKind, at: Date = Date(),
                summary: String, before: Account? = nil, changedFields: [String] = []) {
        self.id = id; self.accountID = accountID; self.kind = kind; self.at = at
        self.summary = summary; self.before = before; self.changedFields = changedFields
    }
}

public struct Group: Codable, Equatable, Identifiable, Sendable {
    public var id: UUID
    public var name: String
    public var colorHex: String
    /// Accounts in a granting group may be read by the engine through the door API.
    public var grantsEngineAccess: Bool

    public init(id: UUID = UUID(), name: String, colorHex: String, grantsEngineAccess: Bool = false) {
        self.id = id; self.name = name; self.colorHex = colorHex; self.grantsEngineAccess = grantsEngineAccess
    }

    public static let defaults: [Group] = [
        Group(name: "Runners", colorHex: "#1F3A5F", grantsEngineAccess: true),
        Group(name: "Main", colorHex: "#5E5CE6"),
        Group(name: "Holding", colorHex: "#34C759"),
    ]
}

/// Steam Guard material lifted from a maFile. Kept verbatim so export can round-trip.
public struct GuardSecrets: Codable, Equatable, Sendable {
    public var sharedSecret: String
    public var identitySecret: String
    public var revocationCode: String?
    public var deviceID: String?
    /// The original maFile JSON, untouched, for export and for session data Vault does not model.
    public var maFileJSON: String?

    public init(sharedSecret: String, identitySecret: String, revocationCode: String? = nil, deviceID: String? = nil, maFileJSON: String? = nil) {
        self.sharedSecret = sharedSecret; self.identitySecret = identitySecret
        self.revocationCode = revocationCode; self.deviceID = deviceID; self.maFileJSON = maFileJSON
    }

    public var sharedSecretData: Data? { Data(base64Encoded: sharedSecret) }
    public var identitySecretData: Data? { Data(base64Encoded: identitySecret) }
}

public enum FieldKind: String, Codable, Sendable { case text, secret }

/// A labeled detail on an account: phone number, e-mail, CD key, wallet code...
public struct Field: Codable, Equatable, Identifiable, Sendable {
    public var id: UUID
    public var label: String
    public var value: String
    public var kind: FieldKind

    public init(id: UUID = UUID(), label: String, value: String, kind: FieldKind = .text) {
        self.id = id; self.label = label; self.value = value; self.kind = kind
    }

    public static let presetLabels = ["Phone number", "Email", "Recovery email", "CD key", "Wallet code", "Trade URL", "Steam API key", "Profile URL", "Proxy", "Birthday", "Custom"]
    public static func presetKind(for label: String) -> FieldKind {
        ["CD key", "Wallet code", "Steam API key", "Proxy"].contains(label) ? .secret : .text
    }
}

/// A file attached to an account. The bytes live in a separate encrypted blob.
public struct Attachment: Codable, Equatable, Identifiable, Sendable {
    public var id: UUID
    public var filename: String
    public var label: String
    public var byteCount: Int
    public var addedAt: Date

    public init(id: UUID = UUID(), filename: String, label: String, byteCount: Int, addedAt: Date = Date()) {
        self.id = id; self.filename = filename; self.label = label; self.byteCount = byteCount; self.addedAt = addedAt
    }
}

public struct Account: Codable, Equatable, Identifiable, Sendable {
    public var id: UUID
    public var displayName: String
    public var login: String
    public var password: String
    public var steamID: String?
    public var guardSecrets: GuardSecrets?
    public var groupID: UUID?
    public var archived: Bool
    public var agentVisible: Bool
    public var fields: [Field]
    public var notes: String
    public var attachments: [Attachment]
    /// Steam web session (tokens) used for trade confirmations. Nil until the user signs in.
    public var webSession: WebSession?
    /// Opt-in collection settings and non-secret status, inside the encrypted document.
    public var steamDetailsOptions: SteamDetailsOptions?
    public var steamDetailsLastSavedAt: Date?
    public var steamDetailsSummary: String?
    public var steamRegistration: SteamRegistration?
    public var steamGuardSetup: SteamGuardSetupRecord?
    /// Grant metadata only. Cargo refresh tokens remain in the sealed handoff file.
    public var cargoGrant: CargoGrant?
    public var createdAt: Date
    public var updatedAt: Date

    public init(id: UUID = UUID(), displayName: String, login: String, password: String = "", steamID: String? = nil,
                guardSecrets: GuardSecrets? = nil, groupID: UUID? = nil, archived: Bool = false, agentVisible: Bool = false,
                fields: [Field] = [], notes: String = "", attachments: [Attachment] = [], createdAt: Date = Date(), updatedAt: Date = Date()) {
        self.id = id; self.displayName = displayName; self.login = login; self.password = password; self.steamID = steamID
        self.guardSecrets = guardSecrets; self.groupID = groupID; self.archived = archived; self.agentVisible = agentVisible
        self.fields = fields; self.notes = notes; self.attachments = attachments; self.createdAt = createdAt; self.updatedAt = updatedAt
    }

    /// Builds an account from a parsed maFile plus its raw JSON.
    public init(maFile: MaFile, rawJSON: String?, groupID: UUID? = nil) {
        self.init(displayName: maFile.accountName, login: maFile.accountName, steamID: maFile.steamID,
                  guardSecrets: GuardSecrets(sharedSecret: maFile.sharedSecret, identitySecret: maFile.identitySecret,
                                             revocationCode: maFile.revocationCode, deviceID: maFile.deviceID, maFileJSON: rawJSON),
                  groupID: groupID)
    }

    public var hasGuard: Bool { guardSecrets?.sharedSecretData != nil }

    /// Two-letter avatar text: "Harbor 01" -> "H1", "Main" -> "MA", "quietmain" -> "QU".
    public var initials: String {
        let parts = displayName.split(separator: " ")
        if parts.count >= 2, let a = parts[0].first {
            let b = parts.last!
            let second = b.allSatisfy(\.isNumber) ? b.last! : b.first!
            return String([a, second]).uppercased()
        }
        return String(displayName.prefix(2)).uppercased()
    }
}

/// Standing grant metadata; revocation preserves the account and its history.
public struct CargoGrant: Codable, Equatable, Sendable {
    public var grantID: UUID
    public var grantedAt: Date
    public var tokenExpiresAt: Date
    public var revokedAt: Date?

    public init(grantID: UUID, grantedAt: Date, tokenExpiresAt: Date, revokedAt: Date? = nil) {
        self.grantID = grantID; self.grantedAt = grantedAt
        self.tokenExpiresAt = tokenExpiresAt; self.revokedAt = revokedAt
    }
}

/// Private material is encoded only as part of the encrypted VaultDocument.
/// Public-key exports use a separate, explicitly public representation in V-3.
public struct CargoPairing: Codable, Equatable, Sendable, CustomStringConvertible, CustomDebugStringConvertible, CustomReflectable {
    public var signingPrivateKey: Data
    public var cargoPublicKey: Data?
    public var cargoFingerprint: String?

    public init(signingPrivateKey: Data, cargoPublicKey: Data? = nil, cargoFingerprint: String? = nil) {
        self.signingPrivateKey = signingPrivateKey
        self.cargoPublicKey = cargoPublicKey; self.cargoFingerprint = cargoFingerprint
    }

    public var description: String { "<CargoPairing: redacted>" }
    public var debugDescription: String { description }
    public var customMirror: Mirror { Mirror(self, children: [:]) }
}
