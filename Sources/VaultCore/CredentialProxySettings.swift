import Foundation

/// Public route metadata is separate from independently owned proxy credentials.
public final class CredentialProxyEndpoint: @unchecked Sendable, CustomStringConvertible, CustomReflectable {
    public let kind: ProxyEndpoint.Kind
    public let host: String
    public let port: UInt16
    let address: String
    private let mutex = NSLock()
    private var erased = false
    let username: CredentialBytes
    let password: CredentialBytes

    public init(kind: ProxyEndpoint.Kind, host: String, port: UInt16,
                username: CredentialBytes? = nil, password: CredentialBytes? = nil) throws {
        var metadata = ProxyEndpoint(); metadata.kind = kind; metadata.host = host; metadata.port = String(port)
        address = try metadata.validatedURL()
        self.kind = kind; self.host = host; self.port = port
        self.username = username?.independentCopy() ?? CredentialBytes(copying: Data())
        self.password = password?.independentCopy() ?? CredentialBytes(copying: Data())
        guard self.username.count <= 255, self.password.count <= 255,
              self.username.withBytes({ !$0.contains(0) && !$0.contains(58) }),
              self.password.withBytes({ !$0.contains(0) }),
              self.password.count == 0 || self.username.count > 0 else { throw ProxyError.invalidEndpoint }
    }
    func independentCopy() throws -> CredentialProxyEndpoint {
        mutex.lock(); defer { mutex.unlock() }
        guard !erased else { throw CredentialHTTPError.erased }
        return try CredentialProxyEndpoint(kind: kind, host: host, port: port, username: username, password: password)
    }
    public func zeroize() {
        mutex.lock(); defer { mutex.unlock() }
        erased = true; username.zeroize(); password.zeroize()
    }
    deinit { zeroize() }
    public var description: String { "<CredentialProxyEndpoint: redacted>" }
    public var customMirror: Mirror { Mirror(self, children: [:]) }
}

public enum CredentialAccountProxyRule: Sendable {
    case inherit, direct, custom(CredentialProxyEndpoint)
}

/// Mirrors ProxySettings routing, with no Codable or String credential boundary.
public struct CredentialProxySettings: Sendable {
    public var enabled = false
    public var endpoint: CredentialProxyEndpoint?
    public var accounts: [UUID: CredentialAccountProxyRule] = [:]
    public init() {}
    public func route(for id: UUID?) throws -> CredentialProxyEndpoint? {
        if let id {
            switch accounts[id] ?? .inherit {
            case .direct: return nil
            case .custom(let endpoint): return endpoint
            case .inherit: break
            }
        } else if !enabled && accounts.values.contains(where: { if case .custom = $0 { return true }; return false }) {
            throw ProxyError.sharedTrafficBlocked
        }
        guard enabled else { return nil }
        guard let endpoint else { throw ProxyError.invalidEndpoint }
        return endpoint
    }
    func independentCopy() throws -> CredentialProxySettings {
        var result = CredentialProxySettings()
        do {
            result.enabled = enabled; result.endpoint = try endpoint?.independentCopy()
            for (id, rule) in accounts {
                switch rule {
                case .inherit: result.accounts[id] = .inherit
                case .direct: result.accounts[id] = .direct
                case .custom(let endpoint): result.accounts[id] = .custom(try endpoint.independentCopy())
                }
            }
            return result
        } catch { result.zeroize(); throw error }
    }
    func zeroize() {
        endpoint?.zeroize()
        for rule in accounts.values { if case .custom(let endpoint) = rule { endpoint.zeroize() } }
    }
}
