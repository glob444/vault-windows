import SwiftUI
import VaultCore

struct SteamDetailsCard: View {
    @EnvironmentObject var model: VaultModel
    let accountID: UUID
    private var account: Account? { model.accounts.first(where: { $0.id == accountID }) }
    private var options: SteamDetailsOptions { account?.steamDetailsOptions ?? SteamDetailsOptions() }
    @State private var revealedFields: Set<UUID> = []

    var body: some View {
        if let account {
            VStack(alignment: .leading, spacing: 10) {
                HStack(spacing: 10) {
                    Image(systemName: "globe").font(.system(size: 20)).foregroundStyle(.blue)
                    VStack(alignment: .leading, spacing: 3) {
                        Text("Auto-save from browser").font(.ui(13, .semibold))
                        Text("Read-only capture. Save notices appear in Vault.").font(.ui(10)).foregroundStyle(.secondary)
                    }
                    Spacer(minLength: 0)
                    Toggle("Auto-save from browser", isOn: setting(\.enabled))
                        .labelsHidden().toggleStyle(.switch).controlSize(.small)
                }
                if options.enabled {
                    LazyVGrid(columns: [GridItem(.flexible(), alignment: .leading), GridItem(.flexible(), alignment: .leading)], alignment: .leading, spacing: 8) {
                        ForEach(SteamDetail.allCases) { detail in
                            Toggle(detail == .apiKey ? "API key" : detail.label, isOn: selected(detail))
                                .toggleStyle(.checkbox).font(.ui(11))
                        }
                    }
                    Toggle("Update existing values", isOn: setting(\.updateExisting)).toggleStyle(.checkbox).font(.ui(11))
                    if options.selected.isEmpty {
                        Text("Select at least one detail to auto-save.").font(.ui(10)).foregroundStyle(.secondary)
                    }
                    Text(options.updateExisting ? "Updates saved details when the page shows a new value." : "Fills missing details and keeps values you already saved.")
                        .font(.ui(10)).foregroundStyle(.secondary)
                    Text("Open a page below in this account’s browser. Autosave reads Steam and backpack.tf details without changing their fields. Vault confirms each save here. Wallet codes and game keys are saved only after Steam confirms success. Keys and codes stay hidden until you reveal them.")
                        .font(.ui(11)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
                    HStack(spacing: 10) {
                        pageButton("Trade URL", action: .tradePrivacy)
                        pageButton("API key", action: .apiKey)
                        pageButton("Profile", action: .profile)
                    }.font(.ui(11)).disabled(account.archived || options.selected.isEmpty ||
                        account.steamID.map(BrowserPagePolicy.validSteamID) != true || !BrowserPagePolicy.validAccountName(account.login))
                    if account.steamID.map(BrowserPagePolicy.validSteamID) != true || !BrowserPagePolicy.validAccountName(account.login) {
                        Text("Save a valid SteamID64 and login name first so Vault can match the browser to this account.")
                            .font(.ui(10)).foregroundStyle(.secondary)
                    } else {
                        Text("Requires Vault’s extension. After changing these options or unlocking Vault, reopen a page from Vault to reconnect.")
                            .font(.ui(10)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
                    }
                }
                HStack(spacing: 10) {
                    pageButton("Buy backpack expanders", action: .backpackExpanders)
                    pageButton("Redeem wallet code", action: .redeemWalletCode)
                }.font(.ui(11)).disabled(account.archived)
                pageButton("backpack.tf API access", action: .backpackAPI)
                    .font(.ui(11)).disabled(account.archived)
                if options.enabled && (!options.selected.isDisjoint(with: [.backpackAPIKey, .backpackAccessToken])) {
                    Text("On backpack.tf, open your account menu if capture hasn’t started. Its profile link lets Vault verify the account before saving.")
                        .font(.ui(10)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
                }
                pageButton("Activate game key", action: .activateGameKey)
                    .font(.ui(11)).disabled(account.archived)
                Text("Links open new tabs in this account’s Chrome window. Middle-click, ⌘-click, or right-click for Open in new tab.")
                    .font(.ui(10)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
                if let notice = model.browserCaptureNotices[accountID] {
                    Label(notice.message, systemImage: notice.successful ? "checkmark.circle.fill" : "info.circle")
                        .font(.ui(11)).foregroundStyle(notice.successful ? Color.green : Color.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                }
                savedDetails(account)
                if let message = account.steamDetailsSummary, let date = account.steamDetailsLastSavedAt {
                    Text("\(message) · \(date.formatted(date: .abbreviated, time: .shortened))")
                        .font(.ui(10)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
                }
            }
            .padding(12)
            .background(Color.blue.opacity(0.045), in: RoundedRectangle(cornerRadius: 10))
            .overlay(RoundedRectangle(cornerRadius: 10).stroke(Color.blue.opacity(0.12), lineWidth: 1))
            .onChange(of: accountID) { _, _ in revealedFields.removeAll() }
            .onChange(of: model.unlocked) { _, unlocked in if !unlocked { revealedFields.removeAll() } }
        }
    }
    private func pageButton(_ title: String, action: BrowserAction) -> some View {
        BrowserLinkButton(title: title, url: action.url,
                          open: { Task { await model.browser.open(accountID: accountID, action: action) } },
                          copy: { model.copyText(action.url.absoluteString) })
    }
    private func savedDetails(_ account: Account) -> some View {
        let fields = account.fields.filter { field in
            !field.value.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty && SteamDetail.allCases.contains { $0.matches(field) }
        }
        return VStack(alignment: .leading, spacing: 10) {
            Divider()
            Text("Saved in Vault").font(.ui(12, .semibold))
            if fields.isEmpty {
                Text("No browser details saved yet.").font(.ui(11)).foregroundStyle(.secondary)
            }
            ForEach(fields) { field in
                VStack(alignment: .leading, spacing: 4) {
                    HStack {
                        Text(field.label).font(.ui(11, .semibold))
                        Spacer(minLength: 6)
                        if field.kind == .secret {
                            Button(revealedFields.contains(field.id) ? "Hide" : "Show") {
                                if !revealedFields.insert(field.id).inserted { revealedFields.remove(field.id) }
                            }.buttonStyle(.link).font(.ui(11))
                        }
                        Button("Copy") { model.copyText(field.value) }.buttonStyle(.link).font(.ui(11))
                    }
                    Text(field.kind == .secret && !revealedFields.contains(field.id) ? "••••••••" : field.value)
                        .font(.ui(11).monospaced()).textSelection(.enabled)
                        .frame(maxWidth: .infinity, alignment: .leading).fixedSize(horizontal: false, vertical: true)
                }
            }
        }
    }
    private func setting(_ keyPath: WritableKeyPath<SteamDetailsOptions, Bool>) -> Binding<Bool> {
        Binding(get: { options[keyPath: keyPath] }, set: { value in
            var next = options; next[keyPath: keyPath] = value
            model.setSteamDetailsOptions(next, for: accountID)
        })
    }
    private func selected(_ detail: SteamDetail) -> Binding<Bool> {
        Binding(get: { options.selected.contains(detail) }, set: { value in
            var next = options
            if value { next.selected.insert(detail) } else { next.selected.remove(detail) }
            model.setSteamDetailsOptions(next, for: accountID)
        })
    }
}
