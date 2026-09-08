import Foundation
import VaultTransport

/// Local SOCKS5 transport for Chrome. Only libcurl receives upstream credentials;
/// the browser sees an ephemeral loopback port and retains end-to-end TLS.
public final class BrowserProxy: @unchecked Sendable {
    /// Steam helper destinations. Wildcards match subdomains, not the bare domain.
    public static let steamAllowedHosts = [
        "*.steamserver.net", "*.steampowered.com", "steamcommunity.com", "*.steamcontent.com"
    ]

    public let endpoint: ProxyEndpoint?
    public let port: UInt16
    private let pointer: OpaquePointer
    /// A nil list preserves browser routing; an empty list denies all destinations.
    public convenience init(endpoint: ProxyEndpoint?, allowedHosts: [String]? = nil) throws {
        try self.init(endpoint: endpoint, certificateAuthority: nil, allowedHosts: allowedHosts)
    }
    // Test fixtures can trust a local CA without changing public certificate policy.
    init(endpoint: ProxyEndpoint?, certificateAuthority: String?, allowedHosts: [String]? = nil) throws {
        let address = try endpoint?.validatedURL() ?? ""
        // Prevent a single Swift rule from injecting extra C rules or truncating one.
        if let allowedHosts, allowedHosts.contains(where: {
            $0.isEmpty || $0.utf8.contains(0) || $0.utf8.contains(10) || $0.utf8.contains(13)
        }) { throw ProxyError.browserRelay }
        guard let pointer = vault_browser_proxy_create_with_allowed_hosts(
            address, endpoint?.username ?? "", endpoint?.password ?? "", certificateAuthority,
            allowedHosts?.joined(separator: "\n")) else {
            throw ProxyError.browserRelay
        }
        self.endpoint = endpoint; self.pointer = pointer
        self.port = vault_browser_proxy_port(pointer)
    }
    public convenience init(credentialEndpoint: CredentialProxyEndpoint?, allowedHosts: [String]? = nil) throws {
        try self.init(credentialEndpoint: credentialEndpoint, certificateAuthority: nil, allowedHosts: allowedHosts)
    }
    init(credentialEndpoint: CredentialProxyEndpoint?, certificateAuthority: String?, allowedHosts: [String]? = nil) throws {
        if let allowedHosts, allowedHosts.contains(where: {
            $0.isEmpty || $0.utf8.contains(0) || $0.utf8.contains(10) || $0.utf8.contains(13)
        }) { throw ProxyError.browserRelay }
        let owned = try credentialEndpoint?.independentCopy()
        defer { owned?.zeroize() }
        let username = owned?.username ?? CredentialBytes(copying: Data())
        let password = owned?.password ?? CredentialBytes(copying: Data())
        let created = username.withCString { user in
            password.withCString { password in
                vault_browser_proxy_create_with_allowed_hosts(owned?.address ?? "", user, password,
                    certificateAuthority, allowedHosts?.joined(separator: "\n"))
            }
        }
        guard let created else { throw ProxyError.browserRelay }
        // Native relay owns erasable copies. Never populate the legacy String endpoint.
        endpoint = nil; pointer = created; port = vault_browser_proxy_port(created)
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
