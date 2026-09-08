import SwiftUI
import VaultCore

struct AccountConfirmationsWindow: View {
    @EnvironmentObject var model: VaultModel
    @Environment(\.dismissWindow) private var dismissWindow
    let accountID: UUID

    var body: some View {
        Group {
            if model.unlocked {
                ConfirmationsView(accountID: accountID, onDone: {
                    dismissWindow(id: "confirmations", value: accountID)
                })
            } else {
                LockedView().frame(width: 500, height: 460)
            }
        }
        .onAppear { model.windowDidAppear("confirmations:\(accountID)") }
        .onDisappear { model.windowDidDisappear("confirmations:\(accountID)") }
    }
}

/// Pending trade / market confirmations, for exactly one account.
struct ConfirmationsView: View {
    @EnvironmentObject var model: VaultModel
    @Environment(\.dismiss) private var dismiss
    @Environment(\.openWindow) private var openWindow
    let accountID: UUID
    var onDone: (() -> Void)? = nil
    @State private var confirmAll: (accept: Bool, account: Account, confs: [Confirmation])?
    @State private var busy = false
    @State private var selectedConfirmation: Confirmation?

    private var account: Account? { model.accounts.first { $0.id == accountID } }
    private var list: [Confirmation] { model.confirmations[accountID] ?? [] }
    private var loading: Bool { model.loadingConfirmations.contains(accountID) }

    var body: some View {
        VStack(spacing: 0) {
            HStack(spacing: 12) {
                if let account { Avatar(account: account, size: 40) }
                VStack(alignment: .leading, spacing: 4) {
                    Text(account?.displayName ?? "Account unavailable")
                        .font(.ui(16, .semibold)).lineLimit(1)
                    Text("Steam confirmations")
                        .font(.ui(11)).foregroundStyle(.secondary)
                }
                Spacer(minLength: 8)
                if !list.isEmpty && account?.webSession != nil { PendingBadge(count: list.count) }
                Button { refresh() } label: {
                    Image(systemName: "arrow.clockwise").font(.ui(13, .medium))
                        .frame(width: 30, height: 30)
                        .background(.primary.opacity(0.05), in: RoundedRectangle(cornerRadius: 8))
                }
                .buttonStyle(.plain).help("Refresh confirmations")
                .disabled(account?.webSession == nil || loading || busy)
            }
            .padding(20)
            Divider().opacity(0.5)
            if let account {
                content(for: account)
            } else {
                ConfirmationStatusPanel(symbol: "person.crop.circle.badge.questionmark", tint: .secondary,
                                        title: "Account unavailable", message: "This account is no longer in Vault.") { EmptyView() }
            }
            Divider().opacity(0.5)
            HStack {
                if let account, account.login != account.displayName {
                    Text(account.login).font(.ui(11)).foregroundStyle(.secondary).lineLimit(1)
                }
                Spacer()
                Button("Done") {
                    if let onDone { onDone() } else { dismiss() }
                }.keyboardShortcut(.cancelAction)
            }
            .padding(.horizontal, 20).padding(.vertical, 12)
        }
        .frame(width: selectedConfirmation == nil ? 500 : 680, height: selectedConfirmation == nil ? 460 : 640)
        .background(Color(nsColor: .windowBackgroundColor))
        .font(.ui(13))
        .onAppear { refresh() }
        .onChange(of: account?.webSession != nil) { _, _ in selectedConfirmation = nil; refresh() }
        .onChange(of: list) { _, fresh in
            if let selectedConfirmation, !fresh.contains(where: { $0.id == selectedConfirmation.id && $0.nonce == selectedConfirmation.nonce }) {
                self.selectedConfirmation = nil
            }
        }
        .confirmationDialog(confirmAll.map { "\($0.accept ? "Accept" : "Deny") all \($0.confs.count) for \($0.account.displayName)?" } ?? "",
                            isPresented: Binding(get: { confirmAll != nil }, set: { if !$0 { confirmAll = nil } })) {
            if let c = confirmAll {
                Button(c.accept ? "Accept all" : "Deny all", role: c.accept ? nil : .destructive) { act(c.confs, c.account, accept: c.accept) }
            }
        } message: { Text("Steam applies these immediately.") }
    }

    @ViewBuilder
    private func content(for account: Account) -> some View {
        if model.signingIn.contains(accountID) {
            ConfirmationStatusPanel(symbol: "person.crop.circle", tint: .accentColor, title: "Signing in…",
                                    message: "Connecting this account to Steam.", isLoading: true) { EmptyView() }
        } else if account.webSession == nil {
            let needsSetup = account.password.isEmpty || !account.hasGuard
            ConfirmationStatusPanel(symbol: "lock.open", tint: .orange, title: "Sign in to Steam",
                                    message: signedOutMessage(account)) {
                if let error = model.confirmationErrors[accountID] {
                    Text(error).font(.ui(11)).foregroundStyle(.red)
                        .multilineTextAlignment(.center).fixedSize(horizontal: false, vertical: true)
                }
                Button(needsSetup ? "Open account in Vault" : "Sign in to Steam") {
                    if needsSetup { openAccount(account) } else { model.signIn(account) }
                }.buttonStyle(.borderedProminent).controlSize(.large)
            }
        } else if loading && list.isEmpty {
            ConfirmationStatusPanel(symbol: "arrow.clockwise", tint: .accentColor, title: "Checking Steam…",
                                    message: "Looking for pending trades and market listings.", isLoading: true) { EmptyView() }
        } else if let error = model.confirmationErrors[accountID] {
            ConfirmationStatusPanel(symbol: "exclamationmark.triangle", tint: .orange, title: "Couldn’t load confirmations",
                                    message: error) {
                Button("Try again") { refresh() }.buttonStyle(.borderedProminent).disabled(loading)
            }
        } else if let selectedConfirmation {
            ConfirmationDetailView(accountID: accountID, confirmation: selectedConfirmation, busy: busy,
                                   back: { self.selectedConfirmation = nil },
                                   action: { accept in act([selectedConfirmation], account, accept: accept) })
                .id(selectedConfirmation.id + ":" + selectedConfirmation.nonce)
        } else if list.isEmpty {
            let checked = model.confirmations[accountID] != nil
            ConfirmationStatusPanel(symbol: checked ? "checkmark.shield" : "clock", tint: checked ? .green : .secondary,
                                    title: checked ? "You’re all caught up" : "Ready to check",
                                    message: checked ? "No trades or market listings are waiting for your confirmation." : "Refresh to check this account’s pending confirmations.") {
                if !checked { Button("Check confirmations") { refresh() }.buttonStyle(.borderedProminent) }
            }
        } else {
            ScrollView {
                VStack(spacing: 12) {
                    HStack {
                        Text("\(list.count) pending").font(.ui(12, .semibold)).foregroundStyle(.secondary)
                        if loading || busy { ProgressView().controlSize(.small) }
                        Spacer()
                        if list.count > 1 {
                            Button("Deny all") { confirmAll = (false, account, list) }
                            Button("Accept all") { confirmAll = (true, account, list) }.buttonStyle(.borderedProminent)
                        }
                    }.controlSize(.small)
                    ForEach(list) { conf in
                        ConfirmationRow(conf: conf, openDetails: { selectedConfirmation = conf }) { accept in act([conf], account, accept: accept) }
                    }
                }.padding(20).disabled(busy || loading)
            }
        }
    }

    private func signedOutMessage(_ account: Account) -> String {
        if account.password.isEmpty && !account.hasGuard {
            return "Add this account’s password and Steam Guard details in Vault to get started."
        } else if account.password.isEmpty {
            return "Add this account’s password in Vault, then sign in to see its confirmations."
        } else if !account.hasGuard {
            return "Add this account’s Steam Guard details in Vault to get started."
        }
        return "This account isn’t signed in. Connect to Steam to review its trades and market listings."
    }

    private func openAccount(_ account: Account) {
        model.selectedID = account.id
        if !model.showDetails { model.toggleDetails() }
        openWindow(id: "main")
        NSApp.activate(ignoringOtherApps: true)
    }

    private func refresh() {
        guard let account else { return }
        Task { await model.refreshConfirmations(for: account) }
    }

    private func act(_ confs: [Confirmation], _ account: Account, accept: Bool) {
        busy = true
        Task { await model.respond(confs, for: account, accept: accept); busy = false }
    }
}

struct ConfirmationStatusPanel<Actions: View>: View {
    let symbol: String
    let tint: Color
    let title: String
    let message: String
    var isLoading = false
    @ViewBuilder var actions: () -> Actions

    var body: some View {
        VStack(spacing: 0) {
            ZStack {
                RoundedRectangle(cornerRadius: 18).fill(tint.opacity(0.10))
                if isLoading {
                    ProgressView().controlSize(.regular)
                } else {
                    Image(systemName: symbol).font(.system(size: 25, weight: .regular)).foregroundStyle(tint)
                }
            }.frame(width: 64, height: 64)
            .padding(.bottom, 18)
            Text(title).font(.ui(20, .semibold)).multilineTextAlignment(.center)
            Text(message).font(.ui(12)).foregroundStyle(.secondary)
                .multilineTextAlignment(.center).lineSpacing(3)
                .fixedSize(horizontal: false, vertical: true)
                .padding(.top, 8)
            VStack(spacing: 12) { actions() }.padding(.top, 20)
        }
        .frame(maxWidth: 320)
        .padding(24)
        .frame(maxWidth: .infinity, maxHeight: .infinity)
    }
}

struct ConfirmationRow: View {
    let conf: Confirmation
    let openDetails: () -> Void
    let action: (Bool) -> Void
    @State private var hovering = false

    var body: some View {
        VStack(spacing: 12) {
            Button(action: openDetails) {
                HStack(alignment: .top, spacing: 12) {
                    icon
                    VStack(alignment: .leading, spacing: 5) {
                        HStack(spacing: 6) {
                            Text(conf.typeName).font(.ui(10, .semibold)).foregroundStyle(.secondary)
                            if let t = conf.creationTime {
                                Text(t, style: .relative).font(.ui(10)).foregroundStyle(.tertiary)
                            }
                        }
                        Text(conf.headline).font(.ui(14, .semibold)).foregroundStyle(.primary)
                        ForEach(Array(conf.summary.enumerated()), id: \.offset) { _, line in
                            Text(line).font(.ui(12)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
                        }
                        Text("View details").font(.ui(11, .medium)).foregroundStyle(Color.accentColor).padding(.top, 3)
                    }.frame(maxWidth: .infinity, alignment: .leading)
                    Image(systemName: "chevron.right").font(.system(size: 11, weight: .semibold)).foregroundStyle(.tertiary).padding(.top, 14)
                }.contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .help("Inspect this confirmation’s details")
            Divider().opacity(0.5)
            ConfirmationActionBar(confirmation: conf, action: action)
        }
        .padding(14)
        .background(RoundedRectangle(cornerRadius: 13).fill(Color(nsColor: .controlBackgroundColor)))
        .overlay(RoundedRectangle(cornerRadius: 13).strokeBorder(Color.primary.opacity(hovering ? 0.13 : 0.06), lineWidth: 1))
        .onHover { hovering = $0 }
    }

    private var icon: some View {
        ZStack {
            RoundedRectangle(cornerRadius: 8).fill(Color(nsColor: .systemGray).opacity(0.2)).frame(width: 40, height: 40)
            symbol // No implicit URLSession / CDN connections outside the Steam transport.
        }
    }
    private var symbol: some View {
        Image(systemName: conf.kind == .marketListing ? "tag" : (conf.kind == .trade ? "arrow.left.arrow.right" : "checkmark.shield"))
            .foregroundStyle(.secondary)
    }
}
