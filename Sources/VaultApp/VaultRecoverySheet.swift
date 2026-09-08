import SwiftUI
import UniformTypeIdentifiers
import VaultCore

struct VaultRecoverySheet: View {
    @EnvironmentObject var model: VaultModel
    @Environment(\.dismiss) private var dismiss
    @State private var reset = false
    @State private var archiveURL: URL?
    @State private var passphrase = ""
    @State private var archive: ArchiveRestore?
    @State private var confirmation = ""
    @State private var reading = false
    @State private var error: String?
    @State private var result: VaultRecovery.Result?
    private var busy: Bool { reading || model.recoveryBusy }

    init(initialReset: Bool = false, archive: ArchiveRestore? = nil) {
        _reset = State(initialValue: initialReset)
        _archive = State(initialValue: archive)
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            Text("Recover Vault").font(.ui(18, .semibold))
            if let result {
                Label("\(reset ? "New vault created" : "Archive restored")", systemImage: "checkmark.circle.fill")
                    .foregroundStyle(.green)
                Text("Close this window and unlock Vault to continue.")
                if !result.preservedDirectories.isEmpty {
                    Text("Previous local files were kept here:").font(.ui(12, .semibold))
                    ForEach(result.preservedDirectories, id: \.self) { directory in
                        Button { NSWorkspace.shared.selectFile(nil, inFileViewerRootedAtPath: directory.path) } label: {
                            Label(directory.path, systemImage: "folder").lineLimit(2).truncationMode(.middle)
                        }.buttonStyle(.link).font(.ui(11))
                    }
                }
                if reset {
                    Text("The old master key was erased. Encrypted files that used it cannot be opened with the new key.")
                        .font(.ui(11)).foregroundStyle(.secondary)
                }
                HStack { Spacer(); Button("Done") { dismiss() }.keyboardShortcut(.defaultAction) }
            } else {
                Picker("Recovery action", selection: $reset) {
                    Text("Restore archive").tag(false)
                    Text("Start new vault").tag(true)
                }.pickerStyle(.segmented).labelsHidden().disabled(busy)
                if reset { resetContent } else { restoreContent }
                if reset || archive != nil {
                    Text("Type \(reset ? "RESET" : "RESTORE") to confirm. macOS will then ask you to authenticate.")
                        .font(.ui(12)).fixedSize(horizontal: false, vertical: true)
                    TextField(reset ? "RESET" : "RESTORE", text: $confirmation).disabled(busy)
                }
                if let error { Text(error).font(.ui(11)).foregroundStyle(.red).fixedSize(horizontal: false, vertical: true) }
                HStack {
                    if busy { ProgressView().controlSize(.small); Text(reading ? "Reading archive…" : "Applying recovery…").font(.ui(11)) }
                    Spacer()
                    Button("Cancel") { dismiss() }.keyboardShortcut(.cancelAction).disabled(busy)
                    Button(reset ? "Reset and start new vault" : "Restore archive", role: .destructive) { apply() }
                        .disabled(busy || (!reset && archive == nil) || confirmation != (reset ? "RESET" : "RESTORE"))
                }
            }
        }
        .font(.ui(12)).padding(22).frame(width: 510)
        .interactiveDismissDisabled(busy)
        .onAppear { archiveURL = model.recoveryArchiveURL }
        .onDisappear { passphrase = ""; archive = nil; model.recoveryArchiveURL = nil }
        .onChange(of: reset) { _, _ in confirmation = ""; error = nil; archive = nil; passphrase = "" }
    }

    private var resetContent: some View {
        VStack(alignment: .leading, spacing: 10) {
            Text("This erases Vault’s master key and creates a new, empty vault.").font(.ui(13, .semibold))
            Text("Existing accounts, history, attachments and encrypted backups will no longer open with the new key, including backups stored elsewhere. Use this only after exporting or when those files cannot be recovered.")
            Text("Local Vault files and account drop folders are moved to dated recovery folders. Passphrase-protected .vaultexport archives remain usable.")
        }.fixedSize(horizontal: false, vertical: true)
    }

    private var restoreContent: some View {
        VStack(alignment: .leading, spacing: 10) {
            Text("Restore replaces the active vault with the accounts and attachments included in one .vaultexport archive. Previous local files and account drop folders are kept in dated recovery folders.")
                .fixedSize(horizontal: false, vertical: true)
            HStack {
                Text(archiveURL?.lastPathComponent ?? "Choose a .vaultexport file").lineLimit(1).truncationMode(.middle)
                Spacer()
                Button("Choose…") { choose() }.disabled(busy)
            }
            if let archive {
                Text("\(archive.document.accounts.count) accounts · \(archive.attachments.count) attachments").font(.ui(13, .semibold))
                Text("Exported \(archive.exportedAt.formatted(date: .abbreviated, time: .shortened))").foregroundStyle(.secondary)
                Text("History, pending setups, browser sessions and proxy settings are not included in this archive format. Restored accounts use direct connections until you configure Network settings.")
                    .font(.ui(11)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
            } else {
                SecureField("Archive passphrase", text: $passphrase).disabled(busy)
                Button("Read archive") { readArchive() }.disabled(busy || archiveURL == nil || passphrase.isEmpty)
            }
        }
    }

    private func choose() {
        let panel = NSOpenPanel()
        panel.title = "Restore Vault archive"
        panel.canChooseFiles = true; panel.canChooseDirectories = false; panel.allowsMultipleSelection = false
        panel.allowedContentTypes = [UTType(filenameExtension: "vaultexport") ?? .data]
        guard panel.runModal() == .OK, let url = panel.url else { return }
        archiveURL = url; archive = nil; confirmation = ""; passphrase = ""; error = nil
    }

    private func readArchive() {
        guard let url = archiveURL, !busy else { return }
        let phrase = passphrase
        passphrase = ""; reading = true; error = nil
        Task {
            defer { reading = false }
            do {
                archive = try await Task.detached(priority: .userInitiated) {
                    try ArchiveRestore.open(Data(contentsOf: url), passphrase: phrase)
                }.value
            } catch { self.error = error.localizedDescription }
        }
    }

    private func apply() {
        guard !busy else { return }
        error = nil
        Task {
            do {
                result = try await model.performRecovery(archive: reset ? nil : archive, confirmation: confirmation)
                archive = nil; passphrase = ""
            } catch { self.error = error.localizedDescription }
        }
    }
}
