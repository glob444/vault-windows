import Foundation
import VaultCore

enum BrowserCaptureStatus: String, Decodable { case ready, signedOut, wrongAccount, unconfirmed }
struct BrowserCaptureNotice {
    let message: String
    let successful: Bool
    var waitingForSignIn = false
}

/// Short-lived receipts stay in the unlocked native app. The browser can read
/// them only through its account-bound native grant, never through capture HTTP.
struct BrowserCaptureReceipt {
    let id = UUID()
    let detail: SteamDetail
    let outcome: SteamDetailCaptureResult.Outcome
    let message: String
    let value: String?
    let observedValue: String?
    let fieldLabel: String?
    let recordedAt = Date()

    /// Cards shown at once in the browser overlay. One page can save several
    /// details back to back (backpack.tf shows its API key and access token
    /// together), so a new receipt must not hide the one before it.
    static let visibleLimit = 4
    /// Adds `receipt` as the newest card. A newer receipt replaces an older one
    /// for the same detail; redemptions are distinct codes, so each keeps its card.
    static func merging(_ receipt: BrowserCaptureReceipt, into list: [BrowserCaptureReceipt]) -> [BrowserCaptureReceipt] {
        let rest = list.filter { receipt.detail.isRedemption ? $0.id != receipt.id : $0.detail != receipt.detail }
        return Array(([receipt] + rest).prefix(visibleLimit))
    }

    var json: [String: Any] {
        var result: [String: Any] = ["id": id.uuidString, "detail": detail.rawValue, "label": detail.label,
            "outcome": outcome.rawValue, "message": message, "recordedAt": recordedAt.timeIntervalSince1970 * 1000]
        result["value"] = value
        result["observedValue"] = observedValue
        result["fieldLabel"] = fieldLabel
        return result
    }
}

extension VaultModel {
    func reportBrowserCaptureStatus(_ status: BrowserCaptureStatus, accountID: UUID, detail: SteamDetail, observedSteamID: String) throws {
        guard unlocked, let account = accounts.first(where: { $0.id == accountID }), !account.archived else { throw AssistError.denied }
        let message: String
        switch status {
        case .ready:
            guard observedSteamID == account.steamID else { throw AssistError.denied }
            // A reconnect must not erase the previous save/failure notice.
            guard browserCaptureNotices[accountID] == nil || browserCaptureNotices[accountID]?.waitingForSignIn == true else { return }
            message = "Read-only autosave connected. Save confirmations appear here in Vault."
        case .signedOut:
            guard observedSteamID.isEmpty else { throw AssistError.denied }
            message = "Sign in to this account in Chrome to save \(detail.label)."
        case .wrongAccount:
            guard !observedSteamID.isEmpty, observedSteamID != account.steamID else { throw AssistError.denied }
            message = "Chrome is signed in to a different Steam account. Nothing was saved."
        case .unconfirmed:
            guard observedSteamID == account.steamID, detail.isRedemption else { throw AssistError.denied }
            message = "Steam did not confirm \(detail == .gameKey ? "activation" : "redemption"). This \(detail.label.lowercased()) has not been saved."
        }
        browserCaptureNotices[accountID] = BrowserCaptureNotice(message: message, successful: false, waitingForSignIn: status == .signedOut || status == .wrongAccount)
    }
}
