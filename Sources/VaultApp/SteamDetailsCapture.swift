import Foundation
import VaultCore

struct SteamDetailCaptureResult {
    enum Outcome: String { case saved, alreadySaved, kept, conflict }
    let outcome: Outcome
    let message: String
}

extension VaultModel {
    func setSteamDetailsOptions(_ options: SteamDetailsOptions, for accountID: UUID) {
        guard var account = accounts.first(where: { $0.id == accountID }) else { return }
        account.steamDetailsOptions = options
        update(account)
    }

    /// Called only after the browser capability, observed Steam identity and page
    /// have been verified. No Steam web session or network fetch is involved.
    func captureSteamDetail(accountID: UUID, steamID: String, page: String, detail: SteamDetail, value: String,
                            redemptionConfirmed: Bool = false) throws -> SteamDetailCaptureResult {
        do {
            let result = try saveSteamDetail(accountID: accountID, steamID: steamID, page: page, detail: detail, value: value, redemptionConfirmed: redemptionConfirmed)
            browserCaptureNotices[accountID] = BrowserCaptureNotice(message: result.message,
                successful: result.outcome == .saved || result.outcome == .alreadySaved)
            let fields = accounts.first(where: { $0.id == accountID })?.fields.filter {
                detail.matches($0) && (!detail.isRedemption || WalletCode.fingerprint($0.value) == WalletCode.fingerprint(value))
            } ?? []
            let field = fields.count == 1 ? fields.first : nil
            let receipt = BrowserCaptureReceipt(detail: detail, outcome: result.outcome, message: result.message,
                value: field?.value, observedValue: [.kept, .conflict].contains(result.outcome) ? value : nil,
                fieldLabel: field?.label)
            var receipts = browserCaptureReceipts[accountID] ?? []
            // A reload that confirms the same saved value is not a new save.
            if result.outcome == .saved || !receipts.contains(where: { $0.detail == detail && $0.value == receipt.value && $0.observedValue == receipt.observedValue &&
                ($0.outcome == result.outcome || (result.outcome == .alreadySaved && $0.outcome == .saved)) }) {
                receipts.insert(receipt, at: 0)
                browserCaptureReceipts[accountID] = Array(receipts.prefix(20))
            }
            if let account = accounts.first(where: { $0.id == accountID }) { browserReceiptDidCapture?(receipt, account) }
            return result
        } catch {
            if error is SteamWebError {
                browserCaptureNotices[accountID] = BrowserCaptureNotice(message: "Could not save \(detail.label). Keep the Steam page open; Vault will retry after the connection or storage issue is resolved.", successful: false)
            }
            throw error
        }
    }
    private func saveSteamDetail(accountID: UUID, steamID: String, page: String, detail: SteamDetail, value: String,
                                 redemptionConfirmed: Bool) throws -> SteamDetailCaptureResult {
        guard unlocked, flushHistory(for: accountID), var doc = document,
              let index = doc.accounts.firstIndex(where: { $0.id == accountID }) else { throw AssistError.denied }
        let previous = doc.accounts[index]
        let options = previous.steamDetailsOptions ?? SteamDetailsOptions()
        // Autosave is always on: any verified detail for this account is saved.
        guard previous.steamID == steamID, !previous.archived else { throw AssistError.denied }
        _ = try browserProxy(for: accountID)
        guard !detail.isRedemption || redemptionConfirmed else { throw AssistError.denied }
        let value = try SteamCapturePolicy.validatedValue(value, detail: detail, page: page, steamID: steamID)
        let matches = previous.fields.indices.filter { detail.matches(previous.fields[$0]) }
        var updated = previous
        if detail.isRedemption {
            // Redemptions accumulate; the replace-existing setting applies only
            // to single-value details such as the trade URL and API key.
            let existing = matches.first { WalletCode.fingerprint(previous.fields[$0].value) == WalletCode.fingerprint(value) }
            if let existing, previous.fields[existing].kind == .secret,
               previous.fields[existing].label.hasPrefix(detail.redeemedLabel) {
                return .init(outcome: .alreadySaved, message: "This \(detail.label.lowercased()) is already saved in Vault for future reference.")
            }
            let label = detail.redeemedLabel + String(ISO8601DateFormatter().string(from: Date()).prefix(10))
            if let existing {
                updated.fields[existing].label = label
                updated.fields[existing].value = value
                updated.fields[existing].kind = .secret
            } else { updated.fields.append(Field(label: label, value: value, kind: .secret)) }
        } else if matches.count > 1 {
            return .init(outcome: .conflict, message: "Multiple \(detail.label) fields found. Remove the duplicate in Vault, then retry.")
        } else if let fieldIndex = matches.first {
            let old = updated.fields[fieldIndex]
            if !old.value.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty && old.value != value && !options.updateExisting {
                return .init(outcome: .kept, message: "Kept your saved \(detail.label). Enable Update existing values in Vault to replace it.")
            }
            updated.fields[fieldIndex].value = value
            updated.fields[fieldIndex].kind = detail.kind
        } else { updated.fields.append(Field(label: detail.label, value: value, kind: detail.kind)) }
        guard updated.fields != previous.fields else { return .init(outcome: .alreadySaved, message: "\(detail.label) is already saved in Vault.") }
        updated.steamDetailsLastSavedAt = Date()
        updated.steamDetailsSummary = "Saved \(detail.label) from your account browser."
        updated.updatedAt = Date()
        doc.accounts[index] = updated
        guard persist(doc, recording: [changeEntry(before: previous, after: updated)]) else {
            throw SteamWebError.steam("Vault could not save this detail. Keep the Steam page open and check Vault; saving will retry automatically.")
        }
        statusMessage = "Saved \(detail.label) for \(updated.displayName)"
        return .init(outcome: .saved, message: detail.isRedemption
                     ? "\(detail.label) saved to Vault for future reference. It is marked as \(detail == .gameKey ? "activated" : "redeemed")."
                     : "\(detail.label) saved to Vault for future reference.")
    }
}
