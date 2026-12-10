import SwiftUI
import VaultCore

// MARK: - Main window

struct MainWindowView: View {
    @EnvironmentObject var model: VaultModel
    @State private var showAdd = false
    @State private var showExport = false
    var body: some View {
        HStack(spacing: 0) {
            // Expanded: sidebar | list | details. Compact: the list alone, with group chips on top.
            if model.showDetails {
                SidebarView()
                    .frame(width: Metrics.sidebarWidth)
                    .frame(maxHeight: .infinity)
                Divider()
            }
            VStack(spacing: 0) {
                if !model.unlocked { LockedView() }
                else if model.customersFilter && model.showDetails { CustomerList() }
                else { AccountList(showAdd: $showAdd) }
                // Expanded mode keeps settings, lock and status in the sidebar instead.
                if !model.showDetails {
                    Divider()
                    FooterBar()
                }
            }
            .frame(width: Metrics.listWidth)
            .frame(maxHeight: .infinity)
            if model.showDetails {
                Divider()
                SwiftUI.Group {
                    if model.unlocked && model.customersFilter { CustomerDetailsPane() } else { DetailsPane() }
                }
                    .frame(minWidth: Metrics.detailsWidth, maxWidth: .infinity, maxHeight: .infinity)
                    .background(Color(nsColor: .controlBackgroundColor))
            }
        }
        // Drag-resizable: expanded mode stretches the details pane and the height;
        // compact mode keeps the 300 pt list and only grows taller.
        .frame(minWidth: VaultModel.windowWidth(expanded: model.showDetails),
               maxWidth: model.showDetails ? .infinity : Metrics.listWidth,
               minHeight: Metrics.contentHeight, maxHeight: .infinity)
        // While the window frame animates between modes, the content keeps its old width
        // and stays pinned to the top-left instead of stretching or floating to the centre.
        .frame(width: model.resizeLockWidth)
        .frame(maxWidth: model.resizeLockWidth == nil ? nil : .infinity, maxHeight: .infinity, alignment: .topLeading)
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
        .sheet(isPresented: $model.showingGroups) { GroupsSheet() }
        .toolbar {
            ToolbarItem(placement: .navigation) {
                Button { model.toggleDetails() } label: { Image(systemName: "sidebar.left") }
                    .help(model.showDetails ? "Compact view (⌥⌘D)" : "Show sidebar and details (⌥⌘D)")
                    .accessibilityLabel(model.showDetails ? "Compact view" : "Expanded view")
                    .keyboardShortcut("d", modifiers: [.command, .option])
            }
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
        Button("Edit groups…") { model.showingGroups = true }
    }
}
