import Foundation
import CryptoKit
import Security
import Darwin

/// A separate capability from read-only capture. The account is taken from the
/// issued grant, never from the currently selected row or a browser-supplied ID.
public final class BrowserCredentialGrants {
    public static let lifetime: TimeInterval = 8 * 3600
    private struct Grant { let accountID: UUID; let expires: TimeInterval }
    private var grants: [Data: Grant] = [:]
    private let pepper = SymmetricKey(size: .bits256)
    private let now: () -> TimeInterval
    public init(now: @escaping () -> TimeInterval = { ProcessInfo.processInfo.systemUptime }) { self.now = now }
    private func digest(_ token: String) -> Data { Data(HMAC<SHA256>.authenticationCode(for: Data(token.utf8), using: pepper)) }
    public func issue(accountID: UUID, lifetime: TimeInterval = BrowserCredentialGrants.lifetime) throws -> String {
        grants = grants.filter { $0.value.expires > now() && $0.value.accountID != accountID }
        guard grants.count < 512 else { throw AssistError.unavailable }
        var bytes = [UInt8](repeating: 0, count: 32)
        guard SecRandomCopyBytes(kSecRandomDefault, bytes.count, &bytes) == errSecSuccess else { throw AssistError.unavailable }
        let token = Data(bytes).base64EncodedString()
        grants[digest(token)] = Grant(accountID: accountID, expires: now() + lifetime)
        return token
    }
    public func accountID(for token: String) throws -> UUID {
        guard token.count == 44, let grant = grants[digest(token)], grant.expires > now() else { throw AssistError.denied }
        return grant.accountID
    }
    public func consume(_ token: String, accountID: UUID) throws {
        guard try self.accountID(for: token) == accountID else { throw AssistError.denied }
        grants.removeValue(forKey: digest(token))
    }
    public func revoke(accountID: UUID) { grants = grants.filter { $0.value.accountID != accountID } }
    public func revokeAll() { grants.removeAll() }
}

public struct BrowserNativeConfiguration: Codable {
    public static let hostName = "local.vault.browser"
    public var socketPath: String
    public var token: String
    public var extensionOrigin: String
    public init(socketPath: String, token: String, extensionOrigin: String) {
        self.socketPath = socketPath; self.token = token; self.extensionOrigin = extensionOrigin
    }
}

public enum BrowserNativeInstallation {
    public static func install(profile: URL, helperSource: URL, configuration: BrowserNativeConfiguration) throws {
        guard FileManager.default.isExecutableFile(atPath: helperSource.path) else { throw AssistError.unavailable }
        let directory = profile.appendingPathComponent("NativeMessagingHosts", isDirectory: true)
        try AccountBrowser.createProfile(directory)
        let helper = directory.appendingPathComponent("VaultBrowserBridge")
        try Data(contentsOf: helperSource).write(to: helper, options: .atomic)
        try FileManager.default.setAttributes([.posixPermissions: 0o700], ofItemAtPath: helper.path)
        let configURL = directory.appendingPathComponent("binding.json")
        try JSONEncoder().encode(configuration).write(to: configURL, options: .atomic)
        try FileManager.default.setAttributes([.posixPermissions: 0o600], ofItemAtPath: configURL.path)
        let manifest: [String: Any] = ["name": BrowserNativeConfiguration.hostName, "description": "Vault account password manager",
            "path": helper.path, "type": "stdio", "allowed_origins": [configuration.extensionOrigin + "/"]]
        try JSONSerialization.data(withJSONObject: manifest, options: [.sortedKeys]).write(to: directory.appendingPathComponent(BrowserNativeConfiguration.hostName + ".json"), options: .atomic)
    }
}

/// Bounded, little-endian frames are used both on Chromium's stdio pipe and on
/// the private Unix socket. No secrets are put in URLs, argv, logs, or HTTP.
public enum BrowserNativeFrame {
    public static let maximumBytes = 65_536
    public static func encode(_ data: Data) throws -> Data {
        guard !data.isEmpty, data.count <= maximumBytes else { throw AssistError.denied }
        var length = UInt32(data.count).littleEndian
        return withUnsafeBytes(of: &length) { Data($0) } + data
    }
    public static func decode(_ data: Data) throws -> Data? {
        guard data.count <= maximumBytes + 4 else { throw AssistError.denied }
        guard data.count >= 4 else { return nil }
        let length = Int(data.withUnsafeBytes { UInt32(littleEndian: $0.loadUnaligned(as: UInt32.self)) })
        guard length > 0, length <= maximumBytes, data.count <= length + 4 else { throw AssistError.denied }
        return data.count == length + 4 ? Data(data.dropFirst(4)) : nil
    }
    public static func read(from handle: FileHandle) throws -> Data {
        var buffer = Data()
        while true {
            let remaining: Int
            if buffer.count < 4 { remaining = 4 - buffer.count }
            else {
                let length = Int(buffer.withUnsafeBytes { UInt32(littleEndian: $0.loadUnaligned(as: UInt32.self)) })
                guard length > 0, length <= maximumBytes else { throw AssistError.denied }
                remaining = length + 4 - buffer.count
            }
            guard let next = try handle.read(upToCount: remaining), !next.isEmpty else { throw AssistError.unavailable }
            buffer.append(next)
            if let message = try decode(buffer) { return message }
        }
    }
    public static func connect(path: String) throws -> FileHandle {
        let fd = Darwin.socket(AF_UNIX, SOCK_STREAM, 0)
        guard fd >= 0 else { throw AssistError.unavailable }
        do {
            var address = sockaddr_un()
            address.sun_family = sa_family_t(AF_UNIX)
            let bytes = Array(path.utf8) + [0]
            guard bytes.count <= MemoryLayout.size(ofValue: address.sun_path) else { throw AssistError.denied }
            withUnsafeMutableBytes(of: &address.sun_path) { $0.copyBytes(from: bytes) }
            address.sun_len = UInt8(MemoryLayout<sockaddr_un>.size)
            let connected = withUnsafePointer(to: &address) {
                $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { Darwin.connect(fd, $0, socklen_t(MemoryLayout<sockaddr_un>.size)) }
            }
            guard connected == 0 else { throw AssistError.unavailable }
            var uid: uid_t = 0, gid: gid_t = 0
            guard getpeereid(fd, &uid, &gid) == 0, uid == getuid() else { throw AssistError.denied }
            var timeout = timeval(tv_sec: 4, tv_usec: 0), noSignal: Int32 = 1
            setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &timeout, socklen_t(MemoryLayout<timeval>.size))
            setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &timeout, socklen_t(MemoryLayout<timeval>.size))
            setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &noSignal, socklen_t(MemoryLayout<Int32>.size))
            return FileHandle(fileDescriptor: fd, closeOnDealloc: true)
        } catch { Darwin.close(fd); throw error }
    }
}
