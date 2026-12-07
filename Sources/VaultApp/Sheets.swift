import SwiftUI
import VaultCore

// MARK: - Export

struct ExportSheet: View {
    @EnvironmentObject var model: VaultModel
    @Environment(\.dismiss) private var dismiss

    enum Scope: Hashable { case all, selected, group(UUID) }
    @State private var scope: Scope = .all
    enum Mode: Hashable { case quick, readable, encrypted }
    @State private var mode: Mode = .quick
    @State private var fields: Set<QuickExportField> = [.login, .password]
    private var encrypted: Bool { mode == .encrypted }
    @State private var passphrase = ""
    @State private var passphrase2 = ""
    @State private var includeAttachments = true
    @State private var destination: URL?
    @State private var result: String?
    @State private var failed = false

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            Text("Export accounts").font(.ui(15, .semibold))

            Picker("Accounts", selection: $scope) {
                Text("All (\(model.accounts.count))").tag(Scope.all)
                if let s = model.selected { Text("Selected: \(s.displayName)").tag(Scope.selected) }
                ForEach(model.groups) { g in
                    Text("\(g.name) (\(model.accounts.filter { $0.groupID == g.id }.count))").tag(Scope.group(g.id))
                }
            }

            Picker("Export type", selection: $mode) {
                Text("Quick info").tag(Mode.quick)
                Text("Full folder").tag(Mode.readable)
                Text("Encrypted archive").tag(Mode.encrypted)
            }.pickerStyle(.segmented).labelsHidden()

            if mode == .quick {
                quickFields
            } else {
                Text(encrypted
                     ? "One .vaultexport file protected by a passphrase."
                     : "Complete account details and maFiles in a readable folder. Not encrypted.")
                    .font(.ui(11)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
                if encrypted {
                    SecureField("Passphrase", text: $passphrase)
                    SecureField("Repeat passphrase", text: $passphrase2)
                }
                Toggle("Include attachments", isOn: $includeAttachments)
            }

            HStack {
                Text("Destination").frame(width: 80, alignment: .leading)
                Text(destination.map { model.volumeName($0) == $0.lastPathComponent ? $0.path : "\(model.volumeName($0)) — \($0.lastPathComponent)" } ?? "Choose a folder or drive")
                    .lineLimit(1).truncationMode(.middle).foregroundStyle(destination == nil ? .secondary : .primary)
                Spacer()
                Button("Choose…") { choose() }
            }
            if !model.externalVolumes.isEmpty {
                HStack(spacing: 6) {
                    Text("Drives:").font(.ui(11)).foregroundStyle(.secondary)
                    ForEach(model.externalVolumes, id: \.self) { v in
                        Button(model.volumeName(v)) { destination = v }.controlSize(.small)
                    }
                }
            }

            if let result {
                Text(result).font(.ui(11)).foregroundStyle(failed ? .red : .green).fixedSize(horizontal: false, vertical: true)
            }
            HStack {
                if mode == .quick {
                    Button { copySelected() } label: { Label("Copy selected", systemImage: "doc.on.doc") }
                        .disabled(!canCopy)
                        .help("Copy checked items. A single item copies its value without a label.")
                }
                Spacer()
                Button("Cancel") { dismiss() }.keyboardShortcut(.cancelAction)
                Button("Export") { run() }.keyboardShortcut(.defaultAction).disabled(!canExport)
            }
        }
        .padding(20)
        .frame(width: 520)
        .onAppear {
            destination = model.externalVolumes.first
            if model.selected != nil { scope = .selected }
        }
        .onChange(of: mode) { _, _ in result = nil }
        .onChange(of: fields) { _, _ in result = nil }
        .onChange(of: scope) { _, _ in result = nil }
    }

    private var quickFields: some View {
        VStack(alignment: .leading, spacing: 12) {
            HStack {
                Text("Include in export").font(.ui(12, .semibold))
                Spacer()
                Button("All") { fields = Set(QuickExportField.allCases) }
                Button("Clear") { fields = [] }
            }.buttonStyle(.link).font(.ui(11))
            HStack(spacing: 8) {
                Button("Login") { fields = [.login, .password, .steamID] }
                    .help("Login, password and SteamID64")
                Button("Bot setup") { fields = [.login, .password, .steamID, .tradeURL, .apiKey, .profileURL, .sharedSecret, .identitySecret, .backpackAPIKey, .backpackAccessToken] }
                    .help("Login details, trade URL, API and profile links, Guard secrets and backpack.tf credentials")
                Button("Steam details") { fields = [.tradeURL, .apiKey, .profileURL, .backpackAPIKey, .backpackAccessToken, .walletCodes, .gameKeys] }
                    .help("Trade URL, API keys, profile URL, backpack.tf credentials, wallet codes and game keys")
                Button("Steam Guard") { fields = [.login, .sharedSecret, .identitySecret, .revocationCode, .deviceID] }
                    .help("Login, Guard secrets, revocation code and device ID")
                Button("maFiles") { fields = [.maFile] }
                    .help("Only each account’s maFile")
            }.controlSize(.small)
            LazyVGrid(columns: [GridItem(.flexible()), GridItem(.flexible())], alignment: .leading, spacing: 12) {
                ForEach(QuickExportField.allCases) { field in
                    Toggle(isOn: Binding(get: { fields.contains(field) }, set: { value in
                        if value { fields.insert(field) } else { fields.remove(field) }
                    })) {
                        VStack(alignment: .leading, spacing: 2) {
                            Text(field.title).font(.ui(12))
                            Text(availability(for: field)).font(.ui(10)).foregroundStyle(.secondary)
                        }
                    }.toggleStyle(.checkbox)
                }
            }.padding(14)
                .background(.primary.opacity(0.035), in: RoundedRectangle(cornerRadius: 12))
            Text(fields == [.maFile]
                 ? "Separate maFiles containing each account’s complete saved Steam Guard data."
                 : "Only checked fields in a text file per account. Selected maFiles include the complete saved Steam Guard data.")
                .font(.ui(11)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
            Text("Readable files · Not encrypted").font(.ui(10)).foregroundStyle(.secondary)
        }
    }

    private func availability(for field: QuickExportField) -> String {
        let available = chosenAccounts.filter { field.value(for: $0) != nil }.count
        if chosenAccounts.count == 1 { return available == 1 ? "Saved" : "Not saved" }
        return "Saved for \(available) of \(chosenAccounts.count) accounts"
    }

    private var chosenAccounts: [Account] {
        switch scope {
        case .all: return model.accounts
        case .selected: return model.selected.map { [$0] } ?? []
        case .group(let id): return model.accounts.filter { $0.groupID == id }
        }
    }

    private var canExport: Bool {
        model.unlocked && destination != nil && !chosenAccounts.isEmpty && (mode != .quick || !fields.isEmpty) && (!encrypted || (!passphrase.isEmpty && passphrase == passphrase2))
    }

    private var canCopy: Bool {
        model.unlocked && chosenAccounts.contains { account in fields.contains { $0.value(for: account) != nil } }
    }

    private func copySelected() {
        guard canCopy else { return }
        do {
            let text = try Exporter.quickInfoClipboard(accounts: chosenAccounts, fields: fields)
            model.copyText(text)
            failed = false
            result = "Copied selected items"
        } catch {
            failed = true
            result = error.localizedDescription
        }
    }

    private func choose() {
        let panel = NSOpenPanel()
        panel.canChooseDirectories = true
        panel.canChooseFiles = false
        panel.canCreateDirectories = true
        panel.prompt = "Export here"
        if panel.runModal() == .OK { destination = panel.url }
    }

    private func run() {
        guard let destination else { return }
        let format: ExportFormat
        switch mode {
        case .quick: format = .quickInfo(fields: fields)
        case .readable: format = .readableFolder
        case .encrypted: format = .encryptedArchive(passphrase: passphrase)
        }
        switch model.export(accounts: chosenAccounts, to: destination, format: format, includeAttachments: includeAttachments) {
        case .success(let url):
            failed = false
            result = "Saved \(url.lastPathComponent)"
            NSWorkspace.shared.activateFileViewerSelecting([url])
        case .failure(let e):
            failed = true
            result = e.localizedDescription
        }
    }
}

// MARK: - Groups

struct GroupsSheet: View {
    @EnvironmentObject var model: VaultModel
    @Environment(\.dismiss) private var dismiss
    @State private var groups: [VaultCore.Group] = []

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text("Groups").font(.ui(15, .semibold))
            Text("Accounts in a group with engine access can be used by the Manager. Other groups stay private to Vault.")
                .font(.ui(11)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
            GroupRowsEditor(groups: $groups)
            HStack {
                Text("Removing a group leaves its accounts ungrouped.").font(.ui(11)).foregroundStyle(.secondary)
                Spacer()
                Button("Cancel") { dismiss() }.keyboardShortcut(.cancelAction)
                Button("Save") { model.updateGroups(GroupRowsEditor.cleaned(groups)); dismiss() }
                    .keyboardShortcut(.defaultAction)
            }
        }
        .padding(20)
        .frame(width: 460)
        .onAppear { groups = model.groups }
    }
}

/// Group rows shared by the Groups sheet and the Groups tab. Edits stay in the caller's draft until it saves.
struct GroupRowsEditor: View {
    @EnvironmentObject var model: VaultModel
    @Binding var groups: [VaultCore.Group]
    @State private var dragging: UUID?

    static func cleaned(_ groups: [VaultCore.Group]) -> [VaultCore.Group] {
        groups.filter { !$0.name.trimmingCharacters(in: .whitespaces).isEmpty }
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            VStack(spacing: 0) {
                ForEach($groups) { $g in
                    HStack(spacing: 10) {
                        Image(systemName: "line.3.horizontal")
                            .font(.ui(11, .semibold)).foregroundStyle(.tertiary)
                            .frame(width: 14, height: 22)
                            .contentShape(Rectangle())
                            .onDrag {
                                dragging = g.id
                                return SidebarDrag.markerProvider()
                            }
                            .help("Drag to reorder")
                            .accessibilityLabel("Reorder \(g.name)")
                        ColorPicker("", selection: Binding(get: { Color(hex: g.colorHex) }, set: { g.colorHex = $0.hexString }), supportsOpacity: false)
                            .labelsHidden().frame(width: 28)
                        Menu {
                            GroupLogoMenuItems(current: g.logoSVG) { g.logoSVG = $0 }
                        } label: {
                            Text("Logo")
                        }
                        .menuStyle(.borderlessButton)
                        .fixedSize()
                        .help("Show a logo instead of the color dot in the sidebar")
                        GroupLogoView(group: g, size: 18)
                        TextField("Name", text: $g.name).textFieldStyle(.roundedBorder)
                        Toggle("Engine access", isOn: $g.grantsEngineAccess).font(.ui(11))
                            .help("The Manager can use accounts in this group")
                        Text("\(model.accounts.filter { $0.groupID == g.id }.count)").font(.ui(11)).foregroundStyle(.secondary).frame(width: 20)
                            .help("Accounts in this group")
                        Button { groups.removeAll { $0.id == g.id } } label: { Image(systemName: "minus.circle") }
                            .buttonStyle(.plain).foregroundStyle(.secondary)
                            .accessibilityLabel("Remove group")
                            .help("Remove group. Its accounts become ungrouped.")
                    }
                    .padding(.vertical, 4)
                    .onDrop(of: [SidebarDrag.type], delegate: GroupDraftDropDelegate(id: g.id, groups: $groups, dragging: $dragging))
                }
            }
            Button { groups.append(VaultCore.Group(name: "New group", colorHex: "#8E8E93")) } label: { Label("New group", systemImage: "plus") }
                .buttonStyle(.link).font(.ui(12))
        }
    }
}

extension Color {
    init(hex: String) {
        var h = hex.trimmingCharacters(in: .whitespaces)
        if h.hasPrefix("#") { h.removeFirst() }
        let v = UInt64(h, radix: 16) ?? 0x8E8E93
        self.init(red: Double((v >> 16) & 0xFF) / 255, green: Double((v >> 8) & 0xFF) / 255, blue: Double(v & 0xFF) / 255)
    }
    var hexString: String {
        let c = NSColor(self).usingColorSpace(.sRGB) ?? .gray
        return String(format: "#%02X%02X%02X", Int(round(c.redComponent * 255)), Int(round(c.greenComponent * 255)), Int(round(c.blueComponent * 255)))
    }
}

extension Font {
    /// Inter (bundled in Resources/Fonts); falls back to the system font if it fails to load.
    static func ui(_ size: CGFloat, _ weight: Font.Weight = .regular) -> Font {
        .custom("Inter", size: size).weight(weight)
    }
}

/// Asks for the SDA passkey when the SDA store is encrypted, then imports.
struct SDAPasskeySheet: View {
    @EnvironmentObject var model: VaultModel
    @Environment(\.dismiss) private var dismiss
    let store: SDAStore
    @State private var passkey = ""
    @State private var error: String?
    @State private var working = false

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text("Import from SDA").font(.ui(15, .semibold))
            Text("Your SDA store is encrypted. Enter the passkey you use in SDA to unlock the \(store.count) maFile\(store.count == 1 ? "" : "s") in \(store.directory.path). The passkey is only used to decrypt them and is not stored.")
                .font(.ui(11)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
            SecureField("SDA passkey", text: $passkey)
                .textFieldStyle(.roundedBorder)
                .onSubmit(run)
            if let error { Text(error).font(.ui(11)).foregroundStyle(.red) }
            HStack {
                if working { ProgressView().controlSize(.small) }
                Spacer()
                Button("Cancel") { dismiss() }.keyboardShortcut(.cancelAction)
                Button("Import") { run() }
                    .keyboardShortcut(.defaultAction)
                    .disabled(passkey.isEmpty || working)
            }
        }
        .padding(16)
        .frame(width: 400)
        .font(.ui(13))
    }

    private func run() {
        guard !passkey.isEmpty, !working else { return }
        working = true; error = nil
        let store = store, key = passkey
        Task.detached(priority: .userInitiated) {
            let ok = store.verify(passkey: key)
            await MainActor.run {
                working = false
                guard ok else { error = "Wrong passkey."; return }
                model.statusMessage = model.importSDAStore(store, passkey: key).text
                dismiss()
            }
        }
    }
}

extension SDAStore: Identifiable {
    public var id: String { directory.path }
}
