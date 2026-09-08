import Foundation
import Darwin

public struct ProxyEndpoint: Codable, Equatable, Sendable {
    public enum Kind: String, Codable, CaseIterable, Sendable {
        case http, https, socks5
        public var title: String { self == .socks5 ? "SOCKS5" : rawValue.uppercased() }
        var scheme: String { self == .socks5 ? "socks5h" : rawValue }
    }
    public var kind: Kind = .http
    public var host = ""
    public var port = ""
    public var username = ""
    public var password = ""
    public init() {}
    public var address: String { "\(kind.title) · \(host):\(port)" }

    public func validatedURL() throws -> String {
        let host = host.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !host.isEmpty, host.utf8.count <= 253,
              let number = Int(port), (1...65535).contains(number),
              !username.contains(":"), !username.contains("\0"), !password.contains("\0"),
              username.utf8.count <= 255, password.utf8.count <= 255,
              password.isEmpty || !username.isEmpty else { throw ProxyError.invalidEndpoint }
        var address = host
        if host.contains(":") {
            let unwrapped = host.hasPrefix("[") && host.hasSuffix("]") ? String(host.dropFirst().dropLast()) : host
            var ipv6 = in6_addr()
            guard inet_pton(AF_INET6, unwrapped, &ipv6) == 1 else { throw ProxyError.invalidEndpoint }
            address = "[\(unwrapped)]"
        } else {
            guard host.range(of: "^[A-Za-z0-9](?:[A-Za-z0-9.-]*[A-Za-z0-9])?$", options: .regularExpression) != nil,
                  host.split(separator: ".", omittingEmptySubsequences: false).allSatisfy({ !$0.isEmpty && $0.count <= 63 && !$0.hasPrefix("-") && !$0.hasSuffix("-") }) else { throw ProxyError.invalidEndpoint }
        }
        return "\(kind.scheme)://\(address):\(number)"
    }
}

public struct AccountProxyRule: Codable, Equatable, Sendable {
    public enum Mode: String, Codable, CaseIterable, Sendable { case inherit, direct, custom }
    public var mode: Mode = .inherit
    public var endpoint = ProxyEndpoint()
    public init() {}
}

/// Kept in VaultDocument, never UserDefaults or exported account text. Rules for
/// deleted accounts are retained so restoring an account retains its protection.
public struct ProxySettings: Codable, Equatable, Sendable {
    public var enabled = false
    public var endpoint = ProxyEndpoint()
    public var accounts: [String: AccountProxyRule] = [:]
    public init() {}
    public func rule(for id: UUID) -> AccountProxyRule { accounts[id.uuidString] ?? AccountProxyRule() }
    public func requiresProxy(for id: UUID) -> Bool {
        switch rule(for: id).mode { case .inherit: enabled; case .direct: false; case .custom: true }
    }
    public var hasProtection: Bool { enabled || accounts.values.contains { $0.mode == .custom } }
    public func route(for id: UUID?) throws -> ProxyEndpoint? {
        if let id {
            let rule = rule(for: id)
            switch rule.mode {
            case .direct: return nil
            case .custom: _ = try rule.endpoint.validatedURL(); return rule.endpoint
            case .inherit: break
            }
        } else if !enabled && hasProtection {
            // Shared background traffic must never go direct just because only
            // one account has a proxy. Use local time until a global route exists.
            throw ProxyError.sharedTrafficBlocked
        }
        guard enabled else { return nil }
        _ = try endpoint.validatedURL()
        return endpoint
    }
    public func validate() throws {
        if enabled { _ = try endpoint.validatedURL() }
        for rule in accounts.values where rule.mode == .custom { _ = try rule.endpoint.validatedURL() }
    }
}

public enum ProxyError: Error, LocalizedError, Equatable {
    case invalidEndpoint, locked, changed, busy, sharedTrafficBlocked, unsupported, browserRelay, connection(Int32), directConnection(Int32)
    public var errorDescription: String? {
        switch self {
        case .invalidEndpoint: "Enter a host and a port from 1–65535. Use the separate username and password fields; usernames cannot contain a colon."
        case .locked: "Unlock Vault before connecting to Steam."
        case .changed: "Network settings changed. Start this action again to use the current route."
        case .busy: "A Steam request is still running. Wait for it to finish, then apply your network settings."
        case .sharedTrafficBlocked: "Shared clock sync is paused because an account has a proxy. Codes use this Mac’s clock."
        case .unsupported: "Blocked by proxy protection. TF2 utilities cannot enforce this proxy route."
        case .browserRelay: "Could not start the account browser’s proxy connection. No direct connection was attempted."
        case .connection(let code): "Proxy connection failed (\(code)). Steam traffic was blocked; no direct connection was attempted."
        case .directConnection(let code): "Could not connect to Steam (\(code))."
        }
    }
}
