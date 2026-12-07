import AppKit
import SwiftUI
import UniformTypeIdentifiers
import VaultCore

// MARK: - Drag to reorder

/// What is being dragged in the sidebar. The drag pasteboard holds only an empty marker that
/// other apps cannot read; which account or group is moving stays in this object.
@MainActor final class SidebarDrag: ObservableObject {
    enum Item: Equatable { case account(UUID), group(UUID) }
    /// Where the drop would land, keyed by row id: a line before or after a row, or a highlighted header.
    enum Indicator: Equatable { case before(String), after(String), into(String) }

    /// Declared in Info.plist (UTExportedTypeDeclarations).
    nonisolated static let type = UTType(exportedAs: "local.vault.sidebar-item")

    @Published var item: Item?
    @Published var indicator: Indicator?
    /// A move into a group with engine access waits for confirmation.
    @Published var pendingEngineMove: PendingMove?

    struct PendingMove: Identifiable {
        let id = UUID()
        let accountID: UUID
        let target: VaultModel.AccountDropTarget
        let accountName: String
        let groupName: String
    }

    func provider(for item: Item) -> NSItemProvider {
        self.item = item
        indicator = nil
        return Self.markerProvider()
    }

    /// An empty payload of the private type, readable only inside Vault.
    nonisolated static func markerProvider() -> NSItemProvider {
        let provider = NSItemProvider()
        provider.registerDataRepresentation(forTypeIdentifier: type.identifier, visibility: .ownProcess) { done in
            done(Data(), nil)
            return nil
        }
        return provider
    }

    func finish() {
        item = nil
        indicator = nil
    }
}

struct SidebarDropDelegate: DropDelegate {
    enum Target { case account(Account), section(VaultModel.AccountSection) }

    let target: Target
    /// Height of the row or header this delegate sits on, to tell its top half from its bottom half.
    let height: CGFloat
    let model: VaultModel
    let drag: SidebarDrag

    private enum Action {
        case account(UUID, VaultModel.AccountDropTarget)
        case group(UUID, target: UUID?, after: Bool)
    }

    private func resolve(_ info: DropInfo) -> (SidebarDrag.Indicator, Action)? {
        guard model.canReorder, let item = drag.item else { return nil }
        let after = info.location.y > height / 2
        switch (item, target) {
        case let (.account(id), .account(row)):
            guard id != row.id else { return nil }
            let key = row.id.uuidString
            return (after ? .after(key) : .before(key), .account(id, .account(row.id, after: after)))
        case let (.account(id), .section(section)):
            return (.into(section.id), .account(id, .section(section.group?.id)))
        case let (.group(id), .section(section)):
            guard section.group?.id != id else { return nil }
            // Ungrouped always stays last, so a group dropped on it goes just above it.
            guard let group = section.group else { return (.before(section.id), .group(id, target: nil, after: false)) }
            return (after ? .after(section.id) : .before(section.id), .group(id, target: group.id, after: after))
        case (.group, .account):
            return nil
        }
    }

    func validateDrop(info: DropInfo) -> Bool { info.hasItemsConforming(to: [SidebarDrag.type]) && drag.item != nil }

    func dropUpdated(info: DropInfo) -> DropProposal? {
        let resolved = resolve(info)
        if drag.indicator != resolved?.0 { drag.indicator = resolved?.0 }
        return DropProposal(operation: resolved == nil ? .forbidden : .move)
    }

    func dropExited(info: DropInfo) {
        // Clear only this row's indicator; the next row may already have set its own.
        let key = switch target { case .account(let a): a.id.uuidString; case .section(let s): s.id }
        if let current = drag.indicator, [.before(key), .after(key), .into(key)].contains(current) { drag.indicator = nil }
    }

    func performDrop(info: DropInfo) -> Bool {
        guard let (_, action) = resolve(info) else { drag.finish(); return false }
        drag.finish()
        withAnimation(.snappy(duration: 0.22)) {
            switch action {
            case let .account(id, target):
                if let pending = engineConfirmation(id, target) { drag.pendingEngineMove = pending }
                else { model.moveAccount(id, to: target) }
            case let .group(id, target, after):
                model.moveGroup(id, to: target, after: after)
            }
        }
        return true
    }

    /// Accounts in a group with engine access can be read by the engine, so gaining that access is confirmed.
    private func engineConfirmation(_ id: UUID, _ target: VaultModel.AccountDropTarget) -> SidebarDrag.PendingMove? {
        guard let account = model.accounts.first(where: { $0.id == id }),
              let destination = model.groups.first(where: { $0.id == model.destinationGroup(for: target) }),
              destination.grantsEngineAccess, model.group(for: account)?.grantsEngineAccess != true else { return nil }
        return .init(accountID: id, target: target, accountName: account.displayName, groupName: destination.name)
    }
}

/// The insertion line shown where a dragged row would land.
struct DropLine: View {
    let visible: Bool
    var body: some View {
        Capsule()
            .fill(Color.accentColor)
            .frame(height: 2)
            .padding(.horizontal, 10)
            .opacity(visible ? 1 : 0)
            .allowsHitTesting(false)
    }
}

extension View {
    /// Shows insertion lines above and below a sidebar row for the given indicator key.
    func dropLines(_ key: String, indicator: SidebarDrag.Indicator?) -> some View {
        overlay(alignment: .top) { DropLine(visible: indicator == .before(key)).offset(y: -1) }
            .overlay(alignment: .bottom) { DropLine(visible: indicator == .after(key)).offset(y: 1) }
    }
}

// MARK: - Group logos

/// A group's logo, or its color dot when it has none or the SVG does not render.
struct GroupLogoView: View {
    let group: VaultCore.Group?
    var size: CGFloat = 16
    var body: some View {
        if let svg = group?.logoSVG, let image = GroupLogoCache.image(for: svg) {
            Image(nsImage: image)
                .resizable()
                .interpolation(.high)
                .aspectRatio(contentMode: .fit)
                .frame(width: size, height: size)
        } else {
            Circle()
                .fill(group.map { Color(hex: $0.colorHex) } ?? Color(nsColor: .systemGray))
                // Keeps dark group colors (navy) visible on the dark sidebar.
                .overlay(Circle().strokeBorder(Color.primary.opacity(0.22), lineWidth: 1))
                .frame(width: 8, height: 8)
                .frame(width: size, height: size)
        }
    }
}

/// Parsed logos, so rows that redraw every second do not parse SVG each time.
@MainActor enum GroupLogoCache {
    private static var images: [String: NSImage?] = [:]

    static func image(for svg: String) -> NSImage? {
        if let cached = images[svg] { return cached }
        if images.count > 32 { images.removeAll() }
        let image = render(svg)
        images[svg] = image
        return image
    }

    static func render(_ svg: String) -> NSImage? {
        guard let image = NSImage(data: Data(svg.utf8)), image.size.width > 0, image.size.height > 0 else { return nil }
        return image
    }

    /// Asks for an .svg file. Returns its markup, or nil if cancelled or refused (with the reason in errorMessage).
    static func importSVG(model: VaultModel) -> String? {
        let panel = NSOpenPanel()
        panel.title = "Choose an SVG logo"
        panel.allowedContentTypes = [.svg]
        panel.allowsMultipleSelection = false
        panel.canChooseDirectories = false
        guard panel.runModal() == .OK, let url = panel.url else { return nil }
        do {
            let markup = try GroupLogo.markup(from: try Data(contentsOf: url))
            guard render(markup) != nil else { throw GroupLogo.ImportError.notSVG }
            return markup
        } catch {
            model.errorMessage = error.localizedDescription
            return nil
        }
    }
}

/// Menu items to pick a group's logo. `apply` receives the new SVG, or nil to go back to the color dot.
struct GroupLogoMenuItems: View {
    @EnvironmentObject var model: VaultModel
    let current: String?
    let apply: (String?) -> Void
    var body: some View {
        Button("Clover") { apply(GroupLogo.clover) }
        Button("Import SVG…") { if let svg = GroupLogoCache.importSVG(model: model) { apply(svg) } }
        if current != nil {
            Divider()
            Button("Remove logo") { apply(nil) }
        }
    }
}

// MARK: - Wiring

private struct SidebarReorderKey: EnvironmentKey { static let defaultValue = false }

extension EnvironmentValues {
    /// Set by the main window's account list. The menu bar popover leaves it off.
    var sidebarReorder: Bool {
        get { self[SidebarReorderKey.self] }
        set { self[SidebarReorderKey.self] = newValue }
    }
}

/// Makes a sidebar row draggable (when `item` is set) and a drop target, while reordering is possible.
struct SidebarReorderable: ViewModifier {
    @EnvironmentObject private var model: VaultModel
    @EnvironmentObject private var drag: SidebarDrag
    @Environment(\.sidebarReorder) private var enabled
    let item: SidebarDrag.Item?
    let target: SidebarDropDelegate.Target
    let key: String
    let height: CGFloat

    func body(content: Content) -> some View {
        if enabled && model.canReorder {
            let delegate = SidebarDropDelegate(target: target, height: height, model: model, drag: drag)
            if let item {
                content
                    .dropLines(key, indicator: drag.indicator)
                    .onDrag { drag.provider(for: item) }
                    .onDrop(of: [SidebarDrag.type], delegate: delegate)
            } else {
                content
                    .dropLines(key, indicator: drag.indicator)
                    .onDrop(of: [SidebarDrag.type], delegate: delegate)
            }
        } else {
            content
        }
    }
}

/// Reorders the Groups editor's draft live as a row is dragged over the others.
struct GroupDraftDropDelegate: DropDelegate {
    let id: UUID
    @Binding var groups: [VaultCore.Group]
    @Binding var dragging: UUID?

    func validateDrop(info: DropInfo) -> Bool { dragging != nil && info.hasItemsConforming(to: [SidebarDrag.type]) }

    func dropEntered(info: DropInfo) {
        guard let dragging, dragging != id,
              let from = groups.firstIndex(where: { $0.id == dragging }),
              let to = groups.firstIndex(where: { $0.id == id }) else { return }
        withAnimation(.snappy(duration: 0.18)) {
            groups.move(fromOffsets: IndexSet(integer: from), toOffset: to > from ? to + 1 : to)
        }
    }

    func dropUpdated(info: DropInfo) -> DropProposal? { DropProposal(operation: .move) }

    func performDrop(info: DropInfo) -> Bool {
        dragging = nil
        return true
    }
}
