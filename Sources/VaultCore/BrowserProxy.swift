import Foundation
import VaultTransport

/// Local SOCKS5 transport for Chrome. Only libcurl receives upstream credentials;
/// the browser sees an ephemeral loopback port and retains end-to-end TLS.
public final class BrowserProxy: @unchecked Sendable {
    /// Steam helper destinations. Wildcards match subdomains, not the bare domain.
    public static let steamAllowedHosts = [
        "*.steamserver.net", "*.steampowered.com", "steamcommunity.com", "*.steamcontent.com"
    ]

    /// Hosts that carry only Steam's game pictures and trailers: most of a store
    /// page's bytes, and none of its code. Exact names, so page files keep loading.
    public static let steamMediaHosts = ["shared", "video"].flatMap { name in
        ["akamai.", "fastly.", "cloudflare.", ""].map { "\(name).\($0)steamstatic.com" }
    }

    public let endpoint: ProxyEndpoint?
    public let blockedHosts: [String]
    public let port: UInt16
    private let pointer: OpaquePointer
    // Prevent a single Swift rule from injecting extra C rules or truncating one.
    private static func rules(_ hosts: [String]?) throws -> String? {
        guard let hosts else { return nil }
        if hosts.contains(where: { $0.isEmpty || $0.utf8.contains(0) || $0.utf8.contains(10) || $0.utf8.contains(13) }) {
            throw ProxyError.browserRelay
        }
        return hosts.joined(separator: "\n")
    }
    /// A nil list preserves browser routing; an empty list denies all destinations.
    /// Blocked hosts are refused on every relay, before anything is sent upstream.
    public convenience init(endpoint: ProxyEndpoint?, allowedHosts: [String]? = nil, blockedHosts: [String] = []) throws {
        try self.init(endpoint: endpoint, certificateAuthority: nil, allowedHosts: allowedHosts, blockedHosts: blockedHosts)
    }
    // Test fixtures can trust a local CA without changing public certificate policy.
    init(endpoint: ProxyEndpoint?, certificateAuthority: String?, allowedHosts: [String]? = nil, blockedHosts: [String] = []) throws {
        let address = try endpoint?.validatedURL() ?? ""
        let allowed = try Self.rules(allowedHosts), blocked = try Self.rules(blockedHosts.isEmpty ? nil : blockedHosts)
        guard let pointer = vault_browser_proxy_create_with_host_rules(
            address, endpoint?.username ?? "", endpoint?.password ?? "", certificateAuthority, allowed, blocked) else {
            throw ProxyError.browserRelay
        }
        self.endpoint = endpoint; self.pointer = pointer; self.blockedHosts = blockedHosts
        self.port = vault_browser_proxy_port(pointer)
    }
    public convenience init(credentialEndpoint: CredentialProxyEndpoint?, allowedHosts: [String]? = nil) throws {
        try self.init(credentialEndpoint: credentialEndpoint, certificateAuthority: nil, allowedHosts: allowedHosts)
    }
    init(credentialEndpoint: CredentialProxyEndpoint?, certificateAuthority: String?, allowedHosts: [String]? = nil) throws {
        let allowed = try Self.rules(allowedHosts)
        let owned = try credentialEndpoint?.independentCopy()
        defer { owned?.zeroize() }
        let username = owned?.username ?? CredentialBytes(copying: Data())
        let password = owned?.password ?? CredentialBytes(copying: Data())
        let created = username.withCString { user in
            password.withCString { password in
                vault_browser_proxy_create_with_allowed_hosts(owned?.address ?? "", user, password, certificateAuthority, allowed)
            }
        }
        guard let created else { throw ProxyError.browserRelay }
        // Native relay owns erasable copies. Never populate the legacy String endpoint.
        endpoint = nil; blockedHosts = []; pointer = created; port = vault_browser_proxy_port(created)
    }
    /// S0 evidence only: never log or persist this snapshot.
    public func enableDestinationAudit() { vault_browser_proxy_enable_destination_audit(pointer) }
    public var destinationAudit: [String]? {
        var bytes = [CChar](repeating: 0, count: 16384)
        guard vault_browser_proxy_copy_destinations(pointer, &bytes, bytes.count) >= 0 else { return nil }
        return String(cString: bytes).split(separator: "\n").map(String.init)
    }
    public func stop() { vault_browser_proxy_cancel(pointer) }
    deinit {
        stop()
        // Joining cancelled handshakes must not block the UI or vault locking.
        let address = UInt(bitPattern: pointer)
        DispatchQueue.global(qos: .utility).async { vault_browser_proxy_free(OpaquePointer(bitPattern: address)) }
    }
}
