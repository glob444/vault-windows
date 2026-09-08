import Foundation
import AppKit
import CoreServices
import VaultCore

/// Per-account drop folders: ~/Vault Accounts/<login>/.
///
/// The folder is an inbox, not a second copy of the vault. Vault watches the
/// tree and pulls anything placed in an account's folder into the encrypted
/// store: a maFile becomes the Guard secrets, text files become fields, images
/// and everything else become attachments. Once a file is safely inside, the
/// plaintext original is removed so secrets do not linger on disk. A new folder
/// with files in it becomes a new account named after the folder.
extension VaultModel {
    static var accountsRoot: URL {
        FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent("Vault Accounts", isDirectory: true)
    }

    /// Only stable account identifiers name inboxes; display names are not identities.
    static func folderName(for account: Account) -> String {
        let candidates = [account.login, account.steamID ?? ""]
        let fallback = "account-\(account.id.uuidString)"
        guard let raw = candidates.first(where: { !$0.trimmingCharacters(in: .whitespaces).isEmpty }) else { return fallback }
        let bad = CharacterSet(charactersIn: "/:\\").union(.newlines).union(.controlCharacters)
        var name = raw.components(separatedBy: bad).joined(separator: "-").trimmingCharacters(in: .whitespaces)
        while name.hasPrefix(".") { name.removeFirst() }
        return name.isEmpty ? fallback : name
    }

    func folder(for account: Account) -> URL {
        accountsDirectory.appendingPathComponent(Self.folderName(for: account), isDirectory: true)
    }

    func accountsMatchingFolder(_ name: String) -> [Account] {
        accounts.filter {
            Self.folderName(for: $0).caseInsensitiveCompare(name) == .orderedSame ||
            (!$0.login.isEmpty && $0.login.caseInsensitiveCompare(name) == .orderedSame) || $0.steamID == name
        }
    }

    /// Called only after the renamed account has been persisted successfully.
    func moveFolderAfterLoginChange(from old: Account, to new: Account) {
        let source = folder(for: old), destination = folder(for: new)
        let fm = FileManager.default
        guard source != destination, fm.fileExists(atPath: source.path) else { return }
        guard accountsMatchingFolder(source.lastPathComponent).allSatisfy({ $0.id == new.id }),
              accountsMatchingFolder(destination.lastPathComponent).allSatisfy({ $0.id == new.id }) else {
            statusMessage = "Kept \(source.lastPathComponent)'s folder: another account also matches this folder name."
            return
        }
        do {
            let values = try source.resourceValues(forKeys: [.isDirectoryKey, .isSymbolicLinkKey])
            guard values.isDirectory == true, values.isSymbolicLink != true else { return }
            if try fm.contentsOfDirectory(atPath: source.path).isEmpty {
                try fm.removeItem(at: source)
            } else if !fm.fileExists(atPath: destination.path) {
                try fm.moveItem(at: source, to: destination)
            } else {
                statusMessage = "Kept \(source.lastPathComponent)'s files: \(destination.lastPathComponent)'s folder already exists."
                return
            }
            failedFolderFiles = failedFolderFiles.filter { !$0.hasPrefix(source.path + "/") && !$0.hasPrefix(destination.path + "/") }
        } catch {
            statusMessage = "Could not move \(source.lastPathComponent)'s folder: \(error.localizedDescription)"
        }
    }

    func openFolder(for account: Account) {
        let url = folder(for: account)
        do {
            try FileManager.default.createDirectory(at: url, withIntermediateDirectories: true)
            startFolderWatcher()
            NSWorkspace.shared.open(url)
        } catch { errorMessage = "Could not create \(url.path): \(error.localizedDescription)" }
    }

    func openAccountsFolder() {
        do {
            try FileManager.default.createDirectory(at: accountsDirectory, withIntermediateDirectories: true)
            createMissingFolders()
            startFolderWatcher()
            NSWorkspace.shared.open(accountsDirectory)
        } catch { errorMessage = error.localizedDescription }
    }

    /// Every active account gets a folder once the root exists.
    private func createMissingFolders() {
        for a in accounts where !a.archived {
            try? FileManager.default.createDirectory(at: folder(for: a), withIntermediateDirectories: true)
        }
    }

    // MARK: Watching

    func startFolderWatcher() {
        guard unlocked, folderWatcher == nil else { return }
        guard FileManager.default.fileExists(atPath: accountsDirectory.path) else { return }
        createMissingFolders()
        folderWatcher = FolderWatcher(path: accountsDirectory.path) { [weak self] in self?.scheduleFolderScan() }
        scheduleFolderScan(after: 0.5)   // anything dropped while Vault was locked
    }

    func stopFolderWatcher() {
        folderWatcher = nil
        folderScanTask?.cancel()
        folderScanTask = nil
    }

    /// Debounced: Finder writes a pasted file in several steps.
    func scheduleFolderScan(after delay: Double = 1.5) {
        folderScanTask?.cancel()
        folderScanTask = Task { @MainActor [weak self] in
            try? await Task.sleep(for: .seconds(delay))
            guard !Task.isCancelled else { return }
            self?.scanAccountFolders()
        }
    }

    func scanAccountFolders() {
        guard unlocked, document != nil else { return }
        let fm = FileManager.default
        let dirKeys: Set<URLResourceKey> = [.isDirectoryKey, .contentModificationDateKey]
        guard let dirs = try? fm.contentsOfDirectory(at: accountsDirectory, includingPropertiesForKeys: Array(dirKeys), options: [.skipsHiddenFiles]) else { return }
        var busy = false
        var lines: [String] = []
        for dir in dirs where (try? dir.resourceValues(forKeys: dirKeys))?.isDirectory == true {
            var files: [URL] = []
            guard let it = fm.enumerator(at: dir, includingPropertiesForKeys: Array(dirKeys), options: [.skipsHiddenFiles, .skipsPackageDescendants]) else { continue }
            for case let f as URL in it {
                let rv = try? f.resourceValues(forKeys: dirKeys)
                if rv?.isDirectory == true { continue }
                if let m = rv?.contentModificationDate, Date().timeIntervalSince(m) < 2 { busy = true; continue }   // still being written
                if failedFolderFiles.contains(f.path) { continue }
                files.append(f)
            }
            guard !files.isEmpty else { continue }
            let name = dir.lastPathComponent
            let matches = accountsMatchingFolder(name)
            if matches.isEmpty, deletedEntries.contains(where: { entry in
                guard let account = entry.before else { return false }
                return Self.folderName(for: account).caseInsensitiveCompare(name) == .orderedSame || account.steamID == name
            }) {
                failedFolderFiles.formUnion(files.map(\.path))
                lines.append("Kept \(files.map(\.lastPathComponent).joined(separator: ", ")) in \(name)'s folder: restore the deleted account before importing its files.")
                continue
            }
            guard matches.count <= 1 else {
                failedFolderFiles.formUnion(files.map(\.path))
                lines.append("Skipped \(files.map(\.lastPathComponent).joined(separator: ", ")) in \(name)'s folder: multiple accounts match this folder; rename their logins first.")
                continue
            }
            if let line = absorb(files: files.sorted { $0.path < $1.path }, folderName: name, into: matches.first) { lines.append(line) }
        }
        if busy { scheduleFolderScan(after: 2) }
        if !lines.isEmpty {
            statusMessage = lines.joined(separator: "; ")
        }
    }

    /// Pulls each file into the encrypted store before removing its original.
    /// Kept files are reported and excluded from automatic retries this session.
    @discardableResult
    func absorb(files: [URL], folderName: String, into target: Account?) -> String? {
        guard document != nil, let key else { return nil }
        let fm = FileManager.default
        var accountID = target?.id
        var hasIdentifiedLogin = target != nil
        var consumed = 0
        var kept: [String] = []

        func keep(_ file: URL, because reason: String) {
            failedFolderFiles.insert(file.path)
            kept.append("Skipped \(file.lastPathComponent) in \(folderName)'s folder: \(reason)")
        }

        for file in files {
            guard flushAllHistory() else {
                keep(file, because: "could not save pending account history")
                continue
            }
            guard let data = try? Data(contentsOf: file) else {
                keep(file, because: "could not read the file")
                continue
            }
            guard var doc = document else { break }
            let beforeImport = doc
            let index = accountID.flatMap { id in doc.accounts.firstIndex { $0.id == id } }
            if accountID != nil && index == nil {
                keep(file, because: "the target account no longer exists")
                continue
            }
            var account = index.map { doc.accounts[$0] } ?? Account(
                displayName: folderName, login: folderName,
                groupID: doc.groups.first { $0.grantsEngineAccess }?.id,
                notes: "Created from folder \(folderName)"
            )
            let parsed = AccountImporter.parse(data, filename: file.lastPathComponent)
            if parsed.count > 1 {
                // Import each account normally, but keep the sheet: an aggregate
                // import count cannot prove every value in this file was saved.
                let summary = importFiles(at: [file])
                keep(file, because: "contains multiple accounts; \(summary.text); original kept")
                continue
            }
            var imported = ImportedAccount(login: account.login)
            var attachments: [Attachment] = []
            if let one = parsed.first {
                if hasIdentifiedLogin, !one.login.isEmpty,
                   one.login.caseInsensitiveCompare(account.login) != .orderedSame {
                    let owner = doc.accounts.first { $0.login.caseInsensitiveCompare(one.login) == .orderedSame }
                    let hint = owner.map { "; move it to \($0.displayName)'s folder (\(Self.folderName(for: $0)))" } ?? ""
                    keep(file, because: "it belongs to \(one.login)\(hint)")
                    continue
                }
                if let existingID = account.steamID, let importedID = one.steamID, existingID != importedID {
                    keep(file, because: "its SteamID does not match \(account.login)")
                    continue
                }
                if !hasIdentifiedLogin, !one.login.isEmpty {
                    account.login = one.login
                }
                imported = one
            } else if let value = AccountImporter.loneValue(in: data) {
                imported.addField(AccountImporter.prettyLabel(file.deletingPathExtension().lastPathComponent), value)
            } else {
                if account.attachments.contains(where: { $0.filename == file.lastPathComponent && $0.byteCount == data.count }) {
                    keep(file, because: "already have an attachment with that name and size")
                    continue
                }
                let attachment = Attachment(filename: file.lastPathComponent, label: file.deletingPathExtension().lastPathComponent, byteCount: data.count)
                do {
                    try store.saveAttachment(data, id: attachment.id, key: key)
                    attachments.append(attachment)
                } catch {
                    keep(file, because: "could not save the attachment: \(error.localizedDescription)")
                    continue
                }
            }
            if let conflict = loginConflict(account.login, excluding: account.id) {
                for attachment in attachments { try? store.deleteAttachment(id: attachment.id) }
                keep(file, because: "login \(account.login) already belongs to \(conflict.displayName); use that account's folder once its login is unique")
                continue
            }
            let changed = AccountMerge.fill(&account, from: imported, attachments: attachments)
            guard changed || (index == nil && !parsed.isEmpty) else {
                keep(file, because: "already have those values; existing values were preserved")
                continue
            }
            if let index { doc.accounts[index] = account } else { doc.accounts.append(account) }
            guard persist(doc, recording: importEntries(from: beforeImport, to: doc)) else {
                for attachment in attachments { try? store.deleteAttachment(id: attachment.id) }
                keep(file, because: "could not save the vault or its history: \(errorMessage ?? "save failed")")
                continue
            }
            accountID = account.id
            if let one = parsed.first, !one.login.isEmpty { hasIdentifiedLogin = true }
            guard AccountMerge.containsValues(from: imported, in: account) else {
                keep(file, because: "saved new values, but some values conflict with existing data; original kept")
                continue
            }
            // Finder or another process may have changed the source since it was read.
            guard (try? Data(contentsOf: file)) == data else {
                keep(file, because: "the file changed while being imported; original kept")
                continue
            }
            do {
                try fm.removeItem(at: file)
                consumed += 1
            } catch {
                keep(file, because: "saved in Vault, but could not remove the original: \(error.localizedDescription)")
                continue
            }
            var parent = file.deletingLastPathComponent()
            let accountDirectory = accountsDirectory.appendingPathComponent(folderName, isDirectory: true).standardizedFileURL
            while parent.standardizedFileURL != accountDirectory,
                  parent.path.hasPrefix(accountDirectory.path + "/"),
                  (try? fm.contentsOfDirectory(atPath: parent.path))?.isEmpty == true {
                try? fm.removeItem(at: parent)
                parent = parent.deletingLastPathComponent()
            }
        }
        guard consumed > 0 || !kept.isEmpty else { return nil }
        let line = "\(folderName): stored \(consumed) file\(consumed == 1 ? "" : "s"), kept \(kept.count)" +
            (kept.isEmpty ? "" : "; " + kept.joined(separator: "; "))
        statusMessage = line
        return line
    }

}

/// FSEvents wrapper: `onChange` runs on the main queue whenever anything under `path` changes.
final class FolderWatcher {
    private var stream: FSEventStreamRef?
    private let onChange: @MainActor () -> Void

    init?(path: String, onChange: @escaping @MainActor () -> Void) {
        self.onChange = onChange
        var ctx = FSEventStreamContext()
        ctx.info = Unmanaged.passUnretained(self).toOpaque()
        let callback: FSEventStreamCallback = { _, info, _, _, _, _ in
            guard let info else { return }
            let watcher = Unmanaged<FolderWatcher>.fromOpaque(info).takeUnretainedValue()
            MainActor.assumeIsolated { watcher.onChange() }
        }
        let flags = FSEventStreamCreateFlags(kFSEventStreamCreateFlagFileEvents | kFSEventStreamCreateFlagNoDefer)
        guard let s = FSEventStreamCreate(nil, callback, &ctx, [path] as CFArray,
                                          FSEventStreamEventId(kFSEventStreamEventIdSinceNow), 1.0, flags) else { return nil }
        stream = s
        FSEventStreamSetDispatchQueue(s, .main)
        FSEventStreamStart(s)
    }

    deinit {
        if let s = stream {
            FSEventStreamStop(s)
            FSEventStreamInvalidate(s)
            FSEventStreamRelease(s)
        }
    }
}
