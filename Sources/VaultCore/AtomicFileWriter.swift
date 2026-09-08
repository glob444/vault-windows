import Foundation
import Darwin

/// Stages only encrypted bytes, flushes and verifies them, then atomically
/// installs them. A hard link retains the old inode until final verification.
struct AtomicFileWriter: Sendable {
    var synchronize: @Sendable (Int32) throws -> Void = { try AtomicFileWriter.flush($0) }
    var read: @Sendable (URL) throws -> Data = { try Data(contentsOf: $0, options: .uncached) }

    func write(_ data: Data, to url: URL) throws {
        let fm = FileManager.default
        let directory = url.deletingLastPathComponent()
        try fm.createDirectory(at: directory, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
        let token = UUID().uuidString
        let staged = directory.appendingPathComponent(".\(url.lastPathComponent).\(token).tmp")
        let previous = directory.appendingPathComponent(".\(url.lastPathComponent).\(token).rollback")
        let descriptor = Darwin.open(staged.path, O_WRONLY | O_CREAT | O_EXCL | O_CLOEXEC, 0o600)
        guard descriptor >= 0 else { throw Self.posixError() }
        defer { Darwin.close(descriptor); try? fm.removeItem(at: staged) }
        let directoryDescriptor = Darwin.open(directory.path, O_RDONLY | O_CLOEXEC)
        guard directoryDescriptor >= 0 else { throw Self.posixError() }
        defer { Darwin.close(directoryDescriptor) }

        try data.withUnsafeBytes { bytes in
            var offset = 0
            while offset < bytes.count {
                let count = Darwin.write(descriptor, bytes.baseAddress!.advanced(by: offset), bytes.count - offset)
                if count < 0 && errno == EINTR { continue }
                guard count > 0 else { throw Self.posixError() }
                offset += count
            }
        }
        try synchronize(descriptor)
        guard try read(staged) == data else { throw VaultStoreError.writeVerificationFailed }

        let hasPrevious: Bool
        if Darwin.link(url.path, previous.path) == 0 {
            hasPrevious = true
        } else if errno == ENOENT {
            hasPrevious = false
        } else {
            throw Self.posixError()
        }
        var keepRecoveryFile = false
        defer { if !keepRecoveryFile { try? fm.removeItem(at: previous) } }
        // Persist the recovery link before replacing the destination.
        try synchronize(directoryDescriptor)
        guard Darwin.rename(staged.path, url.path) == 0 else { throw Self.posixError() }
        do {
            try synchronize(directoryDescriptor)
            guard try read(url) == data else { throw VaultStoreError.writeVerificationFailed }
        } catch {
            let saveError = error
            let restored = hasPrevious
                ? Darwin.rename(previous.path, url.path) == 0
                : Darwin.unlink(url.path) == 0
            guard restored else {
                keepRecoveryFile = true
                throw VaultStoreError.writeRecoveryFailed
            }
            // Use the real flush for rollback even when tests inject a failed
            // save flush. A rollback error must never be reported as success.
            do { try Self.flush(directoryDescriptor) }
            catch { throw VaultStoreError.writeRecoveryFailed }
            throw saveError
        }
    }

    static func flush(_ descriptor: Int32) throws {
        // fsync alone may leave data in the drive's volatile write cache.
        while Darwin.fsync(descriptor) != 0 {
            guard errno == EINTR else { throw posixError() }
        }
        while Darwin.fcntl(descriptor, F_FULLFSYNC) != 0 {
            if errno == EINTR { continue }
            // Some filesystems do not offer a hardware-cache flush. fsync has
            // still completed; actual I/O failures must propagate to the caller.
            if errno == ENOTSUP || errno == EINVAL || errno == ENOSYS { return }
            throw posixError()
        }
    }

    private static func posixError() -> Error {
        POSIXError(POSIXErrorCode(rawValue: errno) ?? .EIO)
    }
}
