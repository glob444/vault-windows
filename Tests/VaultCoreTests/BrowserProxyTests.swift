import XCTest
import Darwin
import Darwin
@testable import VaultCore

final class BrowserProxyTests: XCTestCase {
    private func client(_ relay: BrowserProxy, fixture: ProxyFixture) throws -> SteamNetwork {
        let network = SteamNetwork(certificateAuthority: fixture.certificate)
        var settings = ProxySettings(); settings.enabled = true
        settings.endpoint.kind = .socks5; settings.endpoint.host = "127.0.0.1"; settings.endpoint.port = String(relay.port)
        try network.configure(settings)
        return network
    }
    func testBrowserTunnelSupportsAllSavedProxyKindsAndKeepsTLSAndCredentialsSeparate() async throws {
        let fixture = try ProxyFixture()
        for kind in ["http", "auth", "https", "socks", "socks_auth"] {
            let relay = try BrowserProxy(endpoint: fixture.endpoint(kind), certificateAuthority: fixture.certificate)
            let network = try client(relay, fixture: fixture)
            let (data, response) = try await network.connection().send(fixture.request())
            XCTAssertEqual(response.statusCode, 200, kind)
            XCTAssertTrue(String(decoding: data, as: UTF8.self).contains("success"), kind)
            relay.stop()
        }
        let requests = fixture.events.filter { $0["event"] as? String == "request" }
        XCTAssertEqual(requests.count, 5)
        XCTAssertTrue(requests.allSatisfy { !($0["headers"] as! String).lowercased().contains("proxy-authorization") })
        let socks = fixture.events.filter { $0["event"] as? String == "socks" }
        XCTAssertEqual(socks.count, 2)
        XCTAssertTrue(socks.allSatisfy { $0["address_type"] as? Int == 3 && $0["host"] as? String == "vault-proxy-test.invalid" })
        XCTAssertFalse(fixture.events.contains { $0["event"] as? String == "DIRECT_LEAK" })
    }
    func testRejectBadCredentialsUntrustedHTTPSAndOfflineProxyNeverGoDirect() async throws {
        let fixture = try ProxyFixture()
        for kind in ["reject", "auth", "socks_auth", "https", "offline"] {
            var endpoint = fixture.endpoint(kind == "offline" ? "http" : kind, password: "incorrect")
            if kind == "offline" { endpoint.port = "1" }
            let relay = try BrowserProxy(endpoint: endpoint) // No fixture CA: HTTPS proxy must fail trust.
            let network = try client(relay, fixture: fixture)
            do { _ = try await network.connection().send(fixture.request(sentinel: true)); XCTFail(kind) } catch { }
            relay.stop()
        }
        XCTAssertFalse(fixture.events.contains { $0["event"] as? String == "DIRECT_LEAK" })
    }
    func testLockClosesActiveTunnelsAndOtherAccountRelayStillWorks() async throws {
        let fixture = try ProxyFixture()
        let first = try BrowserProxy(endpoint: fixture.endpoint("http"))
        let second = try BrowserProxy(endpoint: fixture.endpoint("socks_auth"))
        let network = try client(first, fixture: fixture), other = try client(second, fixture: fixture)
        let pending = Task { try await network.connection().send(fixture.request("/slow")) }
        for _ in 0..<100 {
            if fixture.events.contains(where: { ($0["request"] as? String)?.contains("/slow") == true }) { break }
            try await Task.sleep(for: .milliseconds(20))
        }
        first.stop()
        do { _ = try await pending.value; XCTFail("Stopped proxy retained its tunnel") } catch { }
        do { _ = try await network.connection().send(fixture.request(sentinel: true)); XCTFail("Stopped proxy accepted a new request") } catch { }
        let (_, response) = try await other.connection().send(fixture.request())
        XCTAssertEqual(response.statusCode, 200)
        second.stop()
        XCTAssertFalse(fixture.events.contains { $0["event"] as? String == "DIRECT_LEAK" })
    }
    func testIPv6TargetStaysInsideUpstreamProxy() async throws {
        let fixture = try ProxyFixture()
        let relay = try BrowserProxy(endpoint: fixture.endpoint("http"))
        let network = try client(relay, fixture: fixture)
        let request = URLRequest(url: URL(string: "https://[::1]:\(fixture.ports["direct6"]!)/")!)
        let (_, response) = try await network.connection().send(request)
        XCTAssertEqual(response.statusCode, 200)
        XCTAssertFalse(fixture.events.contains { $0["event"] as? String == "DIRECT_LEAK" })
        relay.stop()
    }
    func testChromeProxyFlagsHaveNoCredentialsOrDirectFallback() {
        let profile = URL(fileURLWithPath: "/tmp/fixture-account")
        let page = URL(string: "https://steamcommunity.com/")!
        let args = AccountBrowser.arguments(profile: profile, extensionDirectory: nil, url: page, proxyPort: 1234, bridgePort: 4321)
        XCTAssertTrue(args.contains("--proxy-server=socks5://127.0.0.1:1234"))
        XCTAssertTrue(args.contains("--proxy-bypass-list=<-loopback>;http://127.0.0.1:4321"))
        XCTAssertTrue(args.contains("--host-resolver-rules=MAP * ~NOTFOUND, EXCLUDE 127.0.0.1"))
        XCTAssertTrue(args.contains("--disable-quic"))
        XCTAssertTrue(args.contains("--webrtc-ip-handling-policy=disable_non_proxied_udp"))
        XCTAssertFalse(args.joined().contains("direct://"))
        XCTAssertTrue(AccountBrowser.matchesNetwork(arguments: args, expected: args))
        XCTAssertFalse(AccountBrowser.matchesNetwork(arguments: AccountBrowser.arguments(profile: profile, extensionDirectory: nil, url: page), expected: args))
        XCTAssertFalse(AccountBrowser.matchesNetwork(arguments: args, expected: AccountBrowser.arguments(profile: profile, extensionDirectory: nil, url: page, proxyPort: 1235, bridgePort: 4321)))
    }
    // Foundation's waitUntilExit can miss the exit notification of a short-lived
    // headless Chrome process. Bound fixture cleanup so it cannot stall the suite.
    private func stopTestBrowser(_ process: Process) {
        guard process.isRunning else { return }
        process.terminate()
        let deadline = Date().addingTimeInterval(2)
        while process.isRunning && Date() < deadline { Thread.sleep(forTimeInterval: 0.02) }
        if process.isRunning { kill(process.processIdentifier, SIGKILL) }
    }

    func testRealChromeLoadsPagesAndSubresourcesThroughAuthenticatedProxyAndFailsClosed() async throws {
        let chrome = URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent()
            .appendingPathComponent("build/TestBrowser/Google Chrome for Testing.app/Contents/MacOS/Google Chrome for Testing")
        guard FileManager.default.isExecutableFile(atPath: chrome.path) else { throw XCTSkip("Chrome for Testing is not installed") }
        let fixture = try ProxyFixture()
        func browse(_ relay: BrowserProxy, url: URL, bridgePort: UInt16? = nil,
                    observed: @escaping ([String: Any]) -> Bool) async throws {
            let profile = fixture.root.appendingPathComponent("chrome-" + UUID().uuidString)
            let process = Process()
            process.executableURL = chrome
            let allowed = Set(["HOME", "USER", "LOGNAME", "TMPDIR", "PATH", "LANG", "LC_ALL"])
            process.environment = ProcessInfo.processInfo.environment.filter { allowed.contains($0.key) }
            process.arguments = Array(AccountBrowser.arguments(profile: profile, extensionDirectory: nil, url: url,
                proxyPort: relay.port, bridgePort: bridgePort).dropLast()) + ["--headless=new", url.absoluteString]
            process.standardInput = FileHandle.nullDevice
            process.standardOutput = FileHandle.nullDevice; process.standardError = FileHandle.nullDevice
            let start = fixture.events.count
            try process.run()
            defer { stopTestBrowser(process) }
            for _ in 0..<100 {
                if fixture.events.dropFirst(start).contains(where: observed) { return }
                try await Task.sleep(for: .milliseconds(100))
            }
            XCTFail("Chrome did not complete the local fixture check: " + url.path)
        }
        for kind in ["auth", "socks_auth", "https"] {
            let relay = try BrowserProxy(endpoint: fixture.endpoint(kind), certificateAuthority: fixture.certificate)
            try await browse(relay, url: URL(string: "http://vault-proxy-test.invalid/browser")!) {
                ($0["request"] as? String)?.contains("/complete?resource=ok&candidates=0") == true
            }
            if kind == "auth" {
                let port = UInt16(fixture.ports["bridge"]!)
                try await browse(relay, url: URL(string: "http://127.0.0.1:\(port)/browser/capture")!, bridgePort: port) {
                    $0["event"] as? String == "bridge_request"
                }
            }
            relay.stop()
        }
        let rejected = try BrowserProxy(endpoint: fixture.endpoint("reject"))
        try await browse(rejected, url: URL(string: "http://127.0.0.1:\(fixture.ports["direct"]!)/must-not-connect")!) {
            $0["event"] as? String == "connect" && $0["kind"] as? String == "reject"
        }
        rejected.stop()
        XCTAssertFalse(fixture.events.contains { $0["event"] as? String == "DIRECT_LEAK" })
        XCTAssertFalse(fixture.events.contains { $0["event"] as? String == "UDP_LEAK" })
        XCTAssertTrue(fixture.events.contains { ($0["request"] as? String)?.contains("/asset") == true })
        XCTAssertTrue(fixture.events.filter { $0["event"] as? String == "browser_request" }.allSatisfy {
            !($0["headers"] as! String).lowercased().contains("proxy-authorization")
        })
    }
}
