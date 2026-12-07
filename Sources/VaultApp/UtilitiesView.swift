import SwiftUI
import VaultCore

struct AccountDetailsView: View {
    @EnvironmentObject var model: VaultModel
    let account: Account
    @State private var section = "account"
    @State private var sectionAccountID: UUID?
    // Read synchronously, so switching accounts never shows one frame of the old account's tab.
    private var shownSection: String { section == "groups" || sectionAccountID == account.id ? section : "account" }
    private static let tabs: [(tag: String, title: String)] = [
        ("account", "Account information"), ("utilities", "Utilities"), ("network", "Network"),
        ("history", "History"), ("groups", "Groups"),
    ]
    var body: some View {
        VStack(spacing: 0) {
            // Groups aren't per account: that tab stays open, with its unsaved edits, while you click through accounts.
            if shownSection == "groups" {
                readOnlyHeader
                tabBar
                GroupsManagerView()
            } else {
                accountSection.id(account.id)
            }
        }
        .onChange(of: account.id) { _, _ in if section != "groups" { section = "account" } }
    }

    private var tabBar: some View {
        DetailsTabBar(selection: Binding(get: { shownSection }, set: { section = $0; sectionAccountID = account.id }),
                      tabs: Self.tabs)
    }

    /// The Account information tab renders this same header itself, with the name editable,
    /// so AccountEditor stays the only writer while it is open.
    private var readOnlyHeader: some View {
        DetailsHeader(account: account, groupID: Binding(
            get: { account.groupID },
            set: { id in
                guard var live = model.accounts.first(where: { $0.id == account.id }) else { return }
                live.groupID = id
                model.update(live)
            })) {
            Text(account.displayName)
        }
    }

    @ViewBuilder private var accountSection: some View {
        switch shownSection {
        case "utilities": VStack(spacing: 0) { readOnlyHeader; tabBar; AccountUtilitiesView(account: account) }
        case "history": VStack(spacing: 0) { readOnlyHeader; tabBar; AccountHistoryView(account: account) }
        case "network": VStack(spacing: 0) { readOnlyHeader; tabBar; ScrollView { ProxySettingsPane(accountID: account.id).padding(20) } }
        default: AccountEditor(account: account, tabs: AnyView(tabBar))
        }
    }
}

struct GroupsManagerView: View {
    @EnvironmentObject var model: VaultModel
    @State private var draft: [VaultCore.Group] = []
    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 16) {
                Text("Groups").font(.ui(21, .bold))
                GroupRowsEditor(groups: $draft)
                HStack {
                    Spacer()
                    Button("Revert") { draft = model.groups }
                    Button("Save") {
                        let cleaned = GroupRowsEditor.cleaned(draft)
                        model.updateGroups(cleaned)
                        if model.groups == cleaned { draft = cleaned }
                    }
                    .keyboardShortcut(.defaultAction)
                }
                .disabled(draft == model.groups)
            }
            .padding(20)
        }
        .onAppear { draft = model.groups }
        .onChange(of: model.groups) { old, new in if draft == old { draft = new } }
    }
}

struct AccountUtilitiesView: View {
    @EnvironmentObject var model: VaultModel
    let account: Account
    @State private var review: ExpanderReview?
    /// Text, not a number binding, so a typed amount counts before Return is pressed.
    @State private var expanderAmount = "1"
    @State private var useAllExpanders = false
    private var state: BackpackUtilityState { model.backpacks[account.id] ?? BackpackUtilityState() }
    private var requirements: BackpackRequirements { model.backpackUtility.requirements(for: account) }
    private var ready: Bool { requirements.ready && model.unlocked }
    private let accent = Color.blue

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 18) {
                SteamDetailsCard(accountID: account.id)
                VStack(alignment: .leading, spacing: 12) {
                    HStack(spacing: 10) {
                        Image(systemName: "globe").font(.system(size: 19)).foregroundStyle(.blue)
                            .frame(width: 36, height: 36).background(.blue.opacity(0.1), in: RoundedRectangle(cornerRadius: 10))
                        VStack(alignment: .leading, spacing: 3) {
                            Text("Account browser").font(.ui(14, .semibold))
                            Text(model.browser.availabilityText).font(.ui(11)).foregroundStyle(.secondary)
                        }
                        Spacer(minLength: 0)
                    }
                    HStack(spacing: 10) {
                        BrowserLoginButton(account: account, prominent: true)
                        BrowserMenu(account: account).fixedSize()
                        Spacer()
                    }
                    HStack(spacing: 12) {
                        Button("Copy login") { model.copyText(account.login) }.disabled(account.login.isEmpty)
                        Button("Copy password") { model.copyText(account.password) }.disabled(account.password.isEmpty)
                        Button("Copy Guard code") { model.copy(account) }.disabled(account.guardSecrets?.sharedSecretData == nil)
                    }.buttonStyle(.link).font(.ui(11))
                }.padding(16).background(card)
                backpackCard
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
                model.backpackUtility.useExpanders(accountID: account.id, assetIDs: item.assetIDs, expectedSlots: item.slots)
            }
        }
        .onChange(of: account.id) { _, _ in expanderAmount = "1"; useAllExpanders = false }
    }

    /// The amount to use, never more than the expanders that still add capacity.
    private func expanderCount(_ snapshot: BackpackSnapshot) -> Int {
        let usable = snapshot.usableExpanders
        return useAllExpanders ? usable : min(max(1, Int(expanderAmount) ?? 1), usable)
    }

    private func stepperBinding(_ snapshot: BackpackSnapshot) -> Binding<Int> {
        Binding(get: { expanderCount(snapshot) },
                set: { expanderAmount = String(min(max(1, $0), max(1, snapshot.usableExpanders))) })
    }

    private func expanderPicker(_ snapshot: BackpackSnapshot) -> some View {
        let usable = snapshot.usableExpanders, count = expanderCount(snapshot)
        return VStack(alignment: .leading, spacing: 10) {
            HStack(spacing: 10) {
                VStack(alignment: .leading, spacing: 3) {
                    Text("+\(snapshot.slots(afterUsing: count) - snapshot.slots) slots").font(.ui(14, .semibold))
                    Text(count == 1 ? "Uses one owned expander" : "Uses \(count) owned expanders").font(.ui(10)).foregroundStyle(.secondary)
                }
                Spacer()
                Button("Review & use…") {
                    let count = expanderCount(snapshot)
                    guard count > 0 else { return }
                    review = ExpanderReview(assetIDs: Array(snapshot.expanders.prefix(count)), slots: snapshot.slots)
                }.buttonStyle(.borderedProminent).controlSize(.regular)
            }
            if usable > 1 {
                HStack(spacing: 8) {
                    Picker("Expanders to use", selection: $useAllExpanders) {
                        Text("Specific amount").tag(false)
                        Text("All \(usable)").tag(true)
                    }.pickerStyle(.segmented).labelsHidden().fixedSize()
                    if !useAllExpanders {
                        TextField("Amount", text: $expanderAmount)
                            .textFieldStyle(.roundedBorder).multilineTextAlignment(.trailing).frame(width: 46)
                            .onChange(of: expanderAmount) { _, text in
                                let digits = String(text.filter(\.isASCII).filter(\.isNumber).prefix(2))
                                if digits != text { expanderAmount = digits }
                            }
                            .onSubmit { expanderAmount = String(expanderCount(snapshot)) }
                        Stepper("Amount", value: stepperBinding(snapshot), in: 1...usable).labelsHidden()
                        Text("of \(usable)").foregroundStyle(.secondary)
                    }
                    Spacer(minLength: 0)
                }.font(.ui(11))
            }
            if snapshot.expanders.count > usable {
                Text("\(snapshot.expanders.count - usable) more would pass the 4,000-slot limit, so Vault leaves them unused.")
                    .font(.ui(10)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
            }
        }
        .padding(12).background(accent.opacity(0.08), in: RoundedRectangle(cornerRadius: 10))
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
                        expanderPicker(snapshot)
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
    let assetIDs: [String]
    let slots: Int
    var count: Int { assetIDs.count }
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
                    Text(review.count == 1 ? "Use one backpack expander?" : "Use \(review.count) backpack expanders?").font(.ui(16, .semibold))
                    Text(account.displayName).font(.ui(12)).foregroundStyle(.secondary)
                }
            }
            HStack {
                Text("\(review.slots)").font(.ui(28, .semibold))
                Image(systemName: "arrow.right").foregroundStyle(.secondary).padding(.horizontal, 12)
                Text("\(min(BackpackSnapshot.maxSlots, review.slots + 100 * review.count)) slots").font(.ui(28, .semibold)).foregroundStyle(.blue)
            }.frame(maxWidth: .infinity).padding(.vertical, 14)
                .background(.blue.opacity(0.08), in: RoundedRectangle(cornerRadius: 12))
            Text(review.count == 1
                 ? "This permanently consumes one expander from this account’s TF2 backpack. Vault will check the item and capacity again before using it."
                 : "This permanently consumes \(review.count) expanders from this account’s TF2 backpack. Vault uses them one at a time, checks the items and capacity first, waits for Steam to confirm each one, and stops at the first problem.")
                .font(.ui(12)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
            Text("SteamID \(account.steamID ?? "—") · \(review.count == 1 ? "Item" : "Items") \(review.assetIDs.joined(separator: ", "))")
                .font(.ui(10)).foregroundStyle(.tertiary).textSelection(.enabled).fixedSize(horizontal: false, vertical: true)
            HStack {
                Button("Cancel") { dismiss() }.keyboardShortcut(.cancelAction)
                Spacer()
                Button(review.count == 1 ? "Use one expander" : "Use \(review.count) expanders", action: use).buttonStyle(.borderedProminent)
            }
        }.padding(24).frame(width: 410)
    }
}
