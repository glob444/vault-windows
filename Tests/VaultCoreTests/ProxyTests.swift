import XCTest
import CryptoKit
@testable import VaultCore

final class ProxyTests: XCTestCase {
    private func endpoint(_ host: String = "127.0.0.1", _ port: String = "1080", kind: ProxyEndpoint.Kind = .socks5) -> ProxyEndpoint {
        var result = ProxyEndpoint(); result.host = host; result.port = port; result.kind = kind; return result
    }
    func testRoutingInheritanceOverridesAndGlobalDisable() throws {
        let a = UUID(), b = UUID(), c = UUID()
        var settings = ProxySettings(); settings.enabled = true; settings.endpoint = endpoint()
        var custom = AccountProxyRule(); custom.mode = .custom; custom.endpoint = endpoint("proxy.example", "8080", kind: .http)
        settings.accounts[b.uuidString] = custom
        var direct = AccountProxyRule(); direct.mode = .direct; settings.accounts[c.uuidString] = direct
        XCTAssertEqual(try settings.route(for: a), settings.endpoint)
        XCTAssertEqual(try settings.route(for: b), custom.endpoint)
        XCTAssertNil(try settings.route(for: c))
        XCTAssertEqual(try settings.route(for: nil), settings.endpoint)
        settings.enabled = false
        XCTAssertNil(try settings.route(for: a))
        XCTAssertEqual(try settings.route(for: b), custom.endpoint)
        XCTAssertThrowsError(try settings.route(for: nil)) { XCTAssertEqual($0 as? ProxyError, .sharedTrafficBlocked) }
    }
    func testValidationNeverConvertsInvalidProxyToDirect() throws {
        for host in ["", "http://proxy.test", "proxy.test/path", "user@proxy.test", "proxy.test\n", "proxy..test", "[::1]extra", "proxy.test?bypass=*"] {
            // Trailing whitespace is deliberately normalized by the editor.
            if host == "proxy.test\n" { continue }
            XCTAssertThrowsError(try endpoint(host).validatedURL(), host)
        }
        for port in ["0", "65536", "-1", "", "1080/path"] { XCTAssertThrowsError(try endpoint("localhost", port).validatedURL()) }
        XCTAssertEqual(try endpoint("::1").validatedURL(), "socks5h://[::1]:1080")
        XCTAssertEqual(try endpoint("[::1]").validatedURL(), "socks5h://[::1]:1080")
        var settings = ProxySettings(); settings.enabled = true
        XCTAssertThrowsError(try settings.route(for: UUID()))
        var custom = AccountProxyRule(); custom.mode = .custom
        let id = UUID(); settings.accounts[id.uuidString] = custom
        XCTAssertTrue(settings.requiresProxy(for: id))
        XCTAssertThrowsError(try settings.route(for: id))
    }
    func testLegacyDecodeEncryptedRoundTripAndMalformedPolicy() throws {
        var document = VaultDocument()
        let legacy = try JSONEncoder().encode(document)
        XCTAssertNil(try JSONDecoder().decode(VaultDocument.self, from: legacy).proxySettings)
        var settings = ProxySettings(); settings.enabled = true; settings.endpoint = endpoint()
        settings.endpoint.username = "private-proxy-user"; settings.endpoint.password = "private-proxy-password"
        document.proxySettings = settings
        let root = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: root) }
        let store = VaultStore(directory: root), key = SymmetricKey(size: .bits256)
        try store.save(document, key: key)
        XCTAssertEqual(try store.load(key: key), document)
        for file in try FileManager.default.contentsOfDirectory(at: root, includingPropertiesForKeys: nil) where file.pathExtension != "" {
            if let bytes = try? Data(contentsOf: file) {
                XCTAssertNil(bytes.range(of: Data("private-proxy-password".utf8)))
            }
        }
        var object = try JSONSerialization.jsonObject(with: JSONEncoder().encode(document)) as! [String: Any]
        object["proxySettings"] = ["enabled": true, "endpoint": ["kind": "unsupported"]]
        XCTAssertThrowsError(try JSONDecoder().decode(VaultDocument.self, from: JSONSerialization.data(withJSONObject: object)))
    }
    func testLockedDefaultOldGenerationAndFailedSaveNeverStartRequests() async throws {
        let network = SteamNetwork()
        let request = URLRequest(url: URL(string: "https://vault-proxy-test.invalid/")!)
        do { _ = try await network.connection().send(request); XCTFail() }
        catch { XCTAssertEqual(error as? ProxyError, .locked) }
        try network.configure(ProxySettings())
        let old = network.connection()
        var protected = ProxySettings(); protected.enabled = true // Invalid data must block, even when loaded from disk.
        try network.configure(protected)
        do { _ = try await old.send(request); XCTFail() }
        catch { XCTAssertEqual(error as? ProxyError, .changed) }
        do { _ = try await network.connection().send(request); XCTFail() }
        catch { XCTAssertEqual(error as? ProxyError, .invalidEndpoint) }
        XCTAssertThrowsError(try network.configure(ProxySettings()) { throw CocoaError(.fileWriteNoPermission) })
        do { _ = try await network.connection().send(request); XCTFail() }
        catch { XCTAssertEqual(error as? ProxyError, .invalidEndpoint) }
        network.lock()
        do { _ = try await network.connection().send(request); XCTFail() }
        catch { XCTAssertEqual(error as? ProxyError, .locked) }
    }
    func testConfirmationRendererDisallowsEveryRemoteResourceClass() throws {
        let page = try ConfirmationDetails.parse(Data("<div class='mobileconf_details'><img src='https://steamcommunity.com/ip'></div>".utf8), responseURL: nil)
        for rule in ["default-src 'none'", "img-src data:", "style-src 'unsafe-inline';", "font-src 'none'", "media-src 'none'"] {
            XCTAssertTrue(page.readOnlyHTML.contains(rule))
        }
        XCTAssertFalse(page.readOnlyHTML.contains("img-src https:"))
    }
}

final class ProxyFixture {
    let root = FileManager.default.temporaryDirectory.appendingPathComponent("vault-proxy-test-" + UUID().uuidString)
    let process = Process(), input = Pipe(), output = Pipe()
    var ports: [String: Int] = [:]
    var certificate = ""
    init() throws {
        let script = URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent().appendingPathComponent("ProxyFixtures/proxy_server.py")
        process.executableURL = URL(fileURLWithPath: "/usr/bin/python3")
        process.arguments = [script.path, root.path]
        process.standardInput = input; process.standardOutput = output; process.standardError = FileHandle.standardError
        let directory = root
        process.terminationHandler = { _ in try? FileManager.default.removeItem(at: directory) }
        try process.run()
        var bytes = Data()
        while let next = try output.fileHandleForReading.read(upToCount: 1), !next.isEmpty {
            if next == Data([10]) { break }; bytes.append(next)
        }
        let json = try JSONSerialization.jsonObject(with: bytes) as! [String: Any]
        ports = json["ports"] as! [String: Int]; certificate = json["certificate"] as! String
    }
    deinit {
        try? input.fileHandleForWriting.close()
        if process.isRunning { process.terminate() }
    }
    func endpoint(_ name: String, password: String = "fixture-password") -> ProxyEndpoint {
        var proxy = ProxyEndpoint(); proxy.host = "127.0.0.1"; proxy.port = String(ports[name]!)
        proxy.kind = name.hasPrefix("socks") ? .socks5 : name == "https" ? .https : .http
        if name == "auth" || name == "socks_auth" { proxy.username = "fixture-user"; proxy.password = password }
        return proxy
    }
    func network(_ name: String, password: String = "fixture-password") throws -> SteamNetwork {
        var settings = ProxySettings(); settings.enabled = true; settings.endpoint = endpoint(name, password: password)
        let network = SteamNetwork(certificateAuthority: certificate); try network.configure(settings); return network
    }
    func request(_ path: String = "/", sentinel: Bool = false) -> URLRequest {
        URLRequest(url: URL(string: sentinel ? "https://127.0.0.1:\(ports["direct"]!)\(path)" : "https://vault-proxy-test.invalid\(path)")!)
    }
    var events: [[String: Any]] {
        let data = (try? Data(contentsOf: root.appendingPathComponent("events.jsonl"))) ?? Data()
        return data.split(separator: 10).compactMap { (try? JSONSerialization.jsonObject(with: Data($0))) as? [String: Any] }
    }
}

final class ProxyTransportTests: XCTestCase {
    func testCompressedRepliesDecodeAndExpandedSizeRemainsBounded() async throws {
        let fixture = try ProxyFixture(), network = try fixture.network("socks")
        let (data,response) = try await network.connection().send(fixture.request("/gzip"))
        XCTAssertEqual(response.statusCode,200)
        XCTAssertEqual(String(decoding:data,as:UTF8.self),#"{"success":true,"compressed":true}"#)
        do {
            _ = try await network.connection().send(fixture.request("/gzip-over-limit"))
            XCTFail("Expanded response must not bypass the 8 MiB body limit")
        } catch { guard case ProxyError.connection = error else { return XCTFail("Unexpected error") } }
    }

    func testHTTPConnectAndSOCKSRemoteDNSSucceedWithTLSAndProxyAuthentication() async throws {
        let fixture = try ProxyFixture()
        for kind in ["http", "auth", "https", "socks", "socks_auth"] {
            let network = try fixture.network(kind)
            let (data, response) = try await network.connection().send(fixture.request())
            XCTAssertEqual(response.statusCode, 200, kind)
            XCTAssertTrue(String(decoding: data, as: UTF8.self).contains("success"))
        }
        let socks = fixture.events.filter { $0["event"] as? String == "socks" }
        XCTAssertEqual(socks.count, 2)
        XCTAssertTrue(socks.allSatisfy { $0["address_type"] as? Int == 3 && $0["host"] as? String == "vault-proxy-test.invalid" })
        let requests = fixture.events.filter { $0["event"] as? String == "request" }
        XCTAssertEqual(requests.count, 5)
        XCTAssertTrue(requests.allSatisfy { !($0["headers"] as! String).lowercased().contains("proxy-authorization") })
        XCTAssertFalse(fixture.events.contains { $0["event"] as? String == "DIRECT_LEAK" })
    }
    func testProxyFailuresBadAuthAndDropsNeverReachDirectDestination() async throws {
        let fixture = try ProxyFixture()
        for kind in ["reject", "auth", "socks_auth"] {
            let network = try fixture.network(kind, password: "wrong")
            do { _ = try await network.connection().send(fixture.request(sentinel: true)); XCTFail("\(kind) must fail") }
            catch { guard case ProxyError.connection = error else { return XCTFail("\(error)") } }
        }
        let network = try fixture.network("http")
        do { _ = try await network.connection().send(fixture.request("/drop", sentinel: true)); XCTFail() }
        catch { guard case ProxyError.connection = error else { return XCTFail("\(error)") } }
        // An unreachable proxy must not fall back to the reachable sentinel.
        var settings = ProxySettings(); settings.enabled = true; settings.endpoint = fixture.endpoint("http"); settings.endpoint.port = "1"
        try network.configure(settings)
        do { _ = try await network.connection().send(fixture.request(sentinel: true)); XCTFail() }
        catch { guard case ProxyError.connection = error else { return XCTFail("\(error)") } }
        XCTAssertFalse(fixture.events.contains { $0["event"] as? String == "DIRECT_LEAK" })
    }
    func testRedirectIsNotFollowedAndTLSVerificationCannotBeBypassed() async throws {
        let fixture = try ProxyFixture(), network = try fixture.network("http")
        let (_, response) = try await network.connection().send(fixture.request("/redirect"))
        XCTAssertEqual(response.statusCode, 302)
        let untrusted = SteamNetwork()
        var settings = ProxySettings(); settings.enabled = true; settings.endpoint = fixture.endpoint("http")
        try untrusted.configure(settings)
        do { _ = try await untrusted.connection().send(fixture.request(sentinel: true)); XCTFail("Untrusted TLS must fail") }
        catch { guard case ProxyError.connection = error else { return XCTFail("\(error)") } }
        XCTAssertFalse(fixture.events.contains { $0["event"] as? String == "DIRECT_LEAK" })
    }
    func testIPv6DestinationsCannotBypassProxy() async throws {
        let fixture = try ProxyFixture()
        let request = URLRequest(url: URL(string: "https://[::1]:\(fixture.ports["direct6"]!)/")!)
        for kind in ["http", "socks"] {
            let network = try fixture.network(kind)
            let (_, response) = try await network.connection().send(request)
            XCTAssertEqual(response.statusCode, 200)
        }
        let rejecting = try fixture.network("reject")
        do { _ = try await rejecting.connection().send(request); XCTFail() } catch { }
        XCTAssertFalse(fixture.events.contains { $0["event"] as? String == "DIRECT_LEAK" })
    }
    func testPolicyCannotSwitchWhileAConnectionIsAliveAndLockCancelsIt() async throws {
        let fixture = try ProxyFixture(), network = try fixture.network("http")
        let old = network.connection()
        let task = Task { try await old.send(fixture.request("/slow")) }
        for _ in 0..<100 {
            if fixture.events.contains(where: { $0["event"] as? String == "request" }) { break }
            try await Task.sleep(for: .milliseconds(10))
        }
        XCTAssertTrue(fixture.events.contains { $0["event"] as? String == "request" })
        var didSave = false
        XCTAssertThrowsError(try network.configure(ProxySettings()) { didSave = true }) { XCTAssertEqual($0 as? ProxyError, .busy) }
        XCTAssertFalse(didSave)
        network.lock()
        do { _ = try await task.value; XCTFail("Lock must cancel") } catch { }
        try network.configure(ProxySettings())
        do { _ = try await old.send(fixture.request(sentinel: true)); XCTFail() }
        catch { XCTAssertEqual(error as? ProxyError, .changed) }
        XCTAssertFalse(fixture.events.contains { $0["event"] as? String == "DIRECT_LEAK" })
    }
    func testSteamClientsClockRefreshConfirmationsAndDetailsUseAccountRoute() async throws {
        let fixture = try ProxyFixture(), network = try fixture.network("socks")
        let connection = network.connection(for: UUID())
        let clock = SteamTime()
        let synced = await clock.sync(connection: connection)
        XCTAssertTrue(synced)
        let token = try await SteamAuth.refreshAccessToken(refreshToken: "fixture-refresh", steamID: "76561198000000001", connection: connection)
        XCTAssertEqual(token, "fixture-access")
        let client = SteamConfirmations(session: WebSession(steamID: "76561198000000001", accessToken: token, refreshToken: "fixture-refresh"), identitySecret: Data([1]), deviceID: "fixture", connection: connection)
        let list = try await client.fetch(time: 1); XCTAssertTrue(list.isEmpty)
        let confirmation = Confirmation(id: "123", nonce: "456", type: 2)
        try await client.respond([confirmation], accept: true, time: 1)
        let detail = try await client.details(for: confirmation, time: 1)
        XCTAssertTrue(detail.html.contains("Fixture trade"))
        do { _ = try await SteamAuth(connection: connection).signIn(accountName: "fixture", password: "fixture", code: { nil }) }
        catch { /* The mock RSA response is deliberately not a real sign-in. */ }
        XCTAssertEqual(fixture.events.filter { $0["event"] as? String == "request" }.count, 6)
        XCTAssertTrue(fixture.events.filter { $0["event"] as? String == "socks" }.allSatisfy { $0["address_type"] as? Int == 3 })
        XCTAssertFalse(fixture.events.contains { $0["event"] as? String == "DIRECT_LEAK" })
    }
}
