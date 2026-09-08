import SwiftUI
import VaultCore

struct AccountDetailsView: View {
    let account: Account
    @State private var section = "account"
    var body: some View {
        VStack(spacing: 0) {
            Picker("Account section", selection: $section) {
                Text("Account information").tag("account")
                Text("Utilities").tag("utilities")
                Text("Network").tag("network")
                Text("History").tag("history")
            }
            .pickerStyle(.segmented).labelsHidden().padding(.horizontal, 20).padding(.top, 14).padding(.bottom, 4)
            switch section {
            case "utilities": AccountUtilitiesView(account: account)
            case "history": AccountHistoryView(account: account)
            case "network": ScrollView { ProxySettingsPane(accountID: account.id).padding(20) }
            default: AccountEditor(account: account)
            }
        }
    }
}

struct AccountUtilitiesView: View {
    @EnvironmentObject var model: VaultModel
    let account: Account
    @State private var review: ExpanderReview?
    private var state: BackpackUtilityState { model.backpacks[account.id] ?? BackpackUtilityState() }
    private var requirements: BackpackRequirements { model.backpackUtility.requirements(for: account) }
    private var ready: Bool { requirements.ready && model.unlocked }
    private let accent = Color.blue

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 18) {
                HStack(spacing: 10) {
                    Avatar(account: account, size: 34)
                    VStack(alignment: .leading, spacing: 3) {
                        Text("Utilities").font(.ui(19, .bold))
                        Text(account.displayName).font(.ui(12)).foregroundStyle(.secondary).lineLimit(1)
                    }
                    Spacer()
                }
                SteamDetailsCard(accountID: account.id)
                backpackCard
                VStack(alignment: .leading, spacing: 12) {
                    HStack(spacing: 10) {
                        Image(systemName: "globe").font(.system(size: 19)).foregroundStyle(.blue)
                            .frame(width: 36, height: 36).background(.blue.opacity(0.1), in: RoundedRectangle(cornerRadius: 10))
                        VStack(alignment: .leading, spacing: 3) {
                            Text("Account browser").font(.ui(14, .semibold))
                            Text("Separate Chrome profile for this account.").font(.ui(11)).foregroundStyle(.secondary)
                        }
                        Spacer(minLength: 0)
                    }
                    Text(model.browser.availabilityText)
                        .font(.ui(11)).foregroundStyle(.secondary)
                    Text("Open a Steam page below to automatically fill this account’s login if Steam asks you to sign in. The Vault Autofill card appears at the bottom-right of this account’s browser. Use it to refill the login or enter a Guard code. On other sites, choose Sign in through Steam first. Keep Vault unlocked.")
                        .font(.ui(11)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
                    HStack {
                        BrowserMenu(account: account)
                        Spacer()
                    }
                    BrowserLinkButton(title: "Chrome passwords", url: AccountBrowserService.passwordManagerURL,
                                      open: { Task { await model.browser.openPasswordManager(accountID: account.id) } },
                                      copy: { model.copyText(AccountBrowserService.passwordManagerURL.absoluteString) })
                        .font(.ui(11))
                    HStack(spacing: 12) {
                        Button("Copy login") { model.copyText(account.login) }.disabled(account.login.isEmpty)
                        Button("Copy password") { model.copyText(account.password) }.disabled(account.password.isEmpty)
                        Button("Copy Guard code") { model.copy(account) }.disabled(account.guardSecrets?.sharedSecretData == nil)
                    }.buttonStyle(.link).font(.ui(11))
                    Text("Login fills once after opening a page from Vault and leaves any input you’ve already entered alone. You control Sign in. On Steam’s code screen, click Autofill code in the corner card; Steam may then continue. Reopen a page from Vault after unlocking to reconnect.")
                        .font(.ui(10)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
                }.padding(16).background(card)
                HStack(spacing: 14) {
                    Button { model.openFolder(for: account) } label: { Label("Account files", systemImage: "folder") }
                    Spacer()
                    Button { model.copyText(account.steamID ?? "") } label: { Label("Copy SteamID", systemImage: "doc.on.doc") }
                        .disabled(account.steamID?.isEmpty != false)
                }.buttonStyle(.link).font(.ui(11)).padding(.horizontal, 2)
            }.padding(20)
        }
        .sheet(item: $review) { item in
            ExpanderReviewView(account: account, review: item) {
                review = nil
                model.backpackUtility.useExpander(accountID: account.id, assetID: item.assetID, expectedSlots: item.slots)
            }
        }
    }

    private var backpackCard: some View {
        VStack(alignment: .leading, spacing: 16) {
            HStack(spacing: 10) {
                Image(systemName: "backpack.fill").font(.system(size: 21)).foregroundStyle(accent)
                    .frame(width: 42, height: 42)
                    .background(accent.opacity(0.12), in: RoundedRectangle(cornerRadius: 12))
                VStack(alignment: .leading, spacing: 3) {
                    Text("Backpack expander").font(.ui(15, .semibold))
                    Text("TF2 backpack capacity").font(.ui(11)).foregroundStyle(.secondary)
                }
                Spacer(minLength: 4)
            }
            if let snapshot = state.snapshot {
                HStack(spacing: 0) {
                    metric("Capacity", value: "\(snapshot.slots)")
                    metric("Free slots", value: "\(snapshot.freeSlots)")
                    metric("Expanders", value: "\(snapshot.expanders.count)")
                }.padding(.vertical, 2)
                VStack(alignment: .leading, spacing: 7) {
                    GeometryReader { geometry in
                        ZStack(alignment: .leading) {
                            Capsule().fill(.primary.opacity(0.06))
                            Capsule().fill(accent).frame(width: max(0, geometry.size.width * min(1, Double(snapshot.occupied) / Double(snapshot.slots))))
                        }
                    }.frame(height: 5)
                    HStack {
                        Text("\(snapshot.occupied) items · \(snapshot.premium ? "Premium" : "Free") account")
                        Spacer()
                        if let checkedAt = state.checkedAt { Text(checkedAt, style: .time) }
                    }.font(.ui(10)).foregroundStyle(.secondary)
                }
                if !state.busy {
                    if snapshot.slots >= 4000 {
                        Text("Maximum backpack capacity reached.").font(.ui(12)).foregroundStyle(.secondary)
                    } else if snapshot.expanders.isEmpty {
                        Text("No backpack expanders in this account’s inventory.").font(.ui(12)).foregroundStyle(.secondary)
                    } else {
                        HStack(spacing: 10) {
                            VStack(alignment: .leading, spacing: 3) {
                                Text("+\(min(100, 4000 - snapshot.slots)) slots").font(.ui(14, .semibold))
                                Text("Uses one owned expander").font(.ui(10)).foregroundStyle(.secondary)
                            }
                            Spacer()
                            Button("Review & use…") {
                                if let assetID = snapshot.expanders.first { review = ExpanderReview(assetID: assetID, slots: snapshot.slots) }
                            }.buttonStyle(.borderedProminent).controlSize(.regular)
                        }
                        .padding(12).background(accent.opacity(0.08), in: RoundedRectangle(cornerRadius: 10))
                    }
                }
            } else if !state.busy && ready && state.message == nil {
                VStack(alignment: .leading, spacing: 5) {
                    Label("Required account details are saved", systemImage: "checkmark.circle")
                        .font(.ui(12, .medium)).foregroundStyle(.primary)
                    Text("Backpack not checked yet.").font(.ui(11)).foregroundStyle(.secondary)
                }
            }
            if ready, let message = state.message {
                Label { Text(message).fixedSize(horizontal: false, vertical: true) } icon: {
                    Image(systemName: state.succeeded ? "checkmark.circle.fill" : "info.circle")
                }
                .font(.ui(11)).foregroundStyle(state.succeeded ? Color.green : Color.secondary)
            }
            if model.proxyProtected(account.id) {
                Label("TF2 uses this account’s saved proxy through the restricted Steam relay.", systemImage: "lock.shield")
                    .font(.ui(11)).foregroundStyle(.secondary)
            }
            if !ready {
                VStack(alignment: .leading, spacing: 7) {
                    Text(requirements.issueSummary)
                        .font(.ui(12, .medium)).foregroundStyle(.primary)
                    Text(requirements.availableSummary)
                        .font(.ui(11)).foregroundStyle(.secondary)
                }.fixedSize(horizontal: false, vertical: true)
            }
            Divider()
            HStack(spacing: 8) {
                if state.busy {
                    ProgressView().controlSize(.small)
                    Text(state.phase).font(.ui(11)).foregroundStyle(.secondary)
                    Spacer(minLength: 2)
                    if !state.usingItem {
                        Button("Cancel") { model.backpackUtility.cancel(accountID: account.id) }.font(.ui(11)).buttonStyle(.link)
                    }
                } else {
                    Button { model.backpackUtility.inspect(accountID: account.id) } label: {
                        Label(state.snapshot == nil ? "Check backpack" : "Refresh", systemImage: "arrow.clockwise")
                    }.disabled(!ready)
                    Spacer()
                    if !ready {
                        Text("Unavailable").font(.ui(10)).foregroundStyle(.secondary)
                    }
                }
            }
        }
        .padding(16)
        .background {
            RoundedRectangle(cornerRadius: 16)
                .fill(Color(nsColor: .windowBackgroundColor))
        }
        .overlay(RoundedRectangle(cornerRadius: 16).strokeBorder(Color.primary.opacity(0.08), lineWidth: 1))
    }

    private var card: some View { RoundedRectangle(cornerRadius: 14).fill(Color(nsColor: .windowBackgroundColor)) }
    private func metric(_ label: String, value: String) -> some View {
        VStack(alignment: .leading, spacing: 4) {
            Text(value).font(.ui(24, .semibold)).monospacedDigit()
            Text(label).font(.ui(10)).foregroundStyle(.secondary)
        }.frame(maxWidth: .infinity, alignment: .leading)
    }
}

struct ExpanderReview: Identifiable {
    let id = UUID()
    let assetID: String
    let slots: Int
}

struct ExpanderReviewView: View {
    @Environment(\.dismiss) private var dismiss
    let account: Account
    let review: ExpanderReview
    let use: () -> Void
    var body: some View {
        VStack(alignment: .leading, spacing: 18) {
            HStack(spacing: 12) {
                Avatar(account: account, size: 40)
                VStack(alignment: .leading, spacing: 3) {
                    Text("Use one backpack expander?").font(.ui(16, .semibold))
                    Text(account.displayName).font(.ui(12)).foregroundStyle(.secondary)
                }
            }
            HStack {
                Text("\(review.slots)").font(.ui(28, .semibold))
                Image(systemName: "arrow.right").foregroundStyle(.secondary).padding(.horizontal, 12)
                Text("\(min(4000, review.slots + 100)) slots").font(.ui(28, .semibold)).foregroundStyle(.blue)
            }.frame(maxWidth: .infinity).padding(.vertical, 14)
                .background(.blue.opacity(0.08), in: RoundedRectangle(cornerRadius: 12))
            Text("This permanently consumes one expander from this account’s TF2 backpack. Vault will check the item and capacity again before using it.")
                .font(.ui(12)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
            Text("SteamID \(account.steamID ?? "—") · Item \(review.assetID)")
                .font(.ui(10)).foregroundStyle(.tertiary).textSelection(.enabled)
            HStack {
                Button("Cancel") { dismiss() }.keyboardShortcut(.cancelAction)
                Spacer()
                Button("Use one expander", action: use).buttonStyle(.borderedProminent)
            }
        }.padding(24).frame(width: 410)
    }
}
