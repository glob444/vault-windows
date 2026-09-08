import Foundation

/// Gap-filling imports never replace credentials or fields that are already set.
public enum AccountMerge {
    @discardableResult
    public static func fill(_ account: inout Account, from imported: ImportedAccount, attachments: [Attachment] = []) -> Bool {
        guard imported.login.isEmpty || imported.login.caseInsensitiveCompare(account.login) == .orderedSame else { return false }
        if let existingID = account.steamID, let importedID = imported.steamID, existingID != importedID { return false }
        let original = account
        if account.password.isEmpty, let password = imported.password { account.password = password }
        if account.steamID == nil { account.steamID = imported.steamID }
        if account.guardSecrets == nil {
            account.guardSecrets = imported.guardSecrets
        } else if var guardSecrets = imported.guardSecrets, account.guardSecrets?.maFileJSON == nil {
            // A raw maFile must describe the same Guard material, or exporting
            // it would silently replace the account's existing credentials.
            guardSecrets.maFileJSON = nil
            if guardSecrets == account.guardSecrets { account.guardSecrets?.maFileJSON = imported.maFileJSON }
        }
        for field in imported.fields where !account.fields.contains(where: {
            let redemption = SteamDetail.allCases.first { $0.isRedemption && $0.matches(field) }
            return $0.value == field.value || (redemption == nil && $0.label.caseInsensitiveCompare(field.label) == .orderedSame) ||
                (redemption?.matches($0) == true && WalletCode.fingerprint($0.value) == WalletCode.fingerprint(field.value))
        }) {
            account.fields.append(field)
        }
        for attachment in attachments where !account.attachments.contains(where: {
            $0.filename == attachment.filename && $0.byteCount == attachment.byteCount
        }) {
            account.attachments.append(attachment)
        }
        guard account != original else { return false }
        account.updatedAt = Date()
        return true
    }

    /// A partially useful file must stay in the inbox if any parsed values
    /// could not be retained. A successful fill alone does not guarantee this.
    public static func containsValues(from imported: ImportedAccount, in account: Account) -> Bool {
        if let value = imported.password, value != account.password { return false }
        if let value = imported.steamID, value != account.steamID { return false }
        if let value = imported.sharedSecret, value != account.guardSecrets?.sharedSecret { return false }
        if let value = imported.identitySecret, value != account.guardSecrets?.identitySecret { return false }
        if let value = imported.revocationCode, value != account.guardSecrets?.revocationCode { return false }
        if let value = imported.deviceID, value != account.guardSecrets?.deviceID { return false }
        if let value = imported.maFileJSON, value != account.guardSecrets?.maFileJSON { return false }
        return imported.fields.allSatisfy { field in
            account.fields.contains { $0.label.caseInsensitiveCompare(field.label) == .orderedSame && $0.value == field.value }
        }
    }
}
