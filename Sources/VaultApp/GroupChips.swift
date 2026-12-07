import SwiftUI
import VaultCore

/// Compact window and popover: the sidebar's lists as one horizontal row of chips
/// (All, Favorites, each group, then Ungrouped). The last chip is simply cut off at the edge.
struct GroupChips: View {
    @EnvironmentObject var model: VaultModel

    var body: some View {
        let filter = model.listFilter
        ScrollView(.horizontal, showsIndicators: false) {
            HStack(spacing: 4) {
                GroupChip(selected: filter == .group(nil), label: "All accounts") {
                    model.showList(.group(nil))
                } content: {
                    Text("All")
                }
                if model.favoritesCount > 0 || filter == .favorites {
                    GroupChip(selected: filter == .favorites, label: "Favorites") {
                        model.showList(.favorites)
                    } content: {
                        Image(systemName: "star.fill")
                            .font(.system(size: 10))
                            .foregroundStyle(Color.yellow)
                    }
                }
                ForEach(model.groups) { group in
                    GroupChip(selected: filter == .group(group.id), label: group.name) {
                        model.showList(.group(group.id))
                    } content: {
                        HStack(spacing: 5) {
                            GroupTile(group: group, size: 14)
                            Text(group.name).lineLimit(1)
                        }
                    }
                }
                if model.ungroupedCount > 0 || filter == .ungrouped {
                    GroupChip(selected: filter == .ungrouped, label: "Ungrouped") {
                        model.showList(.ungrouped)
                    } content: {
                        Text("Ungrouped")
                    }
                }
            }
            .padding(.horizontal, 12)
            .padding(.vertical, 5)
        }
        .frame(height: 34)
        .padding(.bottom, 2)
    }
}

private struct GroupChip<Content: View>: View {
    let selected: Bool
    let label: String
    let action: () -> Void
    @ViewBuilder let content: () -> Content
    @State private var hovering = false

    var body: some View {
        Button(action: action) {
            content()
                .font(.ui(11.5, selected ? .semibold : .medium))
                .foregroundStyle(selected ? .primary : .secondary)
                .padding(.horizontal, 9)
                .frame(minWidth: 28, minHeight: 24)
                .background(RoundedRectangle(cornerRadius: 7, style: .continuous)
                    .fill(selected ? Palette.selection : hovering ? Palette.hover : Color.clear))
                .contentShape(RoundedRectangle(cornerRadius: 7, style: .continuous))
        }
        .buttonStyle(.plain)
        .onHover { hovering = $0 }
        .help(label)
        .accessibilityLabel(label)
        .accessibilityAddTraits(selected ? .isSelected : [])
    }
}
