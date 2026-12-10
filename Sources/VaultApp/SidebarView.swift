import SwiftUI
import VaultCore

/// Expanded mode's left column: All accounts, Favorites, Groups, Archive, settings and lock.
/// Reads only local counts. It never contacts Steam and shows no confirmation counts.
struct SidebarView: View {
    @EnvironmentObject var model: VaultModel

    var body: some View {
        let locked = !model.unlocked
        VStack(spacing: 0) {
            ScrollView(.vertical) {
                VStack(alignment: .leading, spacing: 1) {
                    SidebarEntry(title: "All accounts", count: model.accountCount(inGroup: nil),
                                 selected: model.listFilter == .group(nil)) {
                        SidebarSymbolTile(symbol: "square.grid.2x2", tint: .secondary, fill: Color.primary.opacity(0.08))
                    } action: { model.showList(.group(nil)) }

                    SidebarEntry(title: "Favorites", count: model.favoritesCount,
                                 selected: model.listFilter == .favorites) {
                        SidebarSymbolTile(symbol: "star.fill", tint: .yellow, fill: Color.yellow.opacity(0.16))
                    } action: { model.showList(.favorites) }

                    SidebarEntry(title: "Customer ledger", count: model.customerCount, noun: "customer",
                                 selected: model.listFilter == .customers) {
                        SidebarSymbolTile(symbol: "person.text.rectangle", tint: .teal, fill: Color.teal.opacity(0.16))
                    } action: { model.showList(.customers) }

                    Text("Groups")
                        .font(.ui(11, .medium))
                        .foregroundStyle(.secondary)
                        .padding(.horizontal, 8)
                        .padding(.top, 14)
                        .padding(.bottom, 4)
                        .accessibilityAddTraits(.isHeader)

                    ForEach(model.groups, id: \.id) { group in
                        SidebarEntry(title: group.name, count: model.accountCount(inGroup: group.id),
                                     selected: model.listFilter == .group(group.id)) {
                            GroupTile(group: group, size: 18, dimmed: locked)
                        } action: { model.showList(.group(group.id)) }
                        .contextMenu {
                            Menu("Logo") {
                                GroupLogoMenuItems(current: group.logoSVG) { model.setGroupLogo(group.id, svg: $0) }
                            }
                            Button("Edit groups…") { model.showingGroups = true }
                        }
                        .disabled(locked)
                    }

                    let loose = model.ungroupedCount
                    if loose > 0 || model.listFilter == .ungrouped {
                        SidebarEntry(title: "Ungrouped", count: loose, selected: model.listFilter == .ungrouped) {
                            GroupTile(group: nil, size: 18, dimmed: locked)
                        } action: { model.showList(.ungrouped) }
                        .contextMenu {
                            Button("Edit groups…") { model.showingGroups = true }
                        }
                        .disabled(locked)
                    }
                }
                .padding(.horizontal, 10)
                .padding(.top, 10)
                .padding(.bottom, 8)
            }
            .scrollIndicators(.never)

            VStack(alignment: .leading, spacing: 1) {
                SidebarEntry(title: "Archive", count: model.archivedCount,
                             selected: model.listFilter == .archived, quiet: true) {
                    SidebarSymbolTile(symbol: "archivebox", tint: .secondary, fill: .clear)
                } action: { model.showList(.archived) }

                SidebarEntry(title: "Recently deleted", count: model.deletedEntries.count,
                             selected: model.listFilter == .deleted, quiet: true) {
                    SidebarSymbolTile(symbol: "trash", tint: .secondary, fill: .clear)
                } action: { model.showList(.deleted) }
            }
            .padding(.horizontal, 10)
            .padding(.bottom, 6)

            Divider().opacity(0.6)

            VStack(alignment: .leading, spacing: 2) {
                if let message = model.statusMessage {
                    Text(message)
                        .font(.ui(10))
                        .foregroundStyle(.secondary)
                        .lineLimit(1)
                        .truncationMode(.tail)
                        .help(message)
                        .padding(.horizontal, 4)
                }
                HStack(spacing: 2) {
                    SettingsLink {
                        Image(systemName: "gearshape")
                            .font(.system(size: 12))
                            .frame(width: 24, height: 22)
                            .contentShape(Rectangle())
                    }
                    .buttonStyle(.borderless)
                    .foregroundStyle(.secondary)
                    .accessibilityLabel("Settings")
                    .help("Settings")

                    Spacer(minLength: 0)

                    Button {
                        model.unlocked ? model.lock() : model.unlock()
                    } label: {
                        HStack(spacing: 4) {
                            Image(systemName: model.unlocked ? "lock" : "lock.open")
                                .font(.system(size: 11))
                            Text(model.unlocked ? "Lock" : "Unlock").font(.ui(11.5))
                        }
                        .padding(.horizontal, 6)
                        .frame(height: 22)
                        .contentShape(Rectangle())
                    }
                    .buttonStyle(.borderless)
                    .foregroundStyle(.secondary)
                    .accessibilityLabel(model.unlocked ? "Lock Vault" : "Unlock Vault")
                    .help(model.unlocked ? "Lock Vault" : "Unlock Vault")
                }
            }
            .padding(.horizontal, 10)
            .padding(.vertical, 6)
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .top)
        .background(SidebarBackground())
    }

}

/// One sidebar row: tile, label and a quiet count. Dimmed, disabled and countless while locked.
fileprivate struct SidebarEntry<Tile: View>: View {
    @EnvironmentObject var model: VaultModel
    let title: String
    let count: Int
    var noun = "account"
    let selected: Bool
    var quiet = false
    @ViewBuilder let tile: () -> Tile
    let action: () -> Void
    @State private var hovering = false

    var body: some View {
        let locked = !model.unlocked
        Button(action: action) {
            HStack(spacing: 8) {
                tile()
                Text(title)
                    .font(.ui(quiet ? 12 : 13, selected ? .medium : .regular))
                    .foregroundStyle(quiet && !selected ? Color.secondary : Color.primary)
                    .lineLimit(1)
                    .minimumScaleFactor(0.85)
                    .truncationMode(.tail)
                    .layoutPriority(1)
                Spacer(minLength: 4)
                if !locked {
                    Text("\(count)")
                        .font(.ui(11, .medium))
                        .monospacedDigit()
                        .foregroundStyle(.tertiary)
                        .fixedSize()
                }
            }
            .padding(.horizontal, 8)
            .frame(height: quiet ? 26 : 28)
            .background(
                RoundedRectangle(cornerRadius: 6, style: .continuous)
                    .fill(locked ? Color.clear : selected ? Palette.selection : hovering ? Palette.hover : Color.clear)
            )
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .disabled(locked)
        .opacity(locked ? 0.45 : 1)
        .onHover { hovering = $0 }
        .accessibilityLabel(locked ? title : "\(title), \(count) \(noun)\(count == 1 ? "" : "s")")
        .accessibilityAddTraits(selected && !locked ? .isSelected : [])
    }
}

/// An SF Symbol on an 18 pt rounded tile, matching `GroupTile`'s size and corner.
fileprivate struct SidebarSymbolTile: View {
    let symbol: String
    let tint: Color
    let fill: Color
    var size: CGFloat = 18
    var body: some View {
        Image(systemName: symbol)
            .font(.system(size: size * 0.55, weight: .semibold))
            .foregroundStyle(tint)
            .frame(width: size, height: size)
            .background(RoundedRectangle(cornerRadius: size * 0.26).fill(fill))
            .accessibilityHidden(true)
    }
}

/// A shade darker than the list: window background with a light dark overlay, predictable in both modes.
fileprivate struct SidebarBackground: View {
    @Environment(\.colorScheme) private var scheme
    var body: some View {
        Color(nsColor: .windowBackgroundColor)
            .overlay(Color.black.opacity(scheme == .dark ? 0.18 : 0.04))
            .ignoresSafeArea()
    }
}
