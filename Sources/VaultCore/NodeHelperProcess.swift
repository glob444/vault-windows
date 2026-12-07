import Foundation
import Darwin

/// A bounded, private pipe to a sandboxed helper. The relay alone can use the
/// account's network route; helpers never receive proxy credentials.
@MainActor
public final class NodeHelperProcess {
    public enum Failure: Error { case unavailable, invalidRequest, closed }
    private let process = Process()
    private let input = Pipe()
    private let output = Pipe()
    private let relay: BrowserProxy
    private let profile: URL
    private var reader: Task<Void, Never>?
    private var deadline: Task<Void, Never>?
    private var active = true
    private let receive: (Data) -> Void
    private let stopped: () -> Void
    public var isRunning: Bool { process.isRunning }
    public var relayPort: UInt16 { relay.port }
    public var destinationAudit: [String]? { relay.destinationAudit }
    /// Longest allowed run: a 40-expander backpack batch.
    public static let maxTimeout: TimeInterval = 1300

    public init(runtime: URL, script: URL, proxyEndpoint: ProxyEndpoint? = nil,
                timeout: TimeInterval = 100, auditDestinations: Bool = false, receive: @escaping (Data) -> Void,
                stopped: @escaping () -> Void) throws {
        guard timeout > 0, timeout.isFinite, timeout <= Self.maxTimeout,
              FileManager.default.isExecutableFile(atPath: "/usr/bin/sandbox-exec") else { throw Failure.unavailable }
        let runtime = runtime.resolvingSymlinksInPath(), script = script.resolvingSymlinksInPath()
        self.receive = receive; self.stopped = stopped
        relay = try BrowserProxy(endpoint: proxyEndpoint, allowedHosts: BrowserProxy.steamAllowedHosts)
        if auditDestinations { relay.enableDestinationAudit() }
        profile = FileManager.default.temporaryDirectory.appendingPathComponent("vault-helper-" + UUID().uuidString + ".sb")
        do {
            let contents = try Self.sandboxProfile(runtime: runtime, directory: script.deletingLastPathComponent(), port: relay.port)
            try Data(contents.utf8).write(to: profile, options: .withoutOverwriting)
            try FileManager.default.setAttributes([.posixPermissions: 0o600], ofItemAtPath: profile.path)
            process.executableURL = URL(fileURLWithPath: "/usr/bin/sandbox-exec")
            process.arguments = ["-f", profile.path, runtime.path, script.path]
            process.currentDirectoryURL = script.deletingLastPathComponent()
            process.environment = [:]
            process.standardInput = input; process.standardOutput = output; process.standardError = FileHandle.nullDevice
            // A helper that stops reading must never block the app's main thread.
            let fd = input.fileHandleForWriting.fileDescriptor
            guard fcntl(fd, F_SETFL, fcntl(fd, F_GETFL) | O_NONBLOCK) != -1,
                  fcntl(fd, F_SETNOSIGPIPE, 1) != -1 else { throw Failure.unavailable }
            try process.run()
            try? input.fileHandleForReading.close()
            try? output.fileHandleForWriting.close()
        } catch {
            relay.stop()
            try? FileManager.default.removeItem(at: profile)
            throw Failure.unavailable
        }
        let stream = output.fileHandleForReading
        reader = Task.detached(priority: .utility) { [weak self] in
            var pending = Data()
            defer { pending.resetBytes(in: 0..<pending.count) }
            while !Task.isCancelled {
                var chunk = Data(count: 4096)
                let count = chunk.withUnsafeMutableBytes { bytes in
                    Darwin.read(stream.fileDescriptor, bytes.baseAddress!, bytes.count)
                }
                if count < 0 && errno == EINTR { continue }
                guard count > 0 else { break }
                // POSIX read returns available pipe bytes. FileHandle's
                // length read can wait for a full buffer or EOF and stall
                // a helper that is waiting for the app's next command.
                pending.append(chunk.prefix(count))
                chunk.resetBytes(in: 0..<chunk.count)
                guard pending.count <= 65536 else { break }
                while let end = pending.firstIndex(of: 10) {
                    var line = Data(pending[..<end])
                    pending.resetBytes(in: pending.startIndex...end)
                    pending.removeSubrange(...end)
                    await self?.deliver(line)
                    line.resetBytes(in: 0..<line.count)
                }
            }
            await self?.ended()
        }
        deadline = Task { [weak self] in
            try? await Task.sleep(for: .seconds(timeout))
            guard !Task.isCancelled else { return }
            self?.ended()
        }
    }

    public func send(_ object: [String: Any]) throws {
        guard active else { throw Failure.closed }
        var object = object
        object["relayPort"] = relay.port
        var data = try JSONSerialization.data(withJSONObject: object)
        defer { data.resetBytes(in: 0..<data.count) }
        guard data.count < 32768 else { throw Failure.invalidRequest }
        data.append(10)
        do {
            try data.withUnsafeBytes { bytes in
                var offset = 0
                while offset < bytes.count {
                    let count = Darwin.write(input.fileHandleForWriting.fileDescriptor,
                                             bytes.baseAddress!.advanced(by: offset), bytes.count - offset)
                    if count < 0 && errno == EINTR { continue }
                    guard count > 0 else { throw Failure.closed }
                    offset += count
                }
            }
        } catch { cancel(); throw Failure.closed }
    }

    public func cancel() {
        guard active else { return }
        active = false
        deadline?.cancel(); reader?.cancel()
        relay.stop()
        try? input.fileHandleForWriting.close()
        Self.stop(process, profile: profile)
    }
    private func deliver(_ data: Data) {
        // Output proves sandbox-exec already consumed the profile; removing it
        // immediately after Process.run would race the child's file open.
        try? FileManager.default.removeItem(at: profile)
        if active { receive(data) }
    }
    private func ended() {
        guard active else { return }
        cancel(); stopped()
    }
    deinit {
        deadline?.cancel(); reader?.cancel(); relay.stop()
        try? input.fileHandleForWriting.close()
        Self.stop(process, profile: profile)
    }
    nonisolated private static func stop(_ process: Process, profile: URL) {
        if process.isRunning { process.terminate() }
        DispatchQueue.global(qos: .utility).asyncAfter(deadline: .now() + 1) {
            if process.isRunning { kill(process.processIdentifier, SIGKILL) }
            try? FileManager.default.removeItem(at: profile)
        }
    }
    private static func sandboxProfile(runtime: URL, directory: URL, port: UInt16) throws -> String {
        func quote(_ path: String) throws -> String {
            guard !path.utf8.contains(0), !path.contains("\n"), !path.contains("\r") else { throw Failure.unavailable }
            return "\"" + path.replacingOccurrences(of: "\\", with: "\\\\").replacingOccurrences(of: "\"", with: "\\\"") + "\""
        }
        func canonical(_ url: URL) throws -> String {
            // Foundation shortens /private/var to /var on macOS, while Seatbelt
            // matches the kernel's real path. Resolve it with realpath instead.
            guard let pointer = realpath(url.path, nil) else { throw Failure.unavailable }
            defer { free(pointer) }
            return String(cString: pointer)
        }
        let node = try quote(canonical(runtime)), folder = try quote(canonical(directory))
        return """
        (version 1)
        (deny default)
        (import "system.sb")
        (allow process-exec (literal \(node)))
        (allow file-read* (literal \(node)) (subpath \(folder)) (subpath "/usr/lib") (subpath "/System/Library") (literal "/dev/null") (literal "/dev/urandom") (literal "/dev/random"))
        (allow file-read-metadata)
        (allow sysctl-read)
        (allow mach-lookup (global-name "com.apple.system.logger") (global-name "com.apple.system.notification_center"))
        (allow network-outbound (remote ip "localhost:\(port)"))
        (deny network-inbound)
        (deny file-write*)
        """
    }
}
