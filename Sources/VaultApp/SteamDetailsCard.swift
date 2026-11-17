import SwiftUI
import VaultCore

struct SteamDetailsCard: View {
    @EnvironmentObject var model: VaultModel
    let accountID: UUID
    private var account: Account? { model.accounts.first(where: { $0.id == accountID }) }
    private var options: SteamDetailsOptions { account?.steamDetailsOptions ?? SteamDetailsOptions() }
    @State private var revealedFields: Set<UUID> = []

    @State private var expanderQuantity = 1

    var body: some View {
        if let account {
            let matchable = account.steamID.map(BrowserPagePolicy.validSteamID) == true && BrowserPagePolicy.validAccountName(account.login)
            VStack(alignment: .leading, spacing: 10) {
                HStack(spacing: 10) {
                    Image(systemName: "star.fill").font(.system(size: 18)).foregroundStyle(.blue)
                    VStack(alignment: .leading, spacing: 3) {
                        Text("Quick links").font(.ui(13, .semibold))
                        Text("Open in this account’s browser. Vault saves keys and codes it sees there.").font(.ui(10)).foregroundStyle(.secondary)
                    }
                    Spacer(minLength: 0)
                }
                VStack(alignment: .leading, spacing: 8) {
                    HStack(spacing: 8) {
                        pageButton("Steam API key", action: .apiKey)
                        pageButton("Redeem wallet code", action: .redeemWalletCode)
                    }
                    HStack(spacing: 8) {
                        expanderButton
                        Stepper(value: $expanderQuantity, in: BrowserAction.expanderQuantities) {
                            Text("× \(expanderQuantity)").font(.ui(11).monospacedDigit())
                        }
                        .controlSize(.small).fixedSize()
                        .help("How many backpack expanders to buy, 1 to 10")
                        .accessibilityLabel("Expander quantity")
                    }
                    pageButton("backpack.tf API key & access token", action: .backpackAPI)
                    Text("On backpack.tf, open your account menu if capture hasn’t started. Its profile link lets Vault verify the account before saving.")
                        .font(.ui(10)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
                }
                .font(.ui(11)).disabled(account.archived)
                HStack(spacing: 8) {
                    pageButton("Trade URL", action: .tradePrivacy)
                    pageButton("Profile", action: .profile)
                    pageButton("Activate game key", action: .activateGameKey)
                }.font(.ui(11)).disabled(account.archived)
                if !matchable {
                    Text("Save a valid SteamID64 and login name so Vault can match the browser to this account and auto-save.")
                        .font(.ui(10)).foregroundStyle(.orange).fixedSize(horizontal: false, vertical: true)
                }
                Toggle("Update existing values", isOn: setting(\.updateExisting))
                    .toggleStyle(.checkbox).font(.ui(11))
                    .help(options.updateExisting ? "Updates saved details when the page shows a new value." : "Fills missing details and keeps values you already saved.")
                Text("Wallet codes and game keys are saved only after Steam confirms success. After unlocking Vault, reopen a page from here to reconnect.")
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
            .onChange(of: accountID) { _, _ in revealedFields.removeAll(); expanderQuantity = 1 }
            .onChange(of: model.unlocked) { _, unlocked in if !unlocked { revealedFields.removeAll() } }
        }
    }
    /// Steam's buy page for `expanderQuantity` expanders. Only the closed set of
    /// launch pages in `BrowserAction.isLaunchPage` can be opened.
    private var expanderButton: some View {
        let quantity = expanderQuantity
        let url = BrowserAction.backpackExpandersURL(quantity: quantity)
        return BrowserLinkButton(title: quantity == 1 ? "Buy 1 backpack expander" : "Buy \(quantity) backpack expanders", url: url,
                                 open: { Task { await model.browser.open(accountID: accountID, action: .backpackExpanders, page: url) } },
                                 copy: { model.copyText(url.absoluteString) })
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
}
