import SwiftUI
import VaultCore

// MARK: - Details pane header, tabs and quiet controls (1Password-style)

/// The account header shown above the tabs on every details tab: logo tile, name, a grey
/// "Group · <calendar> created date" line and a small toolbar (Confirmations, star, "…" menu).
/// The name slot is editable on the Account information tab (AccountEditor owns that edit)
/// and plain text elsewhere, with the same font and height so switching tabs doesn't shift.
/// Privacy: the toolbar only opens the existing Confirmations window; nothing here checks Steam.
struct DetailsHeader<Name: View>: View {
    @EnvironmentObject var model: VaultModel
    let account: Account
    /// The group picker in the "…" menu writes through this.
    var groupID: Binding<UUID?>?
    /// False for archived accounts: no Confirmations, star or "…" menu.
    var showsToolbar = true
    @ViewBuilder var name: () -> Name

    var body: some View {
        // Stars only change through model.toggleFavorite, so read them from the live account.
        let live = model.accounts.first { $0.id == account.id } ?? account
        HStack(alignment: .center, spacing: 12) {
            AccountLogoTile(account: account, size: 44)
            VStack(alignment: .leading, spacing: 2) {
                name()
                    .font(.ui(21, .semibold))
                    .lineLimit(1)
                    .frame(height: 27, alignment: .leading)
                // The group name truncates first so the date always shows whole.
                HStack(spacing: 4) {
                    Text("\(groupName) ·").lineLimit(1)
                    Image(systemName: "calendar").font(.system(size: 10))
                    Text(account.createdAt.formatted(date: .abbreviated, time: .omitted)).fixedSize()
                }
                .font(.ui(12)).foregroundStyle(.secondary)
                .help("Created \(account.createdAt.formatted(date: .complete, time: .standard))")
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            if showsToolbar {
                HStack(spacing: 6) {
                    ConfirmationsButton(account: live)
                    FavoriteButton(account: live)
                    moreMenu
                }
                .fixedSize()
            } else if account.archived {
                Label("Archived", systemImage: "archivebox")
                    .font(.ui(11, .medium)).foregroundStyle(.secondary)
                    .padding(.horizontal, 8).frame(height: 22)
                    .background(Capsule().fill(Palette.card))
                    .fixedSize()
            }
        }
        .padding(.horizontal, 20).padding(.top, 18).padding(.bottom, 10)
    }

    private var groupName: String {
        model.groups.first { $0.id == account.groupID }?.name ?? "Ungrouped"
    }

    private var moreMenu: some View {
        Menu {
            if let groupID {
                Picker("Move to group", selection: groupID) {
                    Text("Ungrouped").tag(UUID?.none)
                    ForEach(model.groups) { g in Text(g.name).tag(Optional(g.id)) }
                }
                .pickerStyle(.menu)
            }
            Menu("Cargo") {
                CargoAccountActions(service: model.cargo, ids: [account.id])
            }
            Divider()
            Button("Open folder") { model.openFolder(for: account) }
                .help("Open this account's folder in Finder. Anything you put there is imported into Vault automatically.")
        } label: {
            Image(systemName: "ellipsis.circle")
                .font(.system(size: 14, weight: .regular))
                .foregroundStyle(.secondary)
        }
        .menuStyle(.borderlessButton)
        .menuIndicator(.hidden)
        .frame(width: 26, height: 24)
        .disabled(!model.unlocked)
        .help("More: move to group, Cargo access, open folder")
    }
}

/// Small left-aligned pill tabs under the header. Selected = soft rounded fill.
struct DetailsTabBar: View {
    @Binding var selection: String
    let tabs: [(tag: String, title: String)]

    var body: some View {
        HStack(spacing: 2) {
            ForEach(tabs, id: \.tag) { tab in
                let selected = selection == tab.tag
                Button { selection = tab.tag } label: {
                    Text(tab.title)
                        .font(.ui(11.5, selected ? .semibold : .regular))
                        .foregroundStyle(selected ? Color.primary : Color.secondary)
                        .lineLimit(1)
                        .padding(.horizontal, 8).frame(height: 24)
                        .background(RoundedRectangle(cornerRadius: 6).fill(selected ? Palette.selection : Color.clear))
                        .contentShape(RoundedRectangle(cornerRadius: 6))
                }
                .buttonStyle(.plain)
                .accessibilityAddTraits(selected ? .isSelected : [])
            }
            Spacer(minLength: 0)
        }
        .padding(.horizontal, 12).padding(.bottom, 8)
        .overlay(alignment: .bottom) { Rectangle().fill(Palette.hairline).frame(height: 1) }
    }
}

/// Rounded, compact button. `prominent` is the single blue accent; otherwise a faint fill.
struct QuietButtonStyle: ButtonStyle {
    var prominent = false
    @Environment(\.isEnabled) private var isEnabled

    func makeBody(configuration: Configuration) -> some View {
        configuration.label
            .font(.ui(12, .medium))
            .foregroundStyle(prominent ? Color.white : Color.primary)
            .padding(.horizontal, 12).frame(height: 28)
            .background(
                RoundedRectangle(cornerRadius: 7)
                    .fill(prominent ? Color.accentColor : Color.primary.opacity(0.08))
                    .opacity(configuration.isPressed ? 0.75 : 1)
            )
            .contentShape(RoundedRectangle(cornerRadius: 7))
            .opacity(isEnabled ? 1 : 0.45)
    }
}
