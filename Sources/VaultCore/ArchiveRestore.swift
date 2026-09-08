import Foundation
import CryptoKit

public enum VaultRecoveryError: Error, LocalizedError, Equatable {
    case invalidArchive(String), confirmationRequired, authenticationRequired, busy
    case keyNotDeleted, recoveryFailed

    public var errorDescription: String? {
        switch self {
        case .invalidArchive(let reason): return "Cannot restore this archive: \(reason)"
        case .confirmationRequired: return "Type the confirmation word before continuing."
        case .authenticationRequired: return "Authenticate again to restore or reset Vault."
        case .busy: return "Close Vault's account browsers and wait for Steam operations to stop, then try again."
        case .keyNotDeleted: return "The old master key could not be removed. Vault was not reset."
        case .recoveryFailed: return "Recovery could not finish. Keep the Vault folder and its dated recovery folders, then retry recovery."
        }
    }
}

/// A completely validated archive, held in memory until the user confirms.
/// Attachment names are metadata only; their on-disk paths use generated UUIDs.
public struct ArchiveRestore: Sendable {
    public let document: VaultDocument
    public let attachments: [UUID: Data]
    public let exportedAt: Date

    public static func open(_ data: Data, passphrase: String) throws -> ArchiveRestore {
        try ArchiveRestore(bundle: Exporter.openArchive(data, passphrase: passphrase))
    }

    public init(bundle: ExportBundle) throws {
        guard bundle.format == "vault-export", bundle.version == 1 else {
            throw VaultRecoveryError.invalidArchive("unsupported format or version.")
        }
        guard !bundle.accounts.isEmpty else { throw VaultRecoveryError.invalidArchive("no accounts were exported.") }
        let now = Date(timeIntervalSince1970: floor(Date().timeIntervalSince1970))
        var document = VaultDocument(groups: [])
        var attachments: [UUID: Data] = [:]
        var logins: Set<String> = [], steamIDs: Set<String> = []
        for exported in bundle.accounts {
            let login = exported.login.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
            if !login.isEmpty, !logins.insert(login).inserted {
                throw VaultRecoveryError.invalidArchive("duplicate login \(exported.login).")
            }
            var account = Account(displayName: exported.displayName, login: exported.login,
                                  password: exported.password, steamID: exported.steamID,
                                  archived: exported.archived, fields: exported.fields, notes: exported.notes,
                                  createdAt: now, updatedAt: now)
            guard Set(exported.fields.map(\.id)).count == exported.fields.count else {
                throw VaultRecoveryError.invalidArchive("duplicate fields for \(exported.login).")
            }
            if let name = exported.group {
                if let group = document.groups.first(where: { $0.name == name }) {
                    account.groupID = group.id
                } else {
                    let group = Group(name: name, colorHex: "#5E5CE6")
                    document.groups.append(group); account.groupID = group.id
                }
            }
            if let raw = exported.maFileJSON {
                let ma: MaFile
                do { ma = try MaFile.parse(Data(raw.utf8)) }
                catch { throw VaultRecoveryError.invalidArchive("unreadable Steam Guard data for \(exported.login).") }
                guard ma.accountName.trimmingCharacters(in: .whitespacesAndNewlines).lowercased() == login,
                      Data(base64Encoded: ma.sharedSecret)?.isEmpty == false,
                      Data(base64Encoded: ma.identitySecret)?.isEmpty == false,
                      exported.steamID == nil || ma.steamID == nil || exported.steamID == ma.steamID else {
                    throw VaultRecoveryError.invalidArchive("Steam Guard identity or secrets do not match \(exported.login).")
                }
                account.steamID = exported.steamID ?? ma.steamID
                account.guardSecrets = GuardSecrets(sharedSecret: ma.sharedSecret, identitySecret: ma.identitySecret,
                                                   revocationCode: ma.revocationCode, deviceID: ma.deviceID, maFileJSON: raw)
            }
            if let steamID = account.steamID, !steamID.isEmpty, !steamIDs.insert(steamID).inserted {
                throw VaultRecoveryError.invalidArchive("duplicate SteamID \(steamID).")
            }
            for exportedAttachment in exported.attachments {
                guard let data = Data(base64Encoded: exportedAttachment.base64) else {
                    throw VaultRecoveryError.invalidArchive("invalid attachment \(exportedAttachment.filename).")
                }
                let attachment = Attachment(filename: exportedAttachment.filename, label: exportedAttachment.label,
                                            byteCount: data.count, addedAt: now)
                account.attachments.append(attachment)
                attachments[attachment.id] = data
            }
            document.accounts.append(account)
        }
        self.document = document; self.attachments = attachments; self.exportedAt = bundle.exportedAt
    }

    func save(to store: VaultStore, key: SymmetricKey) throws {
        for (id, data) in attachments { try store.saveAttachment(data, id: id, key: key) }
        try store.save(document, key: key)
        try store.saveHistory(HistoryDocument(), key: key)
        try verify(in: store, key: key)
    }

    func verify(in store: VaultStore, key: SymmetricKey) throws {
        guard try store.load(key: key) == document, try store.loadHistory(key: key) == HistoryDocument() else {
            throw VaultStoreError.writeVerificationFailed
        }
        for (id, bytes) in attachments {
            guard try store.loadAttachment(id: id, key: key) == bytes else { throw VaultStoreError.writeVerificationFailed }
        }
    }
}
