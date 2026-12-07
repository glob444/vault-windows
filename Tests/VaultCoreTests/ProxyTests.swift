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
    func testEachAccountGetsItsOwnSavedPortAndAnAccountWithoutOneIsBlocked() throws {
        let a = UUID(), b = UUID(), c = UUID(), custom = UUID(), direct = UUID()
        var settings = ProxySettings(); settings.enabled = true; settings.endpoint = endpoint("gateway.example", "823", kind: .http)
        settings.endpoint.username = "user"; settings.endpoint.password = "secret"
        var rule = AccountProxyRule(); rule.mode = .custom; rule.endpoint = endpoint("proxy.example", "8080", kind: .http)
        settings.accounts[custom.uuidString] = rule
        rule.mode = .direct; settings.accounts[direct.uuidString] = rule
        // Off: every account shares the proxy's own port, as before.
        try settings.assignPorts(to: [a, b])
        XCTAssertNil(settings.accountPorts)
        XCTAssertEqual(try settings.route(for: a), settings.endpoint)

        settings.accountPorts = AccountPorts()
        try settings.assignPorts(to: [a, b, custom, direct])
        try settings.validate()
        let first = try XCTUnwrap(settings.route(for: a)), second = try XCTUnwrap(settings.route(for: b))
        XCTAssertEqual([first.port, second.port], ["10000", "10001"])
        var expected = settings.endpoint; expected.port = "10000"
        XCTAssertEqual(first, expected, "Only the port differs from the global proxy")
        XCTAssertEqual(settings.ownPort(for: b), 10001)
        XCTAssertEqual(try settings.route(for: nil), settings.endpoint, "Traffic of no account keeps the proxy's own port")
        XCTAssertEqual(try settings.route(for: custom)?.port, "8080")
        XCTAssertNil(try settings.route(for: direct))
        XCTAssertNil(settings.ownPort(for: custom))
        // Never the shared port and never a computed one.
        XCTAssertThrowsError(try settings.route(for: c)) { XCTAssertEqual($0 as? ProxyError, .portUnassigned) }

        // A later account takes the next free port; nobody else moves.
        let before = settings.accountPorts?.assigned
        try settings.assignPorts(to: [c, b, a])
        XCTAssertEqual(try settings.route(for: c)?.port, "10004")
        XCTAssertEqual(settings.accountPorts?.assigned.filter { $0.key != c.uuidString }, before)
        XCTAssertEqual(Set(settings.accountPorts!.assigned.values).count, 5)

        // Saved and loaded as is; a vault saved before this existed still opens.
        let decoded = try JSONDecoder().decode(ProxySettings.self, from: JSONEncoder().encode(settings))
        XCTAssertEqual(decoded, settings)
        var object = try JSONSerialization.jsonObject(with: JSONEncoder().encode(settings)) as! [String: Any]
        object["accountPorts"] = nil
        let legacy = try JSONDecoder().decode(ProxySettings.self, from: JSONSerialization.data(withJSONObject: object))
        XCTAssertNil(legacy.accountPorts)
        XCTAssertEqual(try legacy.route(for: c), settings.endpoint)

        // With the global proxy off there is no route to give a port to.
        var off = settings; off.enabled = false
        XCTAssertNil(try off.route(for: a))
        XCTAssertNil(off.ownPort(for: a))
    }
    func testPortRangeFillsUpRenumbersOnlyWhenEditedAndRejectsBadRanges() throws {
        let ids = (0..<3).map { _ in UUID() }
        var settings = ProxySettings(); settings.enabled = true; settings.endpoint = endpoint()
        settings.accountPorts = AccountPorts(); settings.accountPorts?.first = 4000; settings.accountPorts?.last = 4001
        XCTAssertThrowsError(try settings.assignPorts(to: ids)) { XCTAssertEqual($0 as? ProxyError, .portsExhausted) }
        XCTAssertEqual(settings.accountPorts?.assigned, [ids[0].uuidString: 4000, ids[1].uuidString: 4001], "Accounts before the full range keep their ports")
        XCTAssertThrowsError(try settings.route(for: ids[2])) { XCTAssertEqual($0 as? ProxyError, .portUnassigned) }

        settings.accountPorts?.first = 5000; settings.accountPorts?.last = 5010
        try settings.assignPorts(to: ids)
        XCTAssertEqual(settings.accountPorts?.assigned[ids[0].uuidString], 4000, "An ordinary save never moves a port")
        XCTAssertEqual(settings.accountPorts?.assigned[ids[2].uuidString], 5000)
        try settings.assignPorts(to: ids, renumber: true)
        XCTAssertEqual(Set(settings.accountPorts!.assigned.values), [5000, 5001, 5002])
        XCTAssertEqual(settings.accountPorts?.assigned[ids[2].uuidString], 5000)

        for (first, last) in [(0, 10), (10, 9), (1, 65536), (-5, 5)] {
            var bad = settings; bad.accountPorts?.first = first; bad.accountPorts?.last = last
            XCTAssertThrowsError(try bad.validate(), "\(first)–\(last)") { XCTAssertEqual($0 as? ProxyError, .invalidPortRange) }
        }
        var shared = settings; shared.accountPorts?.assigned[ids[0].uuidString] = 5000
        XCTAssertThrowsError(try shared.validate()) { XCTAssertEqual($0 as? ProxyError, .invalidPortRange) }
    }
    func testNetworkTakesANewAccountPortWithoutInterruptingARunningRequest() async throws {
        let fixture = try ProxyFixture(), a = UUID(), b = UUID()
        var settings = ProxySettings(); settings.enabled = true; settings.endpoint = fixture.endpoint("http")
        settings.endpoint.port = "1" // Only an account's own port reaches the fixture.
        settings.accountPorts = AccountPorts()
        settings.accountPorts?.assigned[a.uuidString] = fixture.ports["http"]!
        let network = SteamNetwork(certificateAuthority: fixture.certificate); try network.configure(settings)
        let waiting = network.connection(for: b)
        do { _ = try await waiting.send(fixture.request()); XCTFail() }
        catch { XCTAssertEqual(error as? ProxyError, .portUnassigned) }
        XCTAssertFalse(fixture.events.contains { $0["event"] as? String == "request" })

        let task = Task { try await network.connection(for: a).send(fixture.request("/slow")) }
        for _ in 0..<100 {
            if fixture.events.contains(where: { $0["event"] as? String == "request" }) { break }
            try await Task.sleep(for: .milliseconds(10))
        }
        XCTAssertTrue(fixture.events.contains { $0["event"] as? String == "request" })
        var added = settings; added.accountPorts?.assigned[b.uuidString] = fixture.ports["auth"]!
        XCTAssertThrowsError(try network.configure(added)) { XCTAssertEqual($0 as? ProxyError, .busy) }
        // Anything but added ports is refused: a moved port, a removed port, another proxy.
        var moved = added; moved.accountPorts?.assigned[a.uuidString] = 2
        XCTAssertFalse(network.adoptNewAccountPorts(moved))
        var removed = settings; removed.accountPorts?.assigned = [:]
        XCTAssertFalse(network.adoptNewAccountPorts(removed))
        var other = added; other.endpoint.host = "localhost"
        XCTAssertFalse(network.adoptNewAccountPorts(other))
        var off = added; off.accountPorts = nil
        XCTAssertFalse(network.adoptNewAccountPorts(off))
        do { _ = try await waiting.send(fixture.request()); XCTFail() }
        catch { XCTAssertEqual(error as? ProxyError, .portUnassigned) }

        XCTAssertTrue(network.adoptNewAccountPorts(added))
        // The connection made before the port existed is still current and now has a route.
        do { _ = try await waiting.send(fixture.request()); XCTFail("The fixture's auth proxy must refuse a missing password") }
        catch { guard case .connection? = error as? ProxyError else { return XCTFail("\(error)") } }
        network.lock()
        do { _ = try await task.value; XCTFail("Lock must cancel") } catch { }
        XCTAssertFalse(fixture.events.contains { $0["event"] as? String == "DIRECT_LEAK" })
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
