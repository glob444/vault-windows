import Foundation
import CryptoKit
import Darwin

/// Filesystem changes for explicitly confirmed recovery. Old local files are
/// retained outside the active store; they are never fed into backup rotation.
public struct VaultRecovery {
    public let store: VaultStore
    public let accountsDirectory: URL
    var move: (URL, URL, Bool) throws -> Void = { source, destination, swap in
        let flags = UInt32(swap ? RENAME_SWAP : RENAME_EXCL)
        guard renameatx_np(AT_FDCWD, source.path, AT_FDCWD, destination.path, flags) == 0 else {
            throw POSIXError(POSIXErrorCode(rawValue: errno) ?? .EIO)
        }
    }
    var synchronize: (URL) throws -> Void = { directory in
        let fd = Darwin.open(directory.path, O_RDONLY | O_CLOEXEC)
        guard fd >= 0 else { throw POSIXError(POSIXErrorCode(rawValue: errno) ?? .EIO) }
        defer { Darwin.close(fd) }
        try AtomicFileWriter.flush(fd)
    }
    var makeStore: (URL) -> VaultStore = { VaultStore(directory: $0) }

    public init(store: VaultStore, accountsDirectory: URL) {
        self.store = store; self.accountsDirectory = accountsDirectory
    }

    public struct Result: Sendable {
        public let preservedDirectories: [URL]
    }

    /// Reuse a surviving readable key; create and verify one only if it is
    /// missing. An archive recovery never deletes a surviving master key.
    public func restore(_ archive: ArchiveRestore,
                        loadKey: () throws -> (SymmetricKey, KeyProtection)?,
                        createKey: () throws -> (SymmetricKey, KeyProtection)) throws -> Result {
        let material: (SymmetricKey, KeyProtection)
        if let existing = try loadKey() { material = existing }
        else {
            let created = try createKey()
            guard let saved = try loadKey(), saved.0 == created.0, saved.1 == created.1 else {
                throw VaultStorageError.keyNotSaved
            }
            material = saved
        }
        guard material.0.bitCount == 256 else { throw VaultStorageError.invalidKey }
        let staged = recoveryURL(for: store.directory)
        var preserveStage = false
        defer { if !preserveStage { try? FileManager.default.removeItem(at: staged) } }
        try archive.save(to: makeStore(staged), key: material.0)
        let hasStore = try directoryExists(store.directory)
        let inbox = try moveAside(accountsDirectory)
        var installed = false
        do {
            try move(staged, store.directory, hasStore)
            installed = true
            try synchronize(store.directory.deletingLastPathComponent())
            try archive.verify(in: store, key: material.0)
            preserveStage = hasStore // after the exchange, this is the OLD vault
            return Result(preservedDirectories: (hasStore ? [staged] : []) + (inbox.map { [$0] } ?? []))
        } catch {
            let originalError = error
            do {
                if installed {
                    if hasStore { try move(staged, store.directory, true) }
                    else { try move(store.directory, staged, false) }
                    try synchronize(store.directory.deletingLastPathComponent())
                }
                if let inbox { try move(inbox, accountsDirectory, false); try synchronize(accountsDirectory.deletingLastPathComponent()) }
            } catch {
                preserveStage = true
                throw VaultRecoveryError.recoveryFailed
            }
            throw originalError
        }
    }

    /// Destructive only with respect to the old Keychain key. This is called
    /// after typed confirmation and fresh owner authentication in VaultModel.
    /// Files and inboxes remain in dated folders even if initialization fails.
    public func reset(loadKey: () throws -> (SymmetricKey, KeyProtection)?,
                      createKey: () throws -> (SymmetricKey, KeyProtection),
                      deleteKey: () throws -> Void) throws -> Result {
        var moved: [(original: URL, saved: URL)] = []
        do {
            for original in [store.directory, accountsDirectory] {
                if let saved = try moveAside(original) { moved.append((original, saved)) }
            }
            try deleteKey()
            guard try loadKey() == nil else { throw VaultRecoveryError.keyNotDeleted }
        } catch {
            let originalError = error
            do {
                for item in moved.reversed() {
                    try move(item.saved, item.original, false)
                    try synchronize(item.original.deletingLastPathComponent())
                }
            } catch { throw VaultRecoveryError.recoveryFailed }
            throw originalError
        }
        // A failed creation remains recoverable through this same reset action.
        // Do not put files encrypted with the erased key into the new store.
        _ = try VaultStorage(store: makeStore(store.directory)).open(loadKey: loadKey, createKey: createKey)
        return Result(preservedDirectories: moved.map(\.saved))
    }

    private func moveAside(_ source: URL) throws -> URL? {
        guard try directoryExists(source) else { return nil }
        let saved = recoveryURL(for: source)
        try move(source, saved, false)
        do { try synchronize(source.deletingLastPathComponent()) }
        catch {
            do { try move(saved, source, false) }
            catch { throw VaultRecoveryError.recoveryFailed }
            throw error
        }
        return saved
    }

    private func directoryExists(_ url: URL) throws -> Bool {
        do {
            let values = try url.resourceValues(forKeys: [.isDirectoryKey, .isSymbolicLinkKey])
            guard values.isDirectory == true, values.isSymbolicLink != true else {
                throw CocoaError(.fileReadUnsupportedScheme)
            }
            return true
        } catch CocoaError.fileReadNoSuchFile { return false }
    }

    private func recoveryURL(for source: URL) -> URL {
        let stamp = ISO8601DateFormatter().string(from: Date()).replacingOccurrences(of: ":", with: "-")
        return source.deletingLastPathComponent().appendingPathComponent(
            "\(source.lastPathComponent) Before Recovery \(stamp) \(UUID().uuidString)", isDirectory: true)
    }
}
