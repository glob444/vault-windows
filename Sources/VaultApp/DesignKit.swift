import SwiftUI
import VaultCore

// MARK: - Redesign building blocks (1Password-style dark UI)
//
// Shared by the sidebar, the account list, the compact group chips and the details pane.
// Privacy rule for everything Confirmations-related here: these views only READ
// `model.pendingCount(for:)` (data already fetched when the user opened that account's
// Confirmations window) and only OPEN the existing window. They never call
// `refreshConfirmations` or contact Steam themselves.

enum Palette {
    /// Pending-confirmation tint only. Softened macOS orange (#FF9F0A).
    static let amber = Color(red: 1.0, green: 0.62, blue: 0.04)
    /// Soft rounded highlight for selected sidebar entries, rows and chips.
    static let selection = Color.primary.opacity(0.10)
    static let hover = Color.primary.opacity(0.05)
    /// Card fill on the details pane (label-above-value groups).
    static let card = Color.primary.opacity(0.06)
    static let hairline = Color.primary.opacity(0.08)
}

/// A group's logo on a rounded tile. Groups without an SVG logo get their color with the first letter.
/// Nil is Ungrouped (grey).
struct GroupTile: View {
    let group: VaultCore.Group?
    var size: CGFloat = 18
    var dimmed = false
    var body: some View {
        let radius = size * 0.26
        SwiftUI.Group {
            if let svg = group?.logoSVG, let image = GroupLogoCache.image(for: svg) {
                Image(nsImage: image)
                    .resizable()
                    .interpolation(.high)
                    .aspectRatio(contentMode: .fit)
                    .padding(size * 0.12)
                    .frame(width: size, height: size)
                    .background(RoundedRectangle(cornerRadius: radius).fill(Color.primary.opacity(0.07)))
            } else {
                Text(group.map { String($0.name.prefix(1)).uppercased() } ?? "–")
                    .font(.ui(size * 0.5, .bold))
                    .foregroundStyle(.white)
                    .frame(width: size, height: size)
                    .background(RoundedRectangle(cornerRadius: radius)
                        .fill(group.map { Color(hex: $0.colorHex) } ?? Color(nsColor: .systemGray)))
            }
        }
        .saturation(dimmed ? 0 : 1)
        .opacity(dimmed ? 0.55 : 1)
        .accessibilityHidden(true)
    }
}

/// An account's tile: its group's SVG logo when the group has one, otherwise the
/// initials on the group color (same as the old `Avatar`). Archived accounts are grey.
struct AccountLogoTile: View {
    @EnvironmentObject var model: VaultModel
    let account: Account
    var size: CGFloat = 28
    var body: some View {
        let group = model.group(for: account)
        if let svg = group?.logoSVG, GroupLogoCache.image(for: svg) != nil {
            GroupTile(group: group, size: size, dimmed: account.archived)
        } else {
            Avatar(account: account, size: size)
        }
    }
}

/// Small amber count capsule. `PendingBadge` (red) stays as it is for the Confirmations window.
struct AmberBadge: View {
    let count: Int
    var body: some View {
        Text("\(count)")
            .font(.ui(10, .semibold))
            .foregroundStyle(Palette.amber)
            .padding(.horizontal, 5)
            .frame(minWidth: 16, minHeight: 16)
            .background(Capsule().fill(Palette.amber.opacity(0.18)))
    }
}

/// One-click Confirmations on an account row. With a known pending count it is an amber
/// "shield 2" pill; otherwise a faint shield that shows only while the row is hovered.
/// Opens the existing Confirmations window for this one account. Nothing else.
struct ConfirmationsPill: View {
    @EnvironmentObject var model: VaultModel
    @Environment(\.openWindow) private var openWindow
    let account: Account
    /// True while the row is hovered or selected: shows the shield even with no count.
    var revealed: Bool
    @State private var pointerOver = false
    var body: some View {
        let count = model.pendingCount(for: account)
        if !account.archived, count > 0 || revealed {
            // Small amber count at rest; a big, easy click target while the row is hovered.
            let big = revealed
            let tint = count > 0 ? Palette.amber : (pointerOver ? Color.primary : Color.secondary)
            let fill = count > 0 ? Palette.amber.opacity(pointerOver ? 0.30 : 0.16)
                                 : Color.primary.opacity(pointerOver ? 0.16 : 0.08)
            Button {
                model.openConfirmations(account.id, using: openWindow)
            } label: {
                HStack(spacing: big ? 5 : 3) {
                    Image(systemName: "checkmark.shield")
                        .font(.system(size: big ? 15 : 10, weight: .semibold))
                    if count > 0 { Text("\(count)").font(.ui(big ? 13 : 10, .semibold)) }
                }
                .foregroundStyle(tint)
                .padding(.horizontal, big ? 9 : (count > 0 ? 6 : 4))
                .frame(minWidth: big ? 36 : nil)
                .frame(height: big ? 32 : 18)
                .background(RoundedRectangle(cornerRadius: 9).fill(fill))
                .contentShape(Rectangle())
            }
            .onHover { pointerOver = $0 }
            .buttonStyle(.plain)
            .disabled(!model.unlocked)
            .help("Open confirmations for \(account.displayName)")
            .accessibilityLabel(count > 0 ? "Confirmations, \(count) pending" : "Confirmations")
        }
    }
}

/// The details toolbar's Confirmations button: shield, the word, and an amber count when one is known.
struct ConfirmationsButton: View {
    @EnvironmentObject var model: VaultModel
    @Environment(\.openWindow) private var openWindow
    let account: Account
    var body: some View {
        let count = model.pendingCount(for: account)
        Button {
            model.openConfirmations(account.id, using: openWindow)
        } label: {
            HStack(spacing: 5) {
                Image(systemName: "checkmark.shield").font(.system(size: 11, weight: .semibold))
                Text("Confirmations").font(.ui(12, .medium))
                if count > 0 { AmberBadge(count: count) }
            }
            .padding(.horizontal, 9)
            .frame(height: 24)
            .background(RoundedRectangle(cornerRadius: 6).fill(Color.primary.opacity(0.08)))
            .contentShape(RoundedRectangle(cornerRadius: 6))
        }
        .buttonStyle(.plain)
        .disabled(!model.unlocked || account.archived)
        .help("Open confirmations for \(account.displayName) in its own window")
    }
}

/// Favorite star toggle. Yellow when starred.
struct FavoriteButton: View {
    @EnvironmentObject var model: VaultModel
    let account: Account
    var size: CGFloat = 13
    var body: some View {
        Button {
            model.toggleFavorite(account.id)
        } label: {
            Image(systemName: account.isFavorite ? "star.fill" : "star")
                .font(.system(size: size, weight: .medium))
                .foregroundStyle(account.isFavorite ? Color.yellow : Color.secondary)
                .frame(width: size + 11, height: size + 11)
                .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .disabled(!model.unlocked || account.archived)
        .help(account.isFavorite ? "Remove from Favorites" : "Add to Favorites")
        .accessibilityLabel(account.isFavorite ? "Remove from Favorites" : "Add to Favorites")
    }
}
