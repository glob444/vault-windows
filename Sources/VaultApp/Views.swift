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
    var body: some View {
        let copied = model.copiedID == account.id
        let selected = model.selectedID == account.id || model.cargoSelection.contains(account.id)
        HStack(spacing: 10) {
            Avatar(account: account)
            VStack(alignment: .leading, spacing: 1) {
                HStack(spacing: 5) {
                    Text(account.displayName).font(.ui(13, .semibold)).lineLimit(1)
                    let n = model.pendingCount(for: account)
                    if n > 0 { PendingBadge(count: n) }
                }
                Text(account.login).font(.ui(11)).foregroundStyle(.secondary).lineLimit(1)
            }
            Spacer(minLength: 6)
            if copied {
                Label("Copied", systemImage: "checkmark")
                    .font(.ui(13, .semibold)).foregroundStyle(.green)
            } else if model.preferences.hideListCodes && account.hasGuard {
                Text("•••••").font(.custom("Menlo", size: 17)).foregroundStyle(.secondary)
            } else if let code = model.code(for: account) {
                Text(code).font(.custom("Menlo", size: 17).weight(.bold)).tracking(1)
            } else {
                Text("no guard").font(.ui(11)).foregroundStyle(.tertiary)
            }
            if account.hasGuard { CountdownRing(seconds: model.secondsRemaining) }
        }
        .padding(.horizontal, 12)
        .frame(height: Metrics.rowHeight)
        .background(copied ? Color.green.opacity(0.12) : (selected ? Color.accentColor.opacity(0.10) : Color.clear))
        .contentShape(Rectangle())
        .onTapGesture {
            if NSApp.currentEvent?.modifierFlags.contains(.command) == true {
                if model.cargoSelection.isEmpty, let selected = model.selectedID { model.cargoSelection.insert(selected) }
                if model.cargoSelection.contains(account.id) { model.cargoSelection.remove(account.id) }
                else { model.cargoSelection.insert(account.id) }
                return
            }
            model.cargoSelection = []
            if model.preferences.copyCodeOnClick { model.copy(account) }
            else { model.selectedID = account.id }
        }
        .contextMenu {
            CargoAccountActions(service: model.cargo, ids: model.cargoSelection.contains(account.id) ? Array(model.cargoSelection) : [account.id])
            Divider()
            BrowserLoginButton(account: account)
            BrowserMenu(account: account)
            Divider()
            Button("Open confirmations") {
                model.selectedID = account.id
                openWindow(id: "confirmations", value: account.id)
                NSApp.activate(ignoringOtherApps: true)
            }
            Divider()
            Button("Copy code") { model.copy(account) }.disabled(!account.hasGuard)
            Button("Copy login") { model.copyText(account.login) }
            Button("Copy password") { model.copyText(account.password) }.disabled(account.password.isEmpty)
            Divider()
            Button("Open folder") { model.openFolder(for: account) }
            Divider()
            Button(account.archived ? "Unarchive" : "Archive") { var a = account; a.archived.toggle(); model.update(a) }
        }
    }
}

struct LockedView: View {
    @EnvironmentObject var model: VaultModel
    var body: some View {
        VStack(spacing: 12) {
            Image(systemName: "lock.shield").font(.ui(34)).foregroundStyle(.secondary)
            Text("Vault is locked").font(.ui(14, .semibold))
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
            Image(systemName: "tray").font(.ui(30)).foregroundStyle(.secondary)
            Text(model.accounts.isEmpty ? "No accounts yet" : "Nothing matches").font(.ui(13, .semibold))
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

struct AccountList: View {
    @EnvironmentObject var model: VaultModel
    @Binding var showAdd: Bool
    var body: some View {
        VStack(spacing: 0) {
            TextField("Search", text: $model.searchText)
                .textFieldStyle(.roundedBorder)
                .padding(.horizontal, 12).padding(.top, 10).padding(.bottom, 8)
            Picker("", selection: filterBinding) {
                Text("All").tag("all")
                Text("Archived").tag("archived")
                Text("Deleted").tag("deleted")
            }
            .pickerStyle(.segmented)
            .labelsHidden()
            .controlSize(.small)
            .padding(.horizontal, 12).padding(.bottom, 6)
            if !model.archivedFilter && !model.deletedFilter {
                Picker("Group", selection: $model.filterGroupID) {
                    Text("All groups").tag(UUID?.none)
                    ForEach(model.groups) { group in Text(group.name).tag(Optional(group.id)) }
                }
                .pickerStyle(.menu).labelsHidden().controlSize(.small)
                .frame(maxWidth: .infinity, alignment: .leading)
                .padding(.horizontal, 12).padding(.bottom, 6)
                .onChange(of: model.filterGroupID) { _, _ in model.selectedID = model.filteredAccounts.first?.id }
            }
            if model.deletedFilter {
                if model.filteredDeletedEntries.isEmpty {
                    Text("No deleted accounts").font(.ui(13)).foregroundStyle(.secondary)
                        .frame(maxWidth: .infinity, maxHeight: .infinity)
                } else {
                    ScrollView {
                        LazyVStack(spacing: 0) {
                            ForEach(model.filteredDeletedEntries) { entry in
                                DeletedAccountRow(entry: entry)
                                Divider().padding(.leading, 12)
                            }
                        }
                    }
                }
            } else if model.filteredAccounts.isEmpty {
                EmptyState(showAdd: $showAdd)
            } else {
                ScrollView {
                    LazyVStack(spacing: 0) {
                        ForEach(model.filteredAccounts) { account in
                            AccountRow(account: account)
                            Divider().padding(.leading, 58)
                        }
                    }
                }
            }
        }
    }

    private var filterBinding: Binding<String> {
        Binding(
            get: { model.deletedFilter ? "deleted" : (model.archivedFilter ? "archived" : "all") },
            set: { v in
                model.flushAllHistory()
                model.deletedFilter = (v == "deleted")
                model.archivedFilter = (v == "archived")
                model.filterGroupID = nil
                model.selectedID = model.deletedFilter ? model.filteredDeletedEntries.first?.accountID : model.filteredAccounts.first?.id
            })
    }
}

struct FooterBar: View {
    @EnvironmentObject var model: VaultModel
    var showOpen = false
    @Environment(\.openWindow) private var openWindow
    var body: some View {
        // Button hit padding takes up the existing gaps, keeping labels in place.
        HStack(spacing: showOpen ? 2 : 8) {
            HStack(spacing: 4) {
                if showOpen {
                    Button("Open Vault") {
                        openWindow(id: "main")
                        NSApp.activate(ignoringOtherApps: true)
                    }
                }
                Button {
                    guard let account = model.selected else { return }
                    openWindow(id: "confirmations", value: account.id)
                    NSApp.activate(ignoringOtherApps: true)
                } label: {
                    HStack(spacing: 4) {
                        Text("Confirmations")
                        if let account = model.selected, model.pendingCount(for: account) > 0 {
                            PendingBadge(count: model.pendingCount(for: account))
                        }
                    }
                }
                .disabled(!model.unlocked || model.selected == nil)
                .help(model.selected.map { "Open confirmations for \($0.displayName)" } ?? "Select an account first")
            }
            .fixedSize()

            if !showOpen { Spacer(minLength: 0) }
            if !showOpen, let s = model.statusMessage {
                Text(s).font(.ui(10)).foregroundStyle(.secondary).lineLimit(1)
                Spacer(minLength: 0)
            }
            HStack(spacing: 2) {
                if !showOpen {
                    Button {
                        model.toggleDetails()
                    } label: {
                        HStack(spacing: 4) {
                            Text(model.showDetails ? "Collapse" : "Expand")
                            Image(systemName: model.showDetails ? "chevron.left.2" : "chevron.right.2")
                                .font(.system(size: 9))
                        }
                    }
                    .help(model.showDetails ? "Hide the details pane" : "Show the details pane")
                    .keyboardShortcut("d", modifiers: [.command, .option])
                }
                SettingsLink {
                    Image(systemName: "gearshape").frame(width: 14)
                }
                .accessibilityLabel("Settings")
                .help("Settings")

                Button(model.unlocked ? "Lock" : "Unlock") {
                    model.unlocked ? model.lock() : model.unlock()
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
}

struct FooterLinkButtonStyle: ButtonStyle {
    @Environment(\.isEnabled) private var isEnabled

    func makeBody(configuration: Configuration) -> some View {
        configuration.label
            .padding(.horizontal, 6)
            .frame(height: 40)
            .contentShape(Rectangle())
            .foregroundStyle(isEnabled ? Color.accentColor : Color.secondary)
            .opacity(configuration.isPressed ? 0.65 : 1)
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
            if model.unlocked { AccountList(showAdd: $showAdd) } else { LockedView() }
            Divider()
            FooterBar(showOpen: true)
        }
        .frame(width: Metrics.popoverSize.width, height: Metrics.popoverSize.height)
        .font(.ui(13))
        .onDrop(of: [.fileURL], isTargeted: nil) { providers in model.importDropped(providers) }
        .sheet(isPresented: $showAdd) { AddAccountSheet() }
        .sheet(isPresented: $model.showingRecovery) { VaultRecoverySheet() }
        .sheet(item: $model.pendingSDAStore) { SDAPasskeySheet(store: $0) }
        .sheet(item: $model.guardSetupPresentation) { SteamGuardSetupView(service: model.guardSetup, accountID: $0.id) }
    }
}

// MARK: - Main window

struct MainWindowView: View {
    @EnvironmentObject var model: VaultModel
    @State private var showAdd = false
    @State private var showExport = false
    @State private var showGroups = false
    var body: some View {
        HStack(spacing: 0) {
            VStack(spacing: 0) {
                if model.unlocked { AccountList(showAdd: $showAdd) } else { LockedView() }
                Divider()
                FooterBar()
            }
            .frame(width: Metrics.listWidth)
            if model.showDetails {
                Divider()
                DetailsPane()
                    .frame(width: Metrics.detailsWidth)
                    .background(Color(nsColor: .controlBackgroundColor))
            }
        }
        .frame(width: model.showDetails ? Metrics.listWidth + Metrics.detailsWidth + 1 : Metrics.listWidth, height: Metrics.contentHeight)
        // While the window frame animates, the content keeps its size and stays pinned
        // to the top-left instead of floating to the centre of the larger window.
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
        .clipped()
        .font(.ui(13))
        .background(WindowAccessor { model.attach(window: $0) })
        .onAppear { model.windowDidAppear() }
        .onDisappear { model.windowDidDisappear() }
        .onDrop(of: [.fileURL], isTargeted: nil) { providers in model.importDropped(providers) }
        .sheet(isPresented: $showAdd) { AddAccountSheet() }
        .sheet(item: $model.pendingSDAStore) { SDAPasskeySheet(store: $0) }
        .sheet(item: $model.guardSetupPresentation) { SteamGuardSetupView(service: model.guardSetup, accountID: $0.id) }
        .sheet(isPresented: $showExport) { ExportSheet() }
        .sheet(isPresented: $model.showingRecovery) { VaultRecoverySheet() }
        .sheet(isPresented: $showGroups) { GroupsSheet() }
        .toolbar {
            if model.showDetails {
                ToolbarItem(placement: .primaryAction) {
                    Button { showExport = true } label: {
                        let drives = model.externalVolumes
                        Label(drives.count == 1 ? "Export to \(model.volumeName(drives[0]))" : "Export…", systemImage: "externaldrive")
                            .labelStyle(.titleAndIcon)
                    }
                    .help("Copy account information to a drive or folder")
                    .disabled(!model.unlocked || model.accounts.isEmpty)
                }
                ToolbarItem(placement: .primaryAction) {
                    Menu {
                        actionItems
                    } label: { Image(systemName: "plus") }
                    .disabled(!model.unlocked)
                }
            } else {
                // The narrow window fits one toolbar item; more get hidden behind
                // the system overflow chevron, so everything goes in one menu.
                ToolbarItem(placement: .primaryAction) {
                    Menu {
                        Button(exportTitle) { showExport = true }
                            .disabled(!model.unlocked || model.accounts.isEmpty)
                        Divider()
                        actionItems
                    } label: { Image(systemName: "ellipsis.circle") }
                    .disabled(!model.unlocked)
                }
            }
        }
    }
}

extension MainWindowView {
    var exportTitle: String {
        let drives = model.externalVolumes
        return drives.count == 1 ? "Export to \(model.volumeName(drives[0]))…" : "Export…"
    }

    @ViewBuilder var actionItems: some View {
        Button("Import from SDA…") { model.importFromSDA() }
        Button("Import files…") { model.importFiles() }
        if model.recoveryAvailable {
            Button("Import .vaultexport / reset…") { model.beginRecovery() }
        }
        Button("Add account…") { showAdd = true }
        CreateSteamAccountButton()
        Divider()
        Button("Open accounts folder") { model.openAccountsFolder() }
            .help("One folder per account in ~/Vault Accounts. Files you put there are pulled into Vault automatically.")
        Divider()
        Button("Edit groups…") { showGroups = true }
    }
}

// MARK: - Details pane (editable)

struct DetailsPane: View {
    @EnvironmentObject var model: VaultModel
    var body: some View {
        if !model.unlocked {
            placeholder("Unlock to see details")
        } else if let entry = model.selectedDeletedEntry {
            DeletedAccountDetails(entry: entry)
        } else if let account = model.selected {
            AccountDetailsView(account: account).id(account.id)
        } else {
            placeholder("Select an account")
        }
    }
    private func placeholder(_ text: String) -> some View {
        Text(text).foregroundStyle(.secondary).frame(maxWidth: .infinity, maxHeight: .infinity)
    }
}

struct AccountEditor: View {
    @EnvironmentObject var model: VaultModel
    @State var account: Account
    @State private var showPassword = false
    @State private var showRevocation = false
    @State private var revealedFields: Set<UUID> = []
    @State private var confirmDelete = false
    @Environment(\.openWindow) private var openWindow

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 14) {
                HStack(spacing: 12) {
                    Avatar(account: account, size: 44)
                    VStack(alignment: .leading, spacing: 2) {
                        TextField("Name", text: $account.displayName).textFieldStyle(.plain).font(.ui(18, .bold))
                        Text(account.login).font(.ui(12)).foregroundStyle(.secondary)
                    }
                    Spacer()
                    Menu {
                        CargoAccountActions(service: model.cargo, ids: [account.id])
                    } label: { Image(systemName: "shippingbox") }.help("Cargo access")
                    Button { model.openFolder(for: account) } label: { Image(systemName: "folder") }
                        .buttonStyle(.plain).foregroundStyle(.secondary)
                        .help("Open this account's folder in Finder. Anything you put there is imported into Vault automatically.")
                    Picker("", selection: $account.groupID) {
                        Text("No group").tag(UUID?.none)
                        ForEach(model.groups) { g in Text(g.name).tag(Optional(g.id)) }
                    }
                    .labelsHidden().controlSize(.small).frame(width: 110)
                }

                CargoAccountStatus(service: model.cargo, account: account)
                if account.hasGuard {
                    HStack(spacing: 16) {
                        VStack(alignment: .leading, spacing: 2) {
                            Text("LOGIN CODE").font(.ui(10, .semibold)).foregroundStyle(.secondary)
                            Text(model.code(for: account) ?? "—").font(.custom("Menlo", size: 32).weight(.bold)).tracking(2)
                        }
                        Spacer()
                        ZStack {
                            CountdownRing(seconds: model.secondsRemaining, size: 52)
                            Text("\(model.secondsRemaining)").font(.ui(14, .semibold))
                        }
                    }
                    .padding(14)
                    .background(card)
                    HStack(spacing: 10) {
                        Button { model.copy(account) } label: {
                            Text(model.copiedID == account.id ? "Copied" : "Copy code").frame(maxWidth: .infinity)
                        }.buttonStyle(.borderedProminent)
                        if model.selected?.webSession != nil {
                            Button {
                                openWindow(id: "confirmations", value: account.id)
                                NSApp.activate(ignoringOtherApps: true)
                            } label: {
                                HStack(spacing: 6) {
                                    Text("Confirmations")
                                    if model.pendingCount(for: account) > 0 { PendingBadge(count: model.pendingCount(for: account)) }
                                }.frame(maxWidth: .infinity)
                            }
                        } else {
                            Button { model.signIn(account) } label: {
                                HStack(spacing: 6) {
                                    if model.signingIn.contains(account.id) { ProgressView().controlSize(.small) }
                                    Text(model.signingIn.contains(account.id) ? "Signing in…" : "Sign in to Steam")
                                }.frame(maxWidth: .infinity)
                            }.disabled(model.signingIn.contains(account.id) || account.password.isEmpty)
                        }
                    }
                    if let session = model.selected?.webSession {
                        HStack(spacing: 6) {
                            Text("Steam session" + (session.refreshTokenExpiry.map { " · valid until \($0.formatted(date: .abbreviated, time: .omitted))" } ?? ""))
                                .font(.ui(10)).foregroundStyle(.tertiary)
                            Spacer()
                            Button("Sign out") { model.signOut(account) }.buttonStyle(.link).font(.ui(10))
                        }
                    } else if let err = model.confirmationErrors[account.id] {
                        Text(err).font(.ui(10)).foregroundStyle(.red).fixedSize(horizontal: false, vertical: true)
                    } else if account.password.isEmpty {
                        Text("Add the password below to enable one-click Steam sign-in for confirmations.").font(.ui(10)).foregroundStyle(.tertiary)
                    }
                } else {
                    VStack(alignment: .leading, spacing: 10) {
                        Text("No Steam Guard on this account.").font(.ui(12)).foregroundStyle(.secondary)
                        if account.steamRegistration?.pending != true {
                            SteamGuardSetupButton(account: account).buttonStyle(.borderedProminent)
                            Text("Uses your saved login and password. You can also import an existing maFile.")
                                .font(.ui(11)).foregroundStyle(.secondary)
                        }
                    }.padding(12).frame(maxWidth: .infinity, alignment: .leading).background(card)
                }

                SteamRegistrationCard(accountID: account.id)
                section("Account information")
                VStack(spacing: 0) {
                    row("Login") { TextField("", text: $account.login).textFieldStyle(.plain).font(mono) }
                    if let conflict = model.loginConflict(account.login, excluding: account.id) {
                        Text("Login already belongs to \(conflict.displayName). Changes are not saved until the login is unique.")
                            .font(.ui(11)).foregroundStyle(.red).padding(.horizontal, 12).padding(.bottom, 8)
                    }
                    Divider()
                    row("Password") {
                        if showPassword || account.password.isEmpty { TextField("", text: $account.password).textFieldStyle(.plain).font(mono) }
                        else { Text("••••••••").font(mono).frame(maxWidth: .infinity, alignment: .leading) }
                        Button(showPassword ? "Hide" : "Show") { showPassword.toggle() }.buttonStyle(.link).font(.ui(11))
                        Button("Copy") { model.copyText(account.password) }.buttonStyle(.link).font(.ui(11)).disabled(account.password.isEmpty)
                    }
                    Divider()
                    row("SteamID64") { TextField("", text: Binding($account.steamID, replacingNilWith: "")).textFieldStyle(.plain).font(mono) }
                    if let r = account.guardSecrets?.revocationCode, !r.isEmpty {
                        Divider()
                        row("Revocation") {
                            Text(showRevocation ? r : "•••••••").font(mono).textSelection(.enabled)
                                .frame(maxWidth: .infinity, alignment: .leading)
                            Button(showRevocation ? "Hide" : "Show") { showRevocation.toggle() }.buttonStyle(.link).font(.ui(11))
                            Button("Copy") { model.copyText(r) }.buttonStyle(.link).font(.ui(11))
                        }
                    }
                    ForEach($account.fields) { $field in
                        Divider()
                        row(field.label) {
                            let hidden = field.kind == .secret && !field.value.isEmpty && !revealedFields.contains(field.id)
                            if hidden { Text("••••••••").font(mono).frame(maxWidth: .infinity, alignment: .leading) }
                            else { TextField("", text: $field.value).textFieldStyle(.plain).font(mono) }
                            if field.kind == .secret && !field.value.isEmpty {
                                Button(hidden ? "Show" : "Hide") {
                                    if hidden { revealedFields.insert(field.id) } else { revealedFields.remove(field.id) }
                                }.buttonStyle(.link).font(.ui(11))
                            }
                            Button("Copy") { model.copyText(field.value) }.buttonStyle(.link).font(.ui(11))
                            Button { account.fields.removeAll { $0.id == field.id } } label: { Image(systemName: "minus.circle") }
                                .buttonStyle(.plain).foregroundStyle(.secondary)
                        }
                    }
                }
                .background(card)
                Menu {
                    ForEach(Field.presetLabels, id: \.self) { label in
                        Button(label) { account.fields.append(Field(label: label, value: "", kind: Field.presetKind(for: label))) }
                    }
                } label: { Label("Add detail", systemImage: "plus") }
                .menuStyle(.borderlessButton).font(.ui(12)).frame(width: 110)

                section("Attachments")
                VStack(spacing: 0) {
                    ForEach($account.attachments) { $att in
                        HStack(spacing: 8) {
                            Image(systemName: iconName(att.filename)).foregroundStyle(.secondary).frame(width: 18)
                            TextField("Label", text: $att.label).textFieldStyle(.plain).font(.ui(12))
                            Text(att.filename).font(.ui(11)).foregroundStyle(.secondary).lineLimit(1).truncationMode(.middle)
                            Text(ByteCountFormatter.string(fromByteCount: Int64(att.byteCount), countStyle: .file))
                                .font(.ui(11)).foregroundStyle(.tertiary)
                            Button("Save…") { model.saveAttachmentAs(att) }.buttonStyle(.link).font(.ui(11))
                            Button { model.removeAttachment(att, from: account); account.attachments.removeAll { $0.id == att.id } } label: { Image(systemName: "minus.circle") }
                                .buttonStyle(.plain).foregroundStyle(.secondary)
                        }
                        .padding(.horizontal, 12).frame(height: 34)
                        if isImage(att.filename), let data = model.attachmentData(att), let img = NSImage(data: data) {
                            Image(nsImage: img).resizable().scaledToFit().frame(maxHeight: 140).padding(.horizontal, 12).padding(.bottom, 8)
                        }
                        Divider()
                    }
                    HStack(spacing: 8) {
                        Button { model.addAttachments(to: account); if let fresh = model.selected { account.attachments = fresh.attachments } } label: {
                            Label("Add file", systemImage: "paperclip")
                        }
                        .buttonStyle(.link).font(.ui(12))
                        Text("or paste a screenshot or file with ⌘V").font(.ui(11)).foregroundStyle(.tertiary)
                        Spacer(minLength: 0)
                    }
                    .padding(.horizontal, 12).frame(height: 34)
                }
                .background(card)

                section("Notes")
                TextEditor(text: $account.notes)
                    .font(.ui(12)).scrollContentBackground(.hidden)
                    .frame(minHeight: 70).padding(8).background(card)

                HStack {
                    Toggle("Archived", isOn: $account.archived).font(.ui(12))
                    Spacer()
                    Button("Delete account…", role: .destructive) {
                        Task { if await model.authorize(.delete(account.id)) { confirmDelete = true } }
                    }.font(.ui(12))
                }
                if let p = model.keyProtection {
                    Text(p == .userPresence ? "Key guarded by Touch ID in the Keychain" : "Key stored in the login keychain, Touch ID gate in app")
                        .font(.ui(10)).foregroundStyle(.tertiary)
                }
            }
            .padding(20)
        }
        // A text view drops pasted images, so ⌘V with an image or file on the
        // clipboard attaches it to this account wherever focus is.
        .background(PasteAttachmentCatcher { pasteboard in
            guard model.pasteAttachments(from: pasteboard, to: account) else { return false }
            if let fresh = model.accounts.first(where: { $0.id == account.id }) { account.attachments = fresh.attachments }
            return true
        })
        .onChange(of: account) { _, new in
            guard model.loginConflict(new.login, excluding: new.id) == nil else { return }
            model.update(new)
        }
        .onChange(of: model.accountsChangedTick) { _, _ in
            if let fresh = model.selected, fresh.id == account.id { account = fresh }
        }
        .confirmationDialog("Delete \(account.displayName)?", isPresented: $confirmDelete) {
            Button("Delete", role: .destructive) { model.delete(account) }
            Button("Cancel", role: .cancel) { model.cancelAuthorization(.delete(account.id)) }
        } message: { Text("The account moves to Deleted and can be restored any time.") }
        .onChange(of: model.unlocked) { _, unlocked in if !unlocked { confirmDelete = false } }
    }

    private var mono: Font { .custom("Menlo", size: 12) }
    private func isImage(_ name: String) -> Bool { ["png", "jpg", "jpeg", "gif", "heic", "webp"].contains(name.split(separator: ".").last?.lowercased() ?? "") }
    private func iconName(_ name: String) -> String { isImage(name) ? "photo" : (name.lowercased().hasSuffix(".pdf") ? "doc.richtext" : "doc") }
    private var card: some View { RoundedRectangle(cornerRadius: 10).fill(Color(nsColor: .windowBackgroundColor)) }
    private func section(_ t: String) -> some View { Text(t).font(.ui(13, .semibold)) }
    private func row<Content: View>(_ label: String, @ViewBuilder content: () -> Content) -> some View {
        HStack(spacing: 8) {
            Text(label).font(.ui(12)).foregroundStyle(.secondary).frame(width: 96, alignment: .leading)
            content()
        }
        .padding(.horizontal, 12).frame(height: 34)
    }
}

extension Binding where Value == String {
    init(_ source: Binding<String?>, replacingNilWith fallback: String) {
        self.init(get: { source.wrappedValue ?? fallback },
                  set: { source.wrappedValue = $0.isEmpty ? nil : $0 })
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
