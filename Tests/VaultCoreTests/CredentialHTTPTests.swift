import XCTest
@testable import VaultCore

final class CredentialHTTPTests: XCTestCase {
    private func bytes(_ text: String) -> CredentialBytes { CredentialBytes(copying: Data(text.utf8)) }
    private func decoded(_ bytes: CredentialBytes) -> String { bytes.withBytes { String(decoding: $0, as: UTF8.self) } }
    private func endpoint(_ fixture: ProxyFixture, _ kind: String, password: String = "fixture-password") throws -> CredentialProxyEndpoint {
        let legacy = fixture.endpoint(kind, password: password)
        return try CredentialProxyEndpoint(kind: legacy.kind, host: legacy.host, port: UInt16(legacy.port)!,
            username: bytes(legacy.username), password: bytes(legacy.password))
    }
    private func network(_ fixture: ProxyFixture, _ kind: String, password: String = "fixture-password") throws -> SteamNetwork {
        let network = SteamNetwork(certificateAuthority: fixture.certificate)
        var settings = CredentialProxySettings(); settings.enabled = true; settings.endpoint = try endpoint(fixture, kind, password: password)
        try network.configure(settings); return network
    }
    func testRejectsCredentialSmugglingAndInjectionBeforeNetwork() throws {
        for url in ["http://example.test/", "https://user:password@example.test/", "https://example.test/?token=secret", "https://example.test/#secret"] {
            XCTAssertThrowsError(try CredentialHTTPRequest(url: URL(string: url)!))
        }
        let url = URL(string: "https://example.test/")!
        for query in ["x=secret#fragment", "x=bad\r\nHeader: secret", "x=bad\0tail", "x=bad value", "x=é"] {
            XCTAssertThrowsError(try CredentialHTTPRequest(url: url, query: bytes(query)))
        }
        for name in ["Host", "Proxy-Authorization", "Content-Length", "Transfer-Encoding", "bad:name", "bad name", "", "bad\nname"] {
            XCTAssertThrowsError(try CredentialHTTPRequest(url: url, headers: [.init(name, value: bytes("secret"))]))
        }
        for value in ["bad\rvalue", "bad\nvalue", "bad\0value"] {
            XCTAssertThrowsError(try CredentialHTTPRequest(url: url, headers: [.init("Cookie", value: bytes(value))]))
        }
        for method in ["", "GET\r\n", "GET /"] { XCTAssertThrowsError(try CredentialHTTPRequest(url: url, method: method)) }
        for timeout in [Double.nan, Double.infinity, 0, -1] { XCTAssertThrowsError(try CredentialHTTPRequest(url: url, timeout: timeout)) }
        XCTAssertThrowsError(try CredentialProxyEndpoint(kind: .http, host: "x", port: 80, username: bytes("a:b")))
        XCTAssertThrowsError(try CredentialProxyEndpoint(kind: .socks5, host: "x", port: 80, username: bytes("a"), password: bytes("b\0c")))
        XCTAssertThrowsError(try CredentialProxyEndpoint(kind: .http, host: "x", port: 80, password: bytes("secret")))
        XCTAssertThrowsError(try CredentialProxyEndpoint(kind: .http, host: "x", port: 0))
    }
    func testOwnedRequestSnapshotAndRedactedDescriptions() throws {
        let query = bytes("access_token=fixture-secret"), cookie = bytes("sessionid=fixture-cookie"), body = bytes("fixture-body")
        let request = try CredentialHTTPRequest(url: URL(string: "https://example.test/")!, query: query,
            headers: [.init("Cookie", value: cookie)], body: body)
        query.zeroize(); cookie.zeroize(); body.zeroize()
        XCTAssertTrue(decoded(request.urlBytes).contains("fixture-secret"))
        let copy = try request.snapshot(); request.zeroize()
        XCTAssertEqual(request.urlBytes.count, 0); XCTAssertEqual(request.headerBytes.count, 0); XCTAssertEqual(request.bodyBytes.count, 0)
        XCTAssertThrowsError(try request.snapshot()) { XCTAssertEqual($0 as? CredentialHTTPError, .erased) }
        XCTAssertTrue(decoded(copy.headerBytes).contains("fixture-cookie")); XCTAssertEqual(decoded(copy.bodyBytes), "fixture-body")
        XCTAssertFalse(String(reflecting: copy).contains("fixture")); XCTAssertTrue(Mirror(reflecting: copy).children.isEmpty)
        copy.zeroize(); XCTAssertEqual(copy.bodyBytes.count, 0)
    }
    func testRoutingMatchesLegacyAndNetworkOwnsItsCredentials() async throws {
        let fixture = try ProxyFixture(), network = SteamNetwork(certificateAuthority: fixture.certificate)
        let request = try CredentialHTTPRequest(url: fixture.request().url!)
        do { _ = try await network.connection().send(request); XCTFail() } catch { XCTAssertEqual(error as? ProxyError, .locked) }
        let customID = UUID(), directID = UUID(), inheritedID = UUID()
        var settings = CredentialProxySettings()
        let proxy = try endpoint(fixture, "auth")
        settings.accounts[customID] = .custom(proxy); settings.accounts[directID] = .direct
        XCTAssertNil(try settings.route(for: inheritedID)); XCTAssertNil(try settings.route(for: directID))
        XCTAssertThrowsError(try settings.route(for: nil)) { XCTAssertEqual($0 as? ProxyError, .sharedTrafficBlocked) }
        try network.configure(settings)
        proxy.zeroize() // Network must retain the explicitly configured authenticated route.
        let response = try await network.connection(for: customID).send(request)
        XCTAssertEqual(response.statusCode, 200)
        do { _ = try await network.connection().send(request); XCTFail() } catch { XCTAssertEqual(error as? ProxyError, .sharedTrafficBlocked) }
        let old = network.connection(for: customID)
        XCTAssertThrowsError(try network.configure(CredentialProxySettings()) { throw CredentialHTTPError.invalidRequest })
        let afterFailedSave = try await old.send(request)
        XCTAssertEqual(afterFailedSave.statusCode, 200)
        try network.configure(CredentialProxySettings())
        do { _ = try await old.send(request); XCTFail() } catch { XCTAssertEqual(error as? ProxyError, .changed) }
        network.lock()
        do { _ = try await network.connection().send(request); XCTFail() } catch { XCTAssertEqual(error as? ProxyError, .locked) }
    }
    func testByteRequestsKeepCookiesQueryAndBodyIntactAcrossAllProxyKinds() async throws {
        let fixture = try ProxyFixture()
        for kind in ["http", "auth", "https", "socks", "socks_auth"] {
            let network = try network(fixture, kind)
            let body = CredentialBytes(copying: Data([0,1,2,128,255]))
            let request = try CredentialHTTPRequest(url: fixture.request("/byte-echo").url!, query: bytes("access_token=fixture%2Btoken"),
                method: "POST", headers: [.init("Cookie", value: bytes("sessionid=fixture-session"))], body: body)
            let response = try await network.connection(for: UUID()).send(request)
            XCTAssertEqual(response.statusCode, 200)
            XCTAssertEqual(response.body.withBytes { Data($0) }, Data([0,1,2,128,255]))
            let cookies = try response.headerValues(named: "set-cookie")
            XCTAssertEqual(cookies.map(decoded), ["browserid=fixture-browser; Path=/", "steamCountry=fixture-country; Path=/"])
            response.zeroize(); XCTAssertEqual(response.body.count, 0); XCTAssertEqual(response.headers.count, 0)
            XCTAssertEqual(cookies.count, 2); cookies.forEach { $0.zeroize() }
        }
        let requests = fixture.events.filter { $0["event"] as? String == "request" }
        XCTAssertEqual(requests.count, 5)
        XCTAssertTrue(requests.allSatisfy { ($0["request"] as? String)?.contains("access_token=fixture%2Btoken") == true })
        XCTAssertTrue(requests.allSatisfy { ($0["headers"] as? String)?.contains("sessionid=fixture-session") == true })
        XCTAssertTrue(requests.allSatisfy { !(($0["headers"] as? String) ?? "").lowercased().contains("proxy-authorization") })
        XCTAssertTrue(fixture.events.filter { $0["event"] as? String == "socks" }.allSatisfy { $0["address_type"] as? Int == 3 })
        XCTAssertFalse(fixture.events.contains { $0["event"] as? String == "DIRECT_LEAK" })
    }
    func testTransportBoundsCompressionRedirectTLSAndNoDirectFallback() async throws {
        let fixture = try ProxyFixture(), network = try network(fixture, "http")
        let compressed = try await network.connection().send(CredentialHTTPRequest(url: fixture.request("/gzip").url!))
        XCTAssertEqual(decoded(compressed.body), #"{"success":true,"compressed":true}"#)
        for path in ["/gzip-over-limit", "/headers-over-limit", "/drop"] {
            do { _ = try await network.connection().send(CredentialHTTPRequest(url: fixture.request(path).url!)); XCTFail(path) }
            catch { guard case ProxyError.connection = error else { return XCTFail("Unexpected error") } }
        }
        let redirect = try await network.connection().send(CredentialHTTPRequest(url: fixture.request("/redirect").url!))
        XCTAssertEqual(redirect.statusCode, 302)
        for kind in ["reject", "auth", "socks_auth"] {
            let failed = try self.network(fixture, kind, password: "wrong")
            do { _ = try await failed.connection().send(CredentialHTTPRequest(url: fixture.request(sentinel: true).url!)); XCTFail(kind) } catch { }
        }
        let untrusted = SteamNetwork()
        var settings = CredentialProxySettings(); settings.enabled = true; settings.endpoint = try endpoint(fixture, "http")
        try untrusted.configure(settings)
        do { _ = try await untrusted.connection().send(CredentialHTTPRequest(url: fixture.request().url!)); XCTFail("Untrusted TLS succeeded") } catch { }
        XCTAssertFalse(fixture.events.contains { $0["event"] as? String == "DIRECT_LEAK" })
    }
    func testCancellationLockAndLegacyIsolation() async throws {
        let fixture = try ProxyFixture(), network = try network(fixture, "http")
        let old = network.connection()
        let request = try CredentialHTTPRequest(url: fixture.request("/slow").url!)
        let task = Task { try await old.send(request) }
        for _ in 0..<100 {
            if fixture.events.contains(where: { $0["event"] as? String == "request" }) { break }
            try await Task.sleep(for: .milliseconds(10))
        }
        XCTAssertTrue(fixture.events.contains { $0["event"] as? String == "request" })
        request.zeroize() // The active transfer owns its snapshot.
        var saved = false
        XCTAssertThrowsError(try network.configure(CredentialProxySettings()) { saved = true }) { XCTAssertEqual($0 as? ProxyError, .busy) }
        XCTAssertFalse(saved)
        network.lock()
        do { _ = try await task.value; XCTFail("Lock failed to cancel") } catch { }
        try network.configure(CredentialProxySettings())
        do { _ = try await network.connection().send(fixture.request()); XCTFail() } catch { XCTAssertEqual(error as? ProxyError, .unsupported) }
        try network.configure(ProxySettings())
        do { _ = try await network.connection().send(CredentialHTTPRequest(url: fixture.request().url!)); XCTFail() }
        catch { XCTAssertEqual(error as? ProxyError, .unsupported) }
    }
    func testBoundsHeaderBlocksAndCallerCancellation() async throws {
        let url = URL(string: "https://example.test/")!
        XCTAssertThrowsError(try CredentialHTTPRequest(url: url, query: CredentialBytes(copying: Data(repeating: 97, count: 65_537))))
        XCTAssertThrowsError(try CredentialHTTPRequest(url: url, body: CredentialBytes(copying: Data(repeating: 97, count: 8 * 1024 * 1024 + 1))))
        XCTAssertThrowsError(try CredentialHTTPRequest(url: url, headers: [.init("Cookie", value: CredentialBytes(copying: Data(repeating: 97, count: 128 * 1024)))]))
        let response = CredentialHTTPResponse(statusCode: 200, body: bytes(""), headers: bytes("HTTP/1.1 200 OK\r\nSet-Cookie: accepted=yes\r\n\r\nSet-Cookie: trailer=no\r\n"))
        XCTAssertEqual(try response.headerValues(named: "Set-Cookie").map(decoded), ["accepted=yes"])
        let malformed = CredentialHTTPResponse(statusCode: 200, body: bytes(""), headers: bytes("HTTP/1.1 200 OK\r\nSet-Cookie: secret-without-terminator"))
        XCTAssertThrowsError(try malformed.headerValues(named: "Set-Cookie")) { XCTAssertEqual($0 as? CredentialHTTPError, .invalidResponse) }
        let fixture = try ProxyFixture(), network = try network(fixture, "http")
        let request = try CredentialHTTPRequest(url: fixture.request("/slow").url!)
        let task = Task { try await network.connection().send(request) }
        for _ in 0..<100 {
            if fixture.events.contains(where: { $0["event"] as? String == "request" }) { break }
            try await Task.sleep(for: .milliseconds(10))
        }
        XCTAssertTrue(fixture.events.contains { $0["event"] as? String == "request" })
        task.cancel()
        do { _ = try await task.value; XCTFail("Cancelled request returned a response") } catch { }
        let next = try await network.connection().send(CredentialHTTPRequest(url: fixture.request().url!))
        XCTAssertEqual(next.statusCode, 200) // Cancellation must not poison another request.
    }
    func testByteRelayCredentialsAndAllowList() async throws {
        let fixture = try ProxyFixture()
        for kind in ["auth", "socks_auth", "https"] {
            let proxy = try endpoint(fixture, kind)
            let relay = try BrowserProxy(credentialEndpoint: proxy, certificateAuthority: fixture.certificate, allowedHosts: ["vault-proxy-test.invalid"])
            proxy.zeroize()
            XCTAssertNil(relay.endpoint)
            let network = SteamNetwork(certificateAuthority: fixture.certificate)
            var settings = CredentialProxySettings(); settings.enabled = true
            settings.endpoint = try CredentialProxyEndpoint(kind: .socks5, host: "127.0.0.1", port: relay.port)
            try network.configure(settings)
            let response = try await network.connection().send(CredentialHTTPRequest(url: fixture.request().url!))
            XCTAssertEqual(response.statusCode, 200)
            do { _ = try await network.connection().send(CredentialHTTPRequest(url: fixture.request(sentinel: true).url!)); XCTFail("Allow-list bypass") } catch { }
            relay.stop()
            do { _ = try await network.connection().send(CredentialHTTPRequest(url: fixture.request().url!)); XCTFail("Stopped relay connected") } catch { }
        }
        XCTAssertThrowsError(try BrowserProxy(credentialEndpoint: nil, allowedHosts: ["steamcommunity.com\nother.test"]))
        XCTAssertFalse(fixture.events.contains { $0["event"] as? String == "DIRECT_LEAK" })
    }
}
