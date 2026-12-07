import XCTest
import Darwin
@testable import VaultCore

final class BrowserProxyAllowListTests: XCTestCase {
    // Speak SOCKS directly so URL normalization cannot hide a policy bypass.
    private func connectStatus(_ relay: BrowserProxy, address: [UInt8], port: UInt16 = 443) throws -> UInt8? {
        let fd = socket(AF_INET, SOCK_STREAM, 0)
        guard fd >= 0 else { throw POSIXError(.EIO) }
        defer { close(fd) }
        var timeout = timeval(tv_sec: 3, tv_usec: 0)
        var enabled: Int32 = 1
        setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &timeout, socklen_t(MemoryLayout.size(ofValue: timeout)))
        setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &timeout, socklen_t(MemoryLayout.size(ofValue: timeout)))
        setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &enabled, socklen_t(MemoryLayout.size(ofValue: enabled)))
        var target = sockaddr_in()
        target.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        target.sin_family = sa_family_t(AF_INET)
        target.sin_port = relay.port.bigEndian
        target.sin_addr.s_addr = inet_addr("127.0.0.1")
        let connected = withUnsafePointer(to: &target) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                Darwin.connect(fd, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
            }
        }
        guard connected == 0 else { throw POSIXError(.EIO) }
        func write(_ bytes: [UInt8]) throws {
            try bytes.withUnsafeBytes { raw in
                var offset = 0
                while offset < raw.count {
                    let count = send(fd, raw.baseAddress!.advanced(by: offset), raw.count - offset, 0)
                    guard count > 0 else { throw POSIXError(.EIO) }
                    offset += count
                }
            }
        }
        func read(_ count: Int) -> [UInt8]? {
            var bytes = [UInt8](repeating: 0, count: count)
            let complete = bytes.withUnsafeMutableBytes { raw in
                var offset = 0
                while offset < count {
                    let received = recv(fd, raw.baseAddress!.advanced(by: offset), count - offset, 0)
                    if received <= 0 { return false }
                    offset += received
                }
                return true
            }
            return complete ? bytes : nil
        }
        try write([5, 1, 0])
        guard read(2) == [5, 0] else { throw POSIXError(.EIO) }
        try write([5, 1, 0] + address + [UInt8(port >> 8), UInt8(port & 255)])
        return read(10)?[1]
    }

    private func domain(_ host: String) -> [UInt8] {
        let bytes = Array(host.utf8)
        return [3, UInt8(bytes.count)] + bytes
    }

    func testSteamHostsMatchExactAndWildcardRulesThroughEveryProxyKind() throws {
        let fixture = try ProxyFixture()
        let hosts = ["steamcommunity.com", "api.steampowered.com", "cm1.steamserver.net",
                     "a.b.steamcontent.com", "API.STEAMPOWERED.COM."]
        for kind in ["http", "auth", "https", "socks", "socks_auth"] {
            let relay = try BrowserProxy(endpoint: fixture.endpoint(kind), certificateAuthority: fixture.certificate,
                                         allowedHosts: BrowserProxy.steamAllowedHosts)
            defer { relay.stop() }
            XCTAssertNil(relay.destinationAudit)
            relay.enableDestinationAudit()
            for host in hosts {
                XCTAssertEqual(try connectStatus(relay, address: domain(host)), 0, "\(kind): \(host)")
            }
            XCTAssertEqual(relay.destinationAudit, hosts)
        }
        XCTAssertEqual(fixture.events.filter { ["connect", "socks"].contains($0["event"] as? String ?? "") }.count, 25)
        XCTAssertFalse(fixture.events.contains { $0["event"] as? String == "DIRECT_LEAK" })
    }

    func testRejectedHostsNeverReachUpstreamAndDoNotPoisonAllowedConnections() throws {
        let fixture = try ProxyFixture()
        let relay = try BrowserProxy(endpoint: fixture.endpoint("http"), allowedHosts: BrowserProxy.steamAllowedHosts)
        defer { relay.stop() }
        let denied = ["example.com", "steampowered.com", "evilsteampowered.com", "api.steampowered.com.evil.test",
                      "steamcommunity.com.evil.test", "sub.steamcommunity.com", "127.0.0.1", "localhost"]
        for host in denied {
            XCTAssertEqual(try connectStatus(relay, address: domain(host)), 2, host)
        }
        XCTAssertEqual(try connectStatus(relay, address: [1, 127, 0, 0, 1]), 2)
        XCTAssertEqual(try connectStatus(relay, address: [4] + Array(repeating: 0, count: 15) + [1]), 2)
        let malformed = [".steampowered.com", "a..steampowered.com", "-a.steampowered.com",
                         "a-.steampowered.com", "a.steampowered.com..", "api.steampowered.com\0.evil",
                         "api.steampowered.com/", "api.steampowered.com\n", String(repeating: "a", count: 64) + ".steampowered.com"]
        for host in malformed {
            XCTAssertNotEqual(try connectStatus(relay, address: domain(host)), 0, "Malformed host accepted")
        }
        XCTAssertTrue(fixture.events.isEmpty, "Denied destinations must not contact even the upstream proxy")
        XCTAssertEqual(try connectStatus(relay, address: domain("api.steampowered.com")), 0)
        XCTAssertEqual(fixture.events.filter { $0["event"] as? String == "connect" }.count, 1)
    }

    func testEmptyListDeniesEverythingAndDefaultRemainsUnrestricted() throws {
        let fixture = try ProxyFixture()
        let restricted = try BrowserProxy(endpoint: fixture.endpoint("http"), allowedHosts: [])
        defer { restricted.stop() }
        XCTAssertEqual(try connectStatus(restricted, address: domain("api.steampowered.com")), 2)
        XCTAssertTrue(fixture.events.isEmpty)
        let unrestricted = try BrowserProxy(endpoint: fixture.endpoint("http"))
        defer { unrestricted.stop() }
        XCTAssertEqual(try connectStatus(unrestricted, address: domain("example.com")), 0)
        XCTAssertEqual(try connectStatus(unrestricted, address: [1, 127, 0, 0, 1]), 0)
    }

    func testInvalidRulesFailAtCreationInsteadOfOpeningAnUnrestrictedRelay() throws {
        let fixture = try ProxyFixture()
        for rule in ["", "*", "*steamcommunity.com", "https://steamcommunity.com", "steamcommunity.com:443",
                     "steamcommunity.com\nexample.com", "steamcommunity.com\0example.com", ".steamcommunity.com",
                     "a..steamcommunity.com", "-a.steamcommunity.com"] {
            XCTAssertThrowsError(try BrowserProxy(endpoint: fixture.endpoint("http"), allowedHosts: [rule]))
        }
    }

    func testBlockedHostsAreRefusedOnAnUnrestrictedRelayWithoutReachingUpstream() throws {
        let fixture = try ProxyFixture()
        let relay = try BrowserProxy(endpoint: fixture.endpoint("http"), blockedHosts: BrowserProxy.steamMediaHosts)
        defer { relay.stop() }
        XCTAssertEqual(relay.blockedHosts.count, 8)
        relay.enableDestinationAudit()
        for host in BrowserProxy.steamMediaHosts + ["SHARED.AKAMAI.STEAMSTATIC.COM", "video.fastly.steamstatic.com."] {
            XCTAssertEqual(try connectStatus(relay, address: domain(host)), 2, host)
        }
        XCTAssertTrue(fixture.events.isEmpty, "Blocked destinations must not contact even the upstream proxy")
        XCTAssertEqual(relay.destinationAudit, [])
        // Page code, sign-in, captcha and lookalike names keep the usual route.
        let open = ["store.akamai.steamstatic.com", "cdn.akamai.steamstatic.com", "community.fastly.steamstatic.com",
                    "avatars.akamai.steamstatic.com", "store.steampowered.com", "js.hcaptcha.com", "steamstatic.com",
                    "xshared.akamai.steamstatic.com", "a.shared.akamai.steamstatic.com",
                    "shared.akamai.steamstatic.com.evil.test", "example.com"]
        for host in open {
            XCTAssertEqual(try connectStatus(relay, address: domain(host)), 0, host)
        }
        XCTAssertEqual(try connectStatus(relay, address: [1, 127, 0, 0, 1]), 0)
        XCTAssertEqual(relay.destinationAudit, open + ["127.0.0.1"])
        XCTAssertEqual(fixture.events.filter { $0["event"] as? String == "connect" }.count, open.count + 1)
    }

    func testBlockedHostsWinOverAllowedHostsAndWildcardsBlockSubdomainsOnly() throws {
        let fixture = try ProxyFixture()
        let relay = try BrowserProxy(endpoint: fixture.endpoint("http"), allowedHosts: ["*.steamstatic.com", "*.steampowered.com"],
                                     blockedHosts: ["shared.akamai.steamstatic.com", "*.video.steamstatic.com"])
        defer { relay.stop() }
        for host in ["shared.akamai.steamstatic.com", "a.video.steamstatic.com", "example.com"] {
            XCTAssertEqual(try connectStatus(relay, address: domain(host)), 2, host)
        }
        XCTAssertEqual(try connectStatus(relay, address: [1, 127, 0, 0, 1]), 2)
        XCTAssertTrue(fixture.events.isEmpty)
        for host in ["store.akamai.steamstatic.com", "video.steamstatic.com", "store.steampowered.com"] {
            XCTAssertEqual(try connectStatus(relay, address: domain(host)), 0, host)
        }
    }

    func testInvalidBlockedRulesFailAtCreationAndOtherRelaysBlockNothing() throws {
        let fixture = try ProxyFixture()
        for rule in ["", "*", "https://shared.akamai.steamstatic.com", "shared.akamai.steamstatic.com:443",
                     "shared.akamai.steamstatic.com\nexample.com", "shared.akamai.steamstatic.com\0x", "a..steamstatic.com"] {
            XCTAssertThrowsError(try BrowserProxy(endpoint: fixture.endpoint("http"), blockedHosts: [rule]), rule)
        }
        let plain = try BrowserProxy(endpoint: fixture.endpoint("http"))
        defer { plain.stop() }
        XCTAssertEqual(plain.blockedHosts, [])
        XCTAssertEqual(try connectStatus(plain, address: domain("shared.akamai.steamstatic.com")), 0)
    }

    func testAccountBrowsersBlockOnlyPictureAndTrailerHosts() throws {
        XCTAssertEqual(Set(BrowserProxy.steamMediaHosts), [
            "shared.akamai.steamstatic.com", "shared.fastly.steamstatic.com", "shared.cloudflare.steamstatic.com", "shared.steamstatic.com",
            "video.akamai.steamstatic.com", "video.fastly.steamstatic.com", "video.cloudflare.steamstatic.com", "video.steamstatic.com"])
        let service = try String(contentsOf: URL(fileURLWithPath: #filePath).deletingLastPathComponent()
            .appendingPathComponent("../../Sources/VaultApp/AccountBrowserService.swift"), encoding: .utf8)
        XCTAssertTrue(service.contains("BrowserProxy(endpoint: endpoint, blockedHosts: BrowserProxy.steamMediaHosts)"))
    }

    func testRestrictedRelayStillCarriesEndToEndTLS() async throws {
        let fixture = try ProxyFixture()
        let relay = try BrowserProxy(endpoint: fixture.endpoint("socks_auth"), allowedHosts: BrowserProxy.steamAllowedHosts)
        defer { relay.stop() }
        let network = SteamNetwork(certificateAuthority: fixture.certificate)
        var settings = ProxySettings()
        settings.enabled = true
        settings.endpoint.host = "127.0.0.1"
        settings.endpoint.port = String(relay.port)
        settings.endpoint.kind = .socks5
        try network.configure(settings)
        let (_, response) = try await network.connection().send(URLRequest(url: URL(string: "https://api.steampowered.com/")!))
        XCTAssertEqual(response.statusCode, 200)
        XCTAssertFalse(fixture.events.contains { $0["event"] as? String == "DIRECT_LEAK" })
    }

    func testExplicitDirectRelayConnectsOnlyToAnAllowedHost() async throws {
        let fixture = try ProxyFixture()
        let relay = try BrowserProxy(endpoint: nil, allowedHosts: ["localhost"])
        defer { relay.stop() }
        XCTAssertEqual(try connectStatus(relay, address: domain("localhost"), port: UInt16(fixture.ports["bridge"]!)), 0)
        XCTAssertEqual(try connectStatus(relay, address: domain("example.com")), 2)
        XCTAssertThrowsError(try BrowserProxy(endpoint: nil))
    }
}
