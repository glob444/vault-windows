import AppKit
import SwiftUI
import VaultCore

/// Only page metadata lives in this model. A native click queues a short-lived
/// command; the extension still validates the active tab, document and account.
@MainActor final class BrowserAutofillState: ObservableObject {
    struct Page: Decodable, Equatable {
        let tabID: Int?
        let documentID: String?
        let pageURL: String?
        let screen: String?
    }
    @Published var displayName = ""
    @Published var accountName = ""
    @Published var hasPassword = false
    @Published var hasGuard = false
    @Published var page: Page?
    @Published var status: String?
    @Published var busy = false
    @Published var collapsed = false
    /// Newest first. See `BrowserCaptureReceipt.merging`.
    @Published var receipts: [BrowserCaptureReceipt] = []
    var lastSeen: TimeInterval = 0
    private var pending: (id: UUID, kind: String, page: Page, expires: TimeInterval)?
    private var inFlight: UUID?
    private var busyUntil: TimeInterval = 0
    var shouldShow: Bool { fresh || !receipts.isEmpty }
    var fresh: Bool { ProcessInfo.processInfo.systemUptime - lastSeen < 7 }

    func canFill(_ kind: String) -> Bool {
        guard fresh, !busy, let page, page.tabID != nil, page.documentID != nil,
              let url = page.pageURL, BrowserPagePolicy.isLoginPage(url) else { return false }
        return kind == "login" ? hasPassword && page.screen == "login" : kind == "guardCode" && hasGuard && page.screen == "guard"
    }
    func update(account: Account, page: Page) {
        if self.page != page {
            status = nil; busy = false; pending = nil; inFlight = nil
        }
        self.page = page
        displayName = account.displayName; accountName = account.login
        hasPassword = !account.password.isEmpty; hasGuard = account.guardSecrets?.sharedSecretData != nil
        lastSeen = ProcessInfo.processInfo.systemUptime
        if busy, busyUntil <= lastSeen {
            self.pending = nil; busy = false; status = "The page changed. Try filling again."
        }
    }
    func request(_ kind: String) {
        guard canFill(kind), let page else { return }
        pending = (UUID(), kind, page, ProcessInfo.processInfo.systemUptime + 5)
        busy = true; busyUntil = ProcessInfo.processInfo.systemUptime + 12
        status = kind == "login" ? "Filling login…" : "Getting a fresh Guard code…"
    }
    func takeCommand() -> [String: Any]? {
        guard let command = pending else { return nil }
        pending = nil
        guard fresh, command.expires > ProcessInfo.processInfo.systemUptime, command.page == page else {
            busy = false; status = "The page changed. Try filling again."; return nil
        }
        inFlight = command.id
        return ["id": command.id.uuidString, "kind": command.kind]
    }
    func complete(id: UUID, success: Bool) {
        guard inFlight == id else { return }
        inFlight = nil; busy = false
        status = success ? "Filled. Continue on Steam." : "Could not fill. Check the Steam page and try again."
    }
    var hint: String {
        if let status { return status }
        switch page?.screen {
        case "login": return hasPassword ? "Fill this account’s Steam login." : "Save this account’s password in Vault to fill."
        case "guard": return hasGuard ? "Your Steam Guard code is ready to fill." : "Add this account’s Steam Guard authenticator to Vault to fill codes."
        case "guardChoice": return "Choose “Enter a code instead” on Steam to fill a Guard code."
        case "otherAccount": return "This Steam page belongs to another account."
        default: return "Choose “Sign in through Steam” on this site. Autofill becomes available on Steam’s login page."
        }
    }
}

struct BrowserAutofillOverlayView: View {
    @ObservedObject var state: BrowserAutofillState
    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            HStack(spacing: 9) {
                Image(systemName: "key.fill").foregroundStyle(Color.accentColor)
                Text("Vault Autofill").font(.ui(13, .semibold))
                Spacer()
                Button { state.collapsed.toggle() } label: {
                    Image(systemName: state.collapsed ? "chevron.up" : "chevron.down")
                        .frame(width: 28, height: 24).contentShape(Rectangle())
                }.buttonStyle(.plain).accessibilityLabel(state.collapsed ? "Expand autofill" : "Minimize autofill")
            }
            if !state.collapsed {
                VStack(alignment: .leading, spacing: 3) {
                    Text(state.displayName).font(.ui(13, .semibold))
                    Text(state.accountName).font(.ui(11)).foregroundStyle(.secondary)
                }
                HStack {
                    Button("Autofill login") { state.request("login") }
                        .disabled(!state.canFill("login"))
                    Button("Autofill code") { state.request("guardCode") }
                        .disabled(!state.canFill("guardCode"))
                }.buttonStyle(.bordered).controlSize(.regular)
                Text(state.hint).font(.ui(11)).foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
                if !state.receipts.isEmpty {
                    Divider()
                    // The account is named above, so each card shows only its detail.
                    ForEach(state.receipts, id: \.id) { receipt in
                        ReceiptOverlayView(receipt: receipt, accountName: state.accountName, displayName: state.displayName,
                                           showsAccount: false, close: { state.receipts.removeAll { $0.id == receipt.id } })
                            .padding(.horizontal, -16)
                    }
                }
            }
        }
        .padding(16).frame(width: 360).fixedSize(horizontal: false, vertical: true)
        .foregroundStyle(.primary)
        .background(Color(nsColor: .windowBackgroundColor), in: RoundedRectangle(cornerRadius: 13))
        .overlay(RoundedRectangle(cornerRadius: 13).strokeBorder(Color.primary.opacity(0.08), lineWidth: 1))
    }
}
