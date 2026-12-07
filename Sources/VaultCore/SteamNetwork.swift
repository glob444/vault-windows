import Foundation
import VaultTransport

private final class Transfer: @unchecked Sendable {
    let pointer: OpaquePointer
    init() throws {
        guard let pointer = vault_transfer_create() else { throw SteamWebError.badResponse }
        self.pointer = pointer
    }
    func cancel() { vault_transfer_cancel(pointer) }
    deinit { vault_transfer_free(pointer) }
}

/// The only HTTP transport used for Steam. Every operation captures a generation;
/// changing policy invalidates its remaining steps (including auth polling).
public final class SteamNetwork: @unchecked Sendable {
    private let mutex = NSLock()
    private var settings: ProxySettings?
    private var credentialSettings: CredentialProxySettings?
    private var generation = UUID()
    private var active: [UUID: Transfer] = [:]
    private var certificateAuthority: String?
    public init() {} // Locked until the encrypted policy has been loaded.
    // Isolated TLS fixtures still verify certificates. No public trust override.
    init(certificateAuthority: String) { self.certificateAuthority = certificateAuthority }

    /// Save and switch atomically with respect to request registration. Never
    /// display an enabled policy while a previous direct socket is still alive.
    public func configure(_ settings: ProxySettings, persist: () throws -> Void = {}) throws {
        mutex.lock(); defer { mutex.unlock() }
        guard active.isEmpty else { throw ProxyError.busy }
        try persist()
        credentialSettings?.zeroize(); credentialSettings = nil
        self.settings = settings
        generation = UUID()
    }
    /// A new account's own port, saved by an ordinary account save. Accepted
    /// only when ports were added and nothing else differs, so no existing
    /// route moves and running requests keep their generation.
    @discardableResult
    public func adoptNewAccountPorts(_ proposed: ProxySettings) -> Bool {
        mutex.lock(); defer { mutex.unlock() }
        guard var expected = settings, let known = expected.accountPorts?.assigned, let added = proposed.accountPorts?.assigned,
              known.allSatisfy({ added[$0.key] == $0.value }) else { return false }
        expected.accountPorts?.assigned = added
        guard expected == proposed else { return false }
        settings = proposed
        return true
    }
    /// The network owns a deep copy; caller erasure cannot silently change a route.
    public func configure(_ settings: CredentialProxySettings, persist: () throws -> Void = {}) throws {
        mutex.lock(); defer { mutex.unlock() }
        guard active.isEmpty else { throw ProxyError.busy }
        let owned = try settings.independentCopy()
        do { try persist() } catch { owned.zeroize(); throw error }
        credentialSettings?.zeroize(); credentialSettings = owned
        self.settings = nil; generation = UUID()
    }
    public func lock() {
        mutex.lock(); defer { mutex.unlock() }
        credentialSettings?.zeroize(); credentialSettings = nil
        settings = nil; generation = UUID()
        for transfer in active.values { transfer.cancel() }
    }
    public func connection(for accountID: UUID? = nil) -> SteamConnection {
        mutex.lock(); defer { mutex.unlock() }
        return SteamConnection(network: self, generation: generation, accountID: accountID)
    }
    private func begin(_ connection: SteamConnection, id: UUID, transfer: Transfer) throws -> ProxyEndpoint? {
        mutex.lock(); defer { mutex.unlock() }
        guard let settings else { throw credentialSettings == nil ? ProxyError.locked : ProxyError.unsupported }
        guard connection.generation == generation else { throw ProxyError.changed }
        let endpoint = try settings.route(for: connection.accountID)
        active[id] = transfer
        return endpoint
    }
    private func beginBytes(_ connection: SteamConnection, id: UUID, transfer: Transfer) throws -> CredentialProxyEndpoint? {
        mutex.lock(); defer { mutex.unlock() }
        guard let credentialSettings else { throw settings == nil ? ProxyError.locked : ProxyError.unsupported }
        guard connection.generation == generation else { throw ProxyError.changed }
        let endpoint = try credentialSettings.route(for: connection.accountID)?.independentCopy()
        active[id] = transfer
        return endpoint
    }
    private func finish(_ id: UUID) {
        mutex.lock(); defer { mutex.unlock() }
        active[id] = nil
    }
    private func isCurrentByteConnection(_ connection: SteamConnection) -> Bool {
        mutex.lock(); defer { mutex.unlock() }
        return generation == connection.generation && credentialSettings != nil
    }
    deinit { credentialSettings?.zeroize() }
    fileprivate func send(_ request: CredentialHTTPRequest, connection: SteamConnection) async throws -> CredentialHTTPResponse {
        let owned = try request.snapshot()
        defer { owned.zeroize() }
        let transfer = try Transfer(), id = UUID()
        let endpoint = try beginBytes(connection, id: id, transfer: transfer)
        defer { endpoint?.zeroize(); finish(id) }
        let result: CredentialHTTPResponse = try await withTaskCancellationHandler {
            try Task.checkCancellation()
            return try await withCheckedThrowingContinuation { continuation in
                DispatchQueue.global(qos: .userInitiated).async {
                    let username = endpoint?.username ?? CredentialBytes(copying: Data())
                    let password = endpoint?.password ?? CredentialBytes(copying: Data())
                    let code = owned.urlBytes.withCString { url in
                        owned.headerBytes.withCString { headers in
                            username.withCString { user in
                                password.withCString { password in
                                    owned.bodyBytes.withBytes { body in
                                        var emptyBody: UInt8 = 0
                                        return withUnsafePointer(to: &emptyBody) { empty in
                                            vault_transfer_send(transfer.pointer, url, owned.method, headers,
                                                owned.hasBody ? (body.baseAddress ?? UnsafeRawPointer(empty)) : nil, body.count,
                                                endpoint?.address ?? "", user, password,
                                                owned.timeoutMilliseconds, self.certificateAuthority)
                                        }
                                    }
                                }
                            }
                        }
                    }
                    guard code == 0 else {
                        continuation.resume(throwing: endpoint == nil ? ProxyError.directConnection(code) : ProxyError.connection(code)); return
                    }
                    var count = 0
                    let body = vault_transfer_body(transfer.pointer, &count)
                    let bodyCopy = CredentialBytes(copying: UnsafeRawBufferPointer(start: body, count: count))
                    let headers = vault_transfer_headers(transfer.pointer, &count)
                    let headerCopy = CredentialBytes(copying: UnsafeRawBufferPointer(start: headers, count: count))
                    continuation.resume(returning: CredentialHTTPResponse(statusCode: vault_transfer_status(transfer.pointer), body: bodyCopy, headers: headerCopy))
                }
            }
        } onCancel: { transfer.cancel() }
        do { try Task.checkCancellation() } catch { result.zeroize(); throw error }
        // Lock/policy invalidation also applies if cancellation races with completion.
        guard isCurrentByteConnection(connection) else { result.zeroize(); throw ProxyError.changed }
        return result
    }
    fileprivate func send(_ request: URLRequest, connection: SteamConnection) async throws -> (Data, HTTPURLResponse) {
        guard let url = request.url, url.scheme == "https", url.host != nil,
              url.user == nil, url.password == nil, request.httpBodyStream == nil else { throw SteamWebError.badResponse }
        let headers = request.allHTTPHeaderFields ?? [:]
        guard headers.allSatisfy({ key, value in
            !key.contains(where: { $0 == "\r" || $0 == "\n" || $0 == "\0" || $0 == ":" }) &&
            !value.contains(where: { $0 == "\r" || $0 == "\n" || $0 == "\0" }) &&
            !["proxy-authorization", "host"].contains(key.lowercased())
        }) else { throw SteamWebError.badResponse }
        let transfer = try Transfer(), id = UUID()
        let endpoint = try begin(connection, id: id, transfer: transfer)
        defer { finish(id) }
        let proxy = try endpoint?.validatedURL() ?? ""
        let result: (Data, HTTPURLResponse) = try await withTaskCancellationHandler {
            try Task.checkCancellation()
            return try await withCheckedThrowingContinuation { continuation in
                DispatchQueue.global(qos: .userInitiated).async {
                    let body = request.httpBody ?? Data()
                    let code = body.withUnsafeBytes { bytes in
                        vault_transfer_send(transfer.pointer, url.absoluteString, request.httpMethod ?? "GET",
                                            headers.map { "\($0.key): \($0.value)" }.joined(separator: "\n"),
                                            request.httpBody == nil ? nil : bytes.baseAddress, bytes.count,
                                            proxy, endpoint?.username ?? "", endpoint?.password ?? "",
                                            Int(max(100, min(20_000, request.timeoutInterval * 1000))), self.certificateAuthority)
                    }
                    guard code == 0 else {
                        continuation.resume(throwing: endpoint == nil ? ProxyError.directConnection(code) : ProxyError.connection(code)); return
                    }
                    var count = 0
                    let bytes = vault_transfer_body(transfer.pointer, &count)
                    let data = bytes.map { Data(bytes: $0, count: count) } ?? Data()
                    let headerBytes = vault_transfer_headers(transfer.pointer, &count)
                    let headerData = headerBytes.map { Data(bytes: $0, count: count) } ?? Data()
                    // Ignore interim CONNECT / 100 response headers.
                    let blocks = String(decoding: headerData, as: UTF8.self).components(separatedBy: "\r\n\r\n")
                    let last = blocks.last(where: { $0.hasPrefix("HTTP/") }) ?? ""
                    var fields: [String: String] = [:]
                    for line in last.components(separatedBy: "\r\n").dropFirst() {
                        if let colon = line.firstIndex(of: ":") {
                            fields[String(line[..<colon])] = String(line[line.index(after: colon)...]).trimmingCharacters(in: .whitespaces)
                        }
                    }
                    guard let response = HTTPURLResponse(url: url, statusCode: vault_transfer_status(transfer.pointer), httpVersion: "HTTP/1.1", headerFields: fields) else {
                        continuation.resume(throwing: SteamWebError.badResponse); return
                    }
                    continuation.resume(returning: (data, response))
                }
            }
        } onCancel: { transfer.cancel() }
        try Task.checkCancellation()
        return result
    }
}

public struct SteamConnection: Sendable {
    fileprivate let network: SteamNetwork
    fileprivate let generation: UUID
    fileprivate let accountID: UUID?
    public static var blocked: SteamConnection { SteamNetwork().connection() }
    public func send(_ request: CredentialHTTPRequest) async throws -> CredentialHTTPResponse {
        try await network.send(request, connection: self)
    }
    public func send(_ request: URLRequest) async throws -> (Data, HTTPURLResponse) {
        try await network.send(request, connection: self)
    }
}
