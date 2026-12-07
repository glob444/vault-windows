import SwiftUI
import VaultCore

// MARK: - Shared pieces

struct CountdownRing: View {
    let seconds: Int
    var size: CGFloat = Metrics.ring
    var body: some View {
        let fraction = Double(seconds) / Double(SteamGuard.period)
        ZStack {
            Circle().stroke(Color.secondary.opacity(0.25), lineWidth: 3)
            Circle().trim(from: 0, to: fraction)
                .stroke(seconds < 5 ? Color.orange : Color.accentColor, style: StrokeStyle(lineWidth: 3, lineCap: .round))
                .rotationEffect(.degrees(-90))
                .animation(.linear(duration: 1), value: seconds)
        }
        .frame(width: size, height: size)
    }
}

struct Avatar: View {
    @EnvironmentObject var model: VaultModel
    let account: Account
    var size: CGFloat = Metrics.avatar
    var body: some View {
        let color = model.group(for: account).map { Color(hex: $0.colorHex) } ?? Color(nsColor: .systemGray).opacity(0.7)
        Text(account.initials)
            .font(.ui(size * 0.36, .bold))
            .foregroundStyle(.white)
            .frame(width: size, height: size)
            .background(RoundedRectangle(cornerRadius: size * 0.23).fill(account.archived ? Color(nsColor: .systemGray).opacity(0.4) : color))
    }
}

struct AccountRow: View {
    @EnvironmentObject var model: VaultModel
    @Environment(\.openWindow) private var openWindow
    let account: Account
    @State private var hovering = false
    var body: some View {
        let copied = model.copiedID == account.id
        let selected = model.selectedID == account.id || model.cargoSelection.contains(account.id)
        HStack(spacing: 10) {
            AccountLogoTile(account: account, size: 28)
            VStack(alignment: .leading, spacing: 2) {
                HStack(spacing: 4) {
                    Text(account.displayName).font(.ui(13, .semibold)).lineLimit(1)
                        .foregroundStyle(account.archived ? .secondary : .primary)
                    if account.isFavorite {
                        Image(systemName: "star.fill")
                            .font(.system(size: 9))
                            .foregroundStyle(Color.yellow)
                            .accessibilityLabel("Favorite")
                    }
                    if !account.archived, let start = model.tradeHoldStarts[account.id] {
                        TradeHoldBadge(clock: model.guardClock, start: start)
                    }
                }
                Text(account.login).font(.ui(11)).foregroundStyle(.secondary).lineLimit(1)
            }
            Spacer(minLength: 4)
            // Only reads an already-known count and opens this account's window on click.
            ConfirmationsPill(account: account, revealed: hovering)
                .fixedSize()
            if account.archived {
                Image(systemName: "archivebox").font(.ui(13)).foregroundStyle(.tertiary).help("Archived")
            } else {
                // Fixed size: when the hover pill appears, the name truncates instead of the code wrapping.
                AccountRowGuard(clock: model.guardClock, account: account,
                                copied: copied, hideCode: model.preferences.hideListCodes)
                    .fixedSize()
                    .contentShape(Rectangle())
                    // Clicking the code itself always copies it, whatever the row-click setting is.
                    .onTapGesture { handleTap(copyCode: true) }
                    .help("Click to copy the code")
            }
        }
        .padding(.horizontal, 8)
        .frame(height: Metrics.rowHeight - 4)
        .background(RowHighlight(fill: copied ? Color.green.opacity(0.16)
                                 : selected ? Palette.selection
                                 : hovering ? Palette.hover : Color.clear))
        .padding(.horizontal, 6).padding(.vertical, 2)
        .contentShape(Rectangle())
        .onHover { hovering = $0 }
        .modifier(SidebarReorderable(item: .account(account.id), target: .account(account), key: account.id.uuidString, height: Metrics.rowHeight))
        .onTapGesture { handleTap(copyCode: model.preferences.copyCodeOnClick) }
        .contextMenu {
            if account.archived {
                Button("Restore") { model.setArchived(account.id, false) }
            } else {
                liveAccountMenu
            }
        }
    }

    private func handleTap(copyCode: Bool) {
        if account.archived { model.cargoSelection = []; model.selectedID = account.id; return }
        if NSApp.currentEvent?.modifierFlags.contains(.command) == true {
            if model.cargoSelection.isEmpty, let selected = model.selectedID { model.cargoSelection.insert(selected) }
            if model.cargoSelection.contains(account.id) { model.cargoSelection.remove(account.id) }
            else { model.cargoSelection.insert(account.id) }
            return
        }
        model.cargoSelection = []
        if copyCode { model.copy(account) }
        else { model.selectedID = account.id }
    }

    @ViewBuilder private var liveAccountMenu: some View {
        CargoAccountActions(service: model.cargo, ids: model.cargoSelection.contains(account.id) ? Array(model.cargoSelection) : [account.id])
        Divider()
        BrowserLoginButton(account: account)
        BrowserMenu(account: account)
        Divider()
        Button("Open confirmations") { model.openConfirmations(account.id, using: openWindow) }
        Divider()
        Button("Copy code") { model.copy(account) }.disabled(!account.hasGuard)
        if account.hasGuard, model.tradeHoldStarts[account.id].flatMap({ TradeHold.remaining(from: $0, now: Date()) }) == nil {
            Button("Start \(TradeHold.days)-day trade hold") { model.startTradeHold(for: account.id) }
        }
        Button("Copy login") { model.copyText(account.login) }
        Button("Copy password") { model.copyText(account.password) }.disabled(account.password.isEmpty)
        Divider()
        Button("Open folder") { model.openFolder(for: account) }
        Divider()
        Button("Archive") { model.setArchived(account.id, true) }
    }
}

struct LockedView: View {
    @EnvironmentObject var model: VaultModel
    var body: some View {
        VStack(spacing: 12) {
            Image(systemName: "lock").font(.system(size: 28, weight: .light)).foregroundStyle(.tertiary)
            Text("Vault is locked").font(.ui(13, .medium)).foregroundStyle(.secondary)
            Button("Unlock") { model.unlock() }.keyboardShortcut(.defaultAction)
            if model.recoveryAvailable {
                Button("Recover or reset…") { model.beginRecovery() }.buttonStyle(.link)
            }
            if let e = model.errorMessage {
                Text(e).font(.ui(11)).foregroundStyle(.red).multilineTextAlignment(.center)
            }
        }
        .padding(20)
        .frame(maxWidth: .infinity, maxHeight: .infinity)
    }
}

struct EmptyState: View {
    @EnvironmentObject var model: VaultModel
    @Binding var showAdd: Bool
    var body: some View {
        VStack(spacing: 10) {
            Image(systemName: model.accounts.isEmpty ? "tray" : "magnifyingglass")
                .font(.system(size: 24, weight: .light)).foregroundStyle(.tertiary)
            Text(model.accounts.isEmpty ? "No accounts yet" : "Nothing matches")
                .font(.ui(13, .medium)).foregroundStyle(.secondary)
            if model.accounts.isEmpty {
                if model.sdaStoreDetected { Button("Import from SDA…") { model.importFromSDA() } }
                Button("Import files…") { model.importFiles() }
                Button("Add account…") { showAdd = true }
                CreateSteamAccountButton()
            }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
    }
}

/// Rounded, inset highlight shared by sidebar rows and section headers.
struct RowHighlight: View {
    let fill: Color
    var radius: CGFloat = 8
    var body: some View { RoundedRectangle(cornerRadius: radius, style: .continuous).fill(fill) }
}

struct AccountList: View {
    @EnvironmentObject var model: VaultModel
    @Binding var showAdd: Bool
    /// The menu bar popover sits on a translucent background, where a pinned header would show as a slab.
    var pinsSectionHeaders = true
    /// Drag to reorder accounts and groups. The menu bar popover turns it off.
    var allowsReorder = true
    /// The menu bar popover has no sidebar, so it gets the compact header (chips, Archived menu)
    /// whatever the main window's mode is.
    var inPopover = false
    @StateObject private var drag = SidebarDrag()

    /// No sidebar next to the list: compact main window or the popover.
    private var compact: Bool { inPopover || !model.showDetails }

    var body: some View {
        VStack(spacing: 0) {
            HStack(spacing: 4) {
                searchField
                if model.showsSectionHeaders && !model.deletedFilter {
                    let folded = model.allSectionsCollapsed
                    Button {
                        withAnimation(.snappy(duration: 0.22)) { model.setAllSectionsCollapsed(!folded) }
                    } label: {
                        Image(systemName: folded ? "rectangle.expand.vertical" : "rectangle.compress.vertical")
                            .foregroundStyle(.secondary)
                    }
                    .buttonStyle(.borderless)
                    .disabled(model.isSearching)
                    .accessibilityLabel(folded ? "Expand all groups" : "Collapse all groups")
                    .help(folded ? "Expand all groups" : "Collapse all groups")
                }
                if !model.deletedFilter {
                    Menu {
                        Picker("Sort by", selection: $model.preferences.accountSort) {
                            ForEach(VaultPreferences.AccountSort.allCases, id: \.self) { sort in
                                Text(sort.label).tag(sort)
                            }
                        }
                        .pickerStyle(.inline)
                    } label: {
                        Image(systemName: "arrow.up.arrow.down")
                            .foregroundStyle(.secondary)
                    }
                    .menuStyle(.borderlessButton)
                    .menuIndicator(.hidden)
                    .fixedSize()
                    .accessibilityLabel("Sort accounts")
                    .help("Sort: \(model.preferences.accountSort.label)")
                }
                // Archived and Deleted are monthly chores, so they sit behind one small button.
                // With the sidebar showing, they live there instead.
                if compact {
                    Menu {
                        Button("Archived (\(model.archivedCount))") { model.showList(.archived) }
                        Button("Deleted (\(model.deletedEntries.count))") { model.showList(.deleted) }
                    } label: {
                        Image(systemName: model.archivedFilter || model.deletedFilter ? "archivebox.fill" : "archivebox")
                            .foregroundStyle(.secondary)
                    }
                    .menuStyle(.borderlessButton)
                    .menuIndicator(.hidden)
                    .fixedSize()
                    .accessibilityLabel("Archived and deleted")
                    .help("Archived and deleted")
                }
            }
            .padding(.horizontal, 12).padding(.top, 10).padding(.bottom, 6)
            if model.archivedFilter || model.deletedFilter {
                HStack {
                    Button { model.showList(.group(nil)) } label: { Label("All accounts", systemImage: "chevron.left") }
                        .buttonStyle(.link).font(.ui(12))
                    Spacer()
                    Text(model.deletedFilter ? "Deleted" : "Archived").font(.ui(12, .semibold)).foregroundStyle(.secondary)
                }
                .padding(.horizontal, 12).padding(.bottom, 6)
            } else if compact {
                GroupChips()
            } else {
                listTitle
            }
            if model.deletedFilter {
                if model.filteredDeletedEntries.isEmpty {
                    Text("No deleted accounts").font(.ui(13)).foregroundStyle(.secondary)
                        .frame(maxWidth: .infinity, maxHeight: .infinity)
                } else {
                    ScrollView {
                        LazyVStack(spacing: 0) {
                            ForEach(model.filteredDeletedEntries) { DeletedAccountRow(entry: $0) }
                        }
                        .padding(.vertical, 2)
                    }
                    .scrollIndicators(.never)
                }
            } else {
                accounts
                    .environmentObject(drag)
                    .environment(\.sidebarReorder, allowsReorder)
            }
        }
        .alert("Move to a group with engine access?",
               isPresented: Binding(get: { drag.pendingEngineMove != nil }, set: { if !$0 { drag.pendingEngineMove = nil } }),
               presenting: drag.pendingEngineMove) { move in
            Button("Move") { withAnimation(.snappy(duration: 0.22)) { model.moveAccount(move.accountID, to: move.target) } }
            Button("Cancel", role: .cancel) {}
        } message: { move in
            Text("\(move.accountName) will join \(move.groupName). The Manager can use accounts in this group.")
        }
    }

    private var searchField: some View {
        HStack(spacing: 5) {
            Image(systemName: "magnifyingglass")
                .font(.system(size: 11, weight: .medium))
                .foregroundStyle(.tertiary)
            TextField("Search", text: $model.searchText)
                .textFieldStyle(.plain)
                .font(.ui(12))
                .foregroundStyle(.primary)
            if model.isSearching {
                Button { model.searchText = "" } label: {
                    Image(systemName: "xmark.circle.fill").font(.system(size: 11))
                }
                .buttonStyle(.plain)
                .foregroundStyle(.tertiary)
                .accessibilityLabel("Clear search")
                .help("Clear search")
            }
        }
        .padding(.horizontal, 8)
        .frame(height: 26)
        .background(RoundedRectangle(cornerRadius: 7, style: .continuous).fill(Palette.card))
        .padding(.trailing, 2)
    }

    /// Expanded mode: which list the sidebar picked, e.g. "Clover 12".
    private var listTitle: some View {
        let filter = model.listFilter
        var group: VaultCore.Group?
        var name = "All accounts"
        if case .group(let id?) = filter, let match = model.groups.first(where: { $0.id == id }) {
            group = match; name = match.name
        } else if filter == .favorites {
            name = "Favorites"
        } else if filter == .ungrouped {
            name = "Ungrouped"
        }
        let count = model.filteredAccounts.count
        return HStack(spacing: 7) {
            if let group {
                GroupTile(group: group, size: 16)
            } else if filter == .ungrouped {
                GroupTile(group: nil, size: 16)
            } else if filter == .favorites {
                Image(systemName: "star.fill").font(.system(size: 11)).foregroundStyle(Color.yellow)
                    .frame(width: 16, height: 16)
            } else {
                Image(systemName: "square.stack.fill").font(.system(size: 11)).foregroundStyle(.secondary)
                    .frame(width: 16, height: 16)
            }
            Text(name).font(.ui(13, .semibold)).lineLimit(1).truncationMode(.tail)
            Text("\(count)").font(.ui(12)).monospacedDigit().foregroundStyle(.tertiary)
            Spacer(minLength: 0)
        }
        .padding(.horizontal, 16)
        .frame(height: 22)
        .padding(.bottom, 4)
        .accessibilityElement(children: .combine)
        .accessibilityLabel("\(name), \(count) account\(count == 1 ? "" : "s")")
    }

    @ViewBuilder private var accounts: some View {
        let sections = model.accountSections
        if model.filteredAccounts.isEmpty {
            EmptyState(showAdd: $showAdd)
        } else if sections.contains(where: { $0.group != nil }) {
            ScrollView {
                LazyVStack(spacing: 0, pinnedViews: pinsSectionHeaders ? [.sectionHeaders] : []) {
                    ForEach(sections) { section in
                        let collapsed = model.isCollapsed(section)
                        Section {
                            if !collapsed {
                                ForEach(section.accounts) { AccountRow(account: $0) }
                            }
                        } header: {
                            AccountSectionHeader(section: section, collapsed: collapsed, pinned: pinsSectionHeaders)
                        } footer: {
                            Color.clear.frame(height: 6)
                        }
                    }
                }
            }
            // No scroll bar: when it appears (e.g. after unfolding a group) it narrows the
            // rows for a moment and the codes jump. Trackpad and wheel scrolling still work.
            .scrollIndicators(.never)
        } else {
            ScrollView {
                LazyVStack(spacing: 0) {
                    ForEach(model.filteredAccounts) { AccountRow(account: $0) }
                }
                .padding(.vertical, 2)
            }
            .scrollIndicators(.never)
        }
    }
}

/// A group's sticky title in the sidebar. Click folds it; Option-click folds every group.
struct AccountSectionHeader: View {
    @EnvironmentObject var model: VaultModel
    let section: VaultModel.AccountSection
    let collapsed: Bool
    let pinned: Bool
    @State private var hovering = false
    @EnvironmentObject private var drag: SidebarDrag
    var body: some View {
        let pending = collapsed ? section.accounts.reduce(0) { $0 + model.pendingCount(for: $1) } : 0
        let dropInto = drag.indicator == .into(section.id)
        // A plain view rather than a Button, so the header can also be dragged.
        HStack(spacing: 7) {
            Image(systemName: "chevron.right")
                .font(.system(size: 9, weight: .bold))
                .foregroundStyle(.tertiary)
                .rotationEffect(.degrees(collapsed ? 0 : 90))
                .frame(width: 10)
                .opacity(model.isSearching ? 0 : 1)
            GroupTile(group: section.group, size: 16)
            Text(section.title)
                .font(.ui(11.5, .semibold))
                .foregroundStyle(.secondary)
                .lineLimit(1).truncationMode(.tail)
            Spacer(minLength: 6)
            if pending > 0 { AmberBadge(count: pending).transition(.scale.combined(with: .opacity)) }
            Text("\(section.accounts.count)")
                .font(.ui(11, .medium)).monospacedDigit()
                .foregroundStyle(.tertiary)
        }
        .padding(.horizontal, 8)
        .frame(height: 26)
        .background(RowHighlight(fill: dropInto ? Color.accentColor.opacity(0.2)
                                 : hovering && !model.isSearching ? Palette.hover : .clear, radius: 6))
        .padding(.horizontal, 6).padding(.vertical, 2)
        .contentShape(Rectangle())
        .onHover { hovering = $0 }
        .onTapGesture {
            let everyGroup = NSApp.currentEvent?.modifierFlags.contains(.option) == true
            withAnimation(.snappy(duration: 0.22)) {
                if everyGroup { model.setAllSectionsCollapsed(!collapsed) } else { model.toggleSection(section.id) }
            }
        }
        .accessibilityAddTraits(.isButton)
        .accessibilityAction { model.toggleSection(section.id) }
        .background(pinned ? Color(nsColor: .windowBackgroundColor) : Color.clear)
        .modifier(SidebarReorderable(item: section.group.map { .group($0.id) }, target: .section(section), key: section.id, height: 30))
        .contextMenu {
            Button("Collapse all") { withAnimation(.snappy(duration: 0.22)) { model.setAllSectionsCollapsed(true) } }
                .disabled(model.isSearching || model.allSectionsCollapsed)
            Button("Expand all") { withAnimation(.snappy(duration: 0.22)) { model.setAllSectionsCollapsed(false) } }
                .disabled(model.isSearching || model.preferences.collapsedSections.isEmpty)
            Divider()
            if let group = section.group {
                Menu("Logo") {
                    GroupLogoMenuItems(current: group.logoSVG) { model.setGroupLogo(group.id, svg: $0) }
                }
            }
            Button("Edit groups…") { model.showingGroups = true }
        }
        .accessibilityLabel("\(section.title), \(section.accounts.count) account\(section.accounts.count == 1 ? "" : "s")")
        .accessibilityValue(collapsed ? "Collapsed" : "Expanded")
        .accessibilityAddTraits(.isHeader)
    }
}

/// Compact window and popover only; expanded mode keeps these in the sidebar.
struct FooterBar: View {
    @EnvironmentObject var model: VaultModel
    var showOpen = false
    @Environment(\.openWindow) private var openWindow
    var body: some View {
        HStack(spacing: 2) {
            confirmationsButton
                .layoutPriority(1)
            if showOpen {
                Button("Open Vault") {
                    openWindow(id: "main")
                    NSApp.activate(ignoringOtherApps: true)
                }
                .fixedSize()
            }
            Spacer(minLength: 4)
            if !showOpen, let s = model.statusMessage {
                Text(s).font(.ui(10)).foregroundStyle(.secondary).lineLimit(1).truncationMode(.tail)
                Spacer(minLength: 4)
            }
            HStack(spacing: 0) {
                // The toolbar toggle can land in the overflow menu when the title is long,
                // so the compact window always keeps a visible way back to the sidebar.
                if !showOpen {
                    Button { model.toggleDetails() } label: {
                        Image(systemName: "sidebar.left").font(.system(size: 13))
                    }
                    .accessibilityLabel("Expanded view")
                    .help("Show sidebar and details (⌥⌘D)")
                }

                SettingsLink {
                    Image(systemName: "gearshape").font(.system(size: 13))
                }
                .accessibilityLabel("Settings")
                .help("Settings")

                Button {
                    model.unlocked ? model.lock() : model.unlock()
                } label: {
                    Image(systemName: model.unlocked ? "lock" : "lock.open").font(.system(size: 13))
                }
                .accessibilityLabel(model.unlocked ? "Lock Vault" : "Unlock Vault")
                .help(model.unlocked ? "Lock Vault" : "Unlock Vault")

                if showOpen {
                    Button("Quit") { NSApp.terminate(nil) }
                    .accessibilityLabel("Quit Vault")
                    .keyboardShortcut("q", modifiers: .command)
                    .help("Quit Vault")
                }
            }
            .fixedSize()
        }
        .buttonStyle(FooterLinkButtonStyle())
        .font(.ui(12))
        .frame(maxWidth: .infinity, alignment: .leading)
        .padding(.horizontal, 6)
        .frame(height: 40)
    }

    /// Opens the existing window for the selected account. It only reads a count that is already known.
    private var confirmationsButton: some View {
        let account = model.selected
        let count = account.map { model.pendingCount(for: $0) } ?? 0
        return Button {
            guard let account else { return }
            model.openConfirmations(account.id, using: openWindow)
        } label: {
            HStack(spacing: 5) {
                Image(systemName: "checkmark.shield").font(.system(size: 11, weight: .semibold))
                Text("Confirmations").lineLimit(1)
                if count > 0 { AmberBadge(count: count) }
            }
        }
        .disabled(!model.unlocked || account == nil || account?.archived == true)
        .help(account.map { "Open confirmations for \($0.displayName)" } ?? "Select an account first")
        .accessibilityLabel(count > 0 ? "Confirmations, \(count) pending" : "Confirmations")
    }
}

/// Quiet footer button: secondary text that brightens on hover.
struct FooterLinkButtonStyle: ButtonStyle {
    func makeBody(configuration: Configuration) -> some View {
        FooterLinkButton(configuration: configuration)
    }

    private struct FooterLinkButton: View {
        let configuration: ButtonStyleConfiguration
        @Environment(\.isEnabled) private var isEnabled
        @State private var hovering = false
        var body: some View {
            configuration.label
                .padding(.horizontal, 6)
                .frame(height: 26)
                .background(RoundedRectangle(cornerRadius: 6, style: .continuous)
                    .fill(hovering && isEnabled ? Palette.hover : Color.clear))
                .frame(height: 40)
                .contentShape(Rectangle())
                .foregroundStyle(!isEnabled ? AnyShapeStyle(.tertiary)
                                 : hovering ? AnyShapeStyle(.primary) : AnyShapeStyle(.secondary))
                .opacity(configuration.isPressed ? 0.65 : 1)
                .onHover { hovering = $0 }
        }
    }
}

struct PendingBadge: View {
    let count: Int
    var body: some View {
        Text("\(count)").font(.ui(10, .bold)).foregroundStyle(.white)
            .padding(.horizontal, 5).frame(minWidth: 16, minHeight: 16)
            .background(Capsule().fill(Color.red))
    }
}

// MARK: - Popover

struct PopoverView: View {
    @EnvironmentObject var model: VaultModel
    @State private var showAdd = false
    var body: some View {
        VStack(spacing: 0) {
            if model.unlocked { AccountList(showAdd: $showAdd, pinsSectionHeaders: false, allowsReorder: false, inPopover: true) } else { LockedView() }
            Divider()
            FooterBar(showOpen: true)
        }
        .frame(width: Metrics.popoverSize.width, height: Metrics.popoverSize.height)
        .font(.ui(13))
        .onDrop(of: [.fileURL], isTargeted: nil) { providers in model.importDropped(providers) }
        .sheet(isPresented: $showAdd) { AddAccountSheet() }
        .sheet(isPresented: $model.showingRecovery) { VaultRecoverySheet() }
        .sheet(isPresented: $model.showingGroups) { GroupsSheet() }
        .sheet(item: $model.pendingSDAStore) { SDAPasskeySheet(store: $0) }
        .sheet(item: $model.guardSetupPresentation) { SteamGuardSetupView(service: model.guardSetup, accountID: $0.id) }
    }
}

// MARK: - Add account sheet

struct AddAccountSheet: View {
    @EnvironmentObject var model: VaultModel
    @Environment(\.dismiss) private var dismiss
    @State private var name = ""
    @State private var login = ""
    @State private var password = ""
    @State private var sharedSecret = ""
    @State private var identitySecret = ""
    @State private var groupID: UUID?
    @State private var error: String?

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text("Add account").font(.ui(15, .semibold))
            Form {
                TextField("Display name", text: $name)
                TextField("Login", text: $login)
                SecureField("Password", text: $password)
                Picker("Group", selection: $groupID) {
                    Text("No group").tag(UUID?.none)
                    ForEach(model.groups) { g in Text(g.name).tag(Optional(g.id)) }
                }
                TextField("shared_secret (optional)", text: $sharedSecret)
                TextField("identity_secret (optional)", text: $identitySecret)
            }
            .formStyle(.columns)
            if let conflict = model.loginConflict(login) {
                Text("An account with login \(login) already exists (\(conflict.displayName))")
                    .font(.ui(11)).foregroundStyle(.red)
            }
            if let error { Text(error).font(.ui(11)).foregroundStyle(.red) }
            HStack {
                Text("Prefer Import files for accounts that come with a maFile or a seller sheet.").font(.ui(11)).foregroundStyle(.secondary)
                Spacer()
                Button("Cancel") { dismiss() }.keyboardShortcut(.cancelAction)
                Button("Add") { add() }.keyboardShortcut(.defaultAction)
                    .disabled(login.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty || model.loginConflict(login) != nil)
            }
        }
        .padding(20)
        .frame(width: 420)
    }

    private func add() {
        var guardSecrets: GuardSecrets?
        let s = sharedSecret.trimmingCharacters(in: .whitespaces), i = identitySecret.trimmingCharacters(in: .whitespaces)
        if !s.isEmpty || !i.isEmpty {
            guard Data(base64Encoded: s) != nil, Data(base64Encoded: i) != nil else {
                error = "Secrets must be base64, as they appear in a maFile."; return
            }
            guardSecrets = GuardSecrets(sharedSecret: s, identitySecret: i)
        }
        if model.add(Account(displayName: name.isEmpty ? login : name, login: login, password: password, guardSecrets: guardSecrets, groupID: groupID)) {
            dismiss()
        }
    }
}


/// Hands the hosting NSWindow to the model once the view is in a window.
struct WindowAccessor: NSViewRepresentable {
    var onWindow: (NSWindow) -> Void
    func makeNSView(context: Context) -> NSView {
        let v = NSView()
        DispatchQueue.main.async { if let w = v.window { onWindow(w) } }
        return v
    }
    func updateNSView(_ v: NSView, context: Context) {
        if let w = v.window { onWindow(w) }
    }
}
