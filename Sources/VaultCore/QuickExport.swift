import Foundation

public enum QuickExportField: String, CaseIterable, Identifiable, Sendable {
    case login, password, steamID, tradeURL, apiKey, profileURL, backpackAPIKey, backpackAccessToken, walletCodes, gameKeys, sharedSecret, identitySecret, revocationCode, deviceID, maFile
    public var id: String { rawValue }
    public var title: String {
        switch self {
        case .login: return "Login"
        case .password: return "Password"
        case .steamID: return "SteamID64"
        case .tradeURL: return SteamDetail.tradeURL.label
        case .apiKey: return SteamDetail.apiKey.label
        case .profileURL: return SteamDetail.profileURL.label
        case .backpackAPIKey: return SteamDetail.backpackAPIKey.label
        case .backpackAccessToken: return SteamDetail.backpackAccessToken.label
        case .walletCodes: return "Wallet codes"
        case .gameKeys: return "Game keys"
        case .sharedSecret: return "Shared secret"
        case .identitySecret: return "Identity secret"
        case .revocationCode: return "Revocation code"
        case .deviceID: return "Device ID"
        case .maFile: return "maFile"
        }
    }
    public func value(for account: Account) -> String? {
        let value: String?
        switch self {
        case .login: value = account.login
        case .password: value = account.password
        case .steamID: value = account.steamID
        case .tradeURL: value = savedDetail(.tradeURL, for: account)
        case .apiKey: value = savedDetail(.apiKey, for: account)
        case .profileURL: value = savedDetail(.profileURL, for: account)
        case .backpackAPIKey: value = savedDetail(.backpackAPIKey, for: account)
        case .backpackAccessToken: value = savedDetail(.backpackAccessToken, for: account)
        case .walletCodes, .gameKeys:
            let detail: SteamDetail = self == .gameKeys ? .gameKey : .walletCode
            let codes = account.fields.filter { detail.matches($0) && !$0.value.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty }
            value = codes.isEmpty ? nil : codes.map(\.value).joined(separator: "\n")
        case .sharedSecret: value = account.guardSecrets?.sharedSecret
        case .identitySecret: value = account.guardSecrets?.identitySecret
        case .revocationCode: value = account.guardSecrets?.revocationCode
        case .deviceID: value = account.guardSecrets?.deviceID
        case .maFile: value = account.guardSecrets.flatMap { Exporter.maFileJSON(for: account, secrets: $0) }
        }
        return value.flatMap { $0.isEmpty ? nil : $0 }
    }

    private func savedDetail(_ detail: SteamDetail, for account: Account) -> String? {
        account.fields.first {
            detail.matches($0) && !$0.value.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
        }?.value
    }
}

extension Exporter {
    /// A single value stays paste-ready (including raw maFile JSON). Multiple
    /// fields/accounts are labeled so their values cannot be confused.
    public static func quickInfoClipboard(accounts: [Account], fields: Set<QuickExportField>) throws -> String {
        guard !accounts.isEmpty else { throw ExportError.nothingToExport }
        guard !fields.isEmpty else { throw ExportError.noFieldsSelected }
        let ordered = QuickExportField.allCases.filter { fields.contains($0) }
        guard accounts.contains(where: { account in ordered.contains { $0.value(for: account) != nil } }) else {
            throw ExportError.nothingToCopy
        }
        if accounts.count == 1, ordered.count == 1 {
            return ordered[0].value(for: accounts[0])!
        }
        return accounts.map { account in
            let values = ordered.map { "\($0.title): \($0.value(for: account) ?? "Not saved")" }.joined(separator: "\n")
            guard accounts.count > 1 else { return values }
            let name = account.login.isEmpty ? account.displayName : account.login
            return "Account: \(name)\n\(values)"
        }.joined(separator: "\n\n")
    }

    /// Only the chosen fields enter this output; it never builds a full bundle
    /// or decrypts attachments. maFiles remain separate, compatible SDA files.
    public static func quickInfoText(for account: Account, fields: Set<QuickExportField>) -> String {
        QuickExportField.allCases.filter { fields.contains($0) && $0 != .maFile }
            .map { field in
                if field == .walletCodes || field == .gameKeys {
                    let detail: SteamDetail = field == .gameKeys ? .gameKey : .walletCode
                    let codes = account.fields.filter { detail.matches($0) && !$0.value.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty }
                    if !codes.isEmpty { return codes.map { "\($0.label): \($0.value)" }.joined(separator: "\n") }
                }
                return "\(field.title): \(field.value(for: account) ?? "Not saved")"
            }.joined(separator: "\n") + "\n"
    }

    static func writeQuickInfo(accounts: [Account], fields: Set<QuickExportField>, to destination: URL, now: Date) throws -> URL {
        guard !accounts.isEmpty else { throw ExportError.nothingToExport }
        guard !fields.isEmpty else { throw ExportError.noFieldsSelected }
        let folder = uniqueURL(destination.appendingPathComponent("Vault Quick Export \(dateStamp(now))", isDirectory: true))
        let fm = FileManager.default
        try fm.createDirectory(at: folder, withIntermediateDirectories: false, attributes: [.posixPermissions: 0o700])
        do {
            var missingMaFiles: [String] = []
            for account in accounts {
                let name = safeName(account.login.isEmpty ? account.displayName : account.login)
                if !fields.subtracting([.maFile]).isEmpty {
                    try writePrivate(Data(quickInfoText(for: account, fields: fields).utf8), to: uniqueURL(folder.appendingPathComponent(name + ".txt")))
                }
                if fields.contains(.maFile) {
                    if let raw = QuickExportField.maFile.value(for: account) {
                        try writePrivate(Data(raw.utf8), to: uniqueURL(folder.appendingPathComponent(name + ".maFile")))
                    } else { missingMaFiles.append(account.login.isEmpty ? account.displayName : account.login) }
                }
            }
            if !missingMaFiles.isEmpty {
                let text = "maFile not saved for:\n" + missingMaFiles.joined(separator: "\n") + "\n"
                try writePrivate(Data(text.utf8), to: uniqueURL(folder.appendingPathComponent("Missing maFiles.txt")))
            }
            return folder
        } catch {
            try? fm.removeItem(at: folder)
            throw error
        }
    }

    private static func writePrivate(_ data: Data, to url: URL) throws {
        try data.write(to: url, options: .atomic)
        try FileManager.default.setAttributes([.posixPermissions: 0o600], ofItemAtPath: url.path)
    }
}
