import XCTest
@testable import VaultCore

final class CredentialSteamTests: XCTestCase {
    let steamID = "76561198000000001"
    private func bytes(_ value: String) -> CredentialBytes { CredentialBytes(copying: Data(value.utf8)) }
    private func text(_ value: CredentialBytes) -> String { value.withBytes { String(decoding: $0, as: UTF8.self) } }
    private func network(_ fixture: ProxyFixture) throws -> SteamNetwork {
        let network = SteamNetwork(certificateAuthority: fixture.certificate)
        var settings = CredentialProxySettings(); settings.enabled = true
        settings.endpoint = try CredentialProxyEndpoint(kind: .socks5, host: "127.0.0.1", port: UInt16(fixture.ports["socks"]!))
        try network.configure(settings); return network
    }
    func testPercentEncodingPreservesBinaryAndRepeatedFormKeys() throws {
        let body = try CredentialForm.encode([("refresh_token", bytes("a+b c/=&é")), ("ck[]", bytes("one")), ("ck[]", CredentialBytes(copying: Data([0,255])))])
        XCTAssertEqual(text(body), "refresh_token=a%2Bb%20c%2F%3D%26%C3%A9&ck[]=one&ck[]=%00%FF")
        XCTAssertThrowsError(try CredentialForm.encode([("x&injected", bytes("test"))]))
        XCTAssertTrue(try CredentialForm.encode([]).count == 0)
    }
    func testCookieCompatibilityCSRFReplacementIsolationAndErasure() throws {
        let token = bytes("fixture-access"), csrf = bytes("fixture-session")
        let session = try CredentialWebSession(steamID: steamID, accessToken: token, sessionID: csrf)
        token.zeroize(); csrf.zeroize()
        let legacy = WebSession(steamID: steamID, accessToken: "fixture-access", refreshToken: "never-in-cookies", sessionID: "fixture-session")
        XCTAssertEqual(try text(session.cookieHeader(mobile: false)), legacy.cookieHeader(mobile: false))
        XCTAssertEqual(try text(session.cookieHeader(mobile: true)), legacy.cookieHeader(mobile: true))
        let before = try session.cookieHeader(mobile: false)
        try session.replaceAccessToken(bytes("replacement-access")); try session.replaceSessionID(bytes("replacement-session"))
        XCTAssertEqual(try text(session.sessionID()), "replacement-session")
        XCTAssertTrue(try text(session.cookieHeader(mobile: false)).contains("replacement-access"))
        XCTAssertFalse(text(before).contains("replacement"))
        let other = try CredentialWebSession(steamID: "76561198000000002", accessToken: bytes("other-access"))
        XCTAssertFalse(try text(other.cookieHeader(mobile: false)).contains("replacement-access"))
        session.zeroize()
        XCTAssertThrowsError(try session.cookieHeader(mobile: false)); XCTAssertThrowsError(try session.sessionID())
        XCTAssertThrowsError(try session.replaceAccessToken(bytes("new")))
        XCTAssertFalse(String(reflecting: other).contains("other-access")); XCTAssertTrue(Mirror(reflecting: other).children.isEmpty)
        XCTAssertEqual(try other.sessionID().count, 24)
        for invalid in ["", "bad;cookie", "bad\nvalue", "bad%value"] {
            XCTAssertThrowsError(try CredentialWebSession(steamID: steamID, accessToken: bytes(invalid)))
        }
    }
    func testMintUsesExistingProtocolWithoutRenewalAndReturnsOwnedBytes() async throws {
        let fixture = try ProxyFixture(), network = try network(fixture)
        let token = try await SteamAuth.refreshAccessToken(refreshToken: bytes("fixture+refresh token"), steamID: steamID, connection: network.connection(for: UUID()))
        XCTAssertEqual(text(token), "fixture-access")
        let form = fixture.events.first { $0["event"] as? String == "fixture_form" }?["body"] as? String
        XCTAssertEqual(form, "refresh_token=fixture%2Brefresh%20token&steamid=76561198000000001&renewal_type=0")
        token.zeroize(); XCTAssertEqual(token.count, 0)
        XCTAssertFalse(fixture.events.contains { $0["event"] as? String == "DIRECT_LEAK" })
    }
    func testMintRejectsInvalidAndRefusedResponsesWithoutEchoingSecrets() async throws {
        let fixture = try ProxyFixture(), network = try network(fixture)
        for mode in ["empty", "missing", "null", "wrong-type", "duplicate", "malformed", "control", "error", "oversized", "http"] {
            do {
                _ = try await SteamAuth.refreshAccessToken(refreshToken: bytes("fixture-" + mode), steamID: steamID, connection: network.connection())
                XCTFail(mode)
            } catch {
                XCTAssertEqual(error as? CredentialSteamError, mode == "http" ? .http(403) : .sessionExpired, mode)
                XCTAssertFalse(String(reflecting: error).contains("FIXTURE_SECRET_CANARY"))
            }
        }
    }
    func testByteConfirmationSigningMatchesExistingMathAndRejectsErasedSecret() throws {
        let data = Data([1,2,3,4,128,255]), secret = CredentialBytes(copying: data)
        for tag in ["conf", "accept", "reject", String(repeating: "x", count: 40)] {
            let signature = try SteamGuard.confirmationKey(identitySecret: secret, time: 1_700_000_000, tag: tag)
            XCTAssertEqual(text(signature), SteamGuard.confirmationKey(identitySecret: data, time: 1_700_000_000, tag: tag))
            signature.zeroize(); XCTAssertEqual(signature.count, 0)
        }
        secret.zeroize()
        XCTAssertThrowsError(try SteamGuard.confirmationKey(identitySecret: secret, time: 1, tag: "conf"))
    }
    func testConfirmationListSingleAndBatchRequestsPreserveCorrelationAndNonceBytes() async throws {
        let fixture = try ProxyFixture(), network = try network(fixture)
        let session = try CredentialWebSession(steamID: steamID, accessToken: bytes("fixture-access"), sessionID: bytes("fixture-session"))
        let client = CredentialSteamConfirmations(session: session, identitySecret: bytes("fixture-identity"), deviceID: "fixture-list", connection: network.connection(for: UUID()))
        let list = try await client.fetch(time: 1)
        XCTAssertEqual(list.map(\.id), ["123", "124"]); XCTAssertEqual(list.map(\.creatorID), ["789", "790"])
        XCTAssertTrue(list.allSatisfy { $0.kind == .trade })
        XCTAssertEqual(list.map { text($0.nonce) }, ["456", "18446744073709551615"])
        try await client.respond([list[0]], accept: true, time: 2)
        try await client.respond(list, accept: false, time: 3)
        let requests = fixture.events.filter { $0["event"] as? String == "request" }
        XCTAssertEqual(requests.count, 3)
        XCTAssertTrue((requests[1]["request"] as? String)?.hasPrefix("GET /mobileconf/ajaxop?op=allow&") == true)
        XCTAssertTrue((requests[1]["request"] as? String)?.contains("tag=accept&cid=123&ck=456") == true)
        XCTAssertTrue((requests[2]["request"] as? String)?.hasPrefix("POST /mobileconf/multiajaxop ") == true)
        let form = fixture.events.last { $0["event"] as? String == "fixture_form" }?["body"] as? String
        XCTAssertTrue(form?.hasPrefix("op=cancel&") == true)
        XCTAssertTrue(form?.contains("tag=reject&cid[]=123&ck[]=456&cid[]=124&ck[]=18446744073709551615") == true)
        XCTAssertTrue(requests.allSatisfy { ($0["headers"] as? String)?.contains("mobileClient=android") == true })
        list.forEach { $0.zeroize() }; XCTAssertTrue(list.allSatisfy { $0.nonce.count == 0 })
        client.zeroize()
        do { _ = try await client.fetch(time: 4); XCTFail() } catch { XCTAssertEqual(error as? CredentialSteamError, .invalidInput) }
    }
    func testConfirmationErrorsRemainFixedAndNeedAuthDoesNotRequireSuccessField() async throws {
        let fixture = try ProxyFixture(), network = try network(fixture)
        let session = try CredentialWebSession(steamID: steamID, accessToken: bytes("fixture-access"))
        for (mode, expected) in [("needauth", CredentialSteamError.sessionExpired), ("login", .sessionExpired), ("forbidden", .sessionExpired), ("error", .rejected), ("malformed", .badResponse)] {
            let client = CredentialSteamConfirmations(session: session, identitySecret: bytes("fixture-identity"), deviceID: "fixture-" + mode, connection: network.connection())
            do { _ = try await client.fetch(time: 1); XCTFail(mode) }
            catch { XCTAssertEqual(error as? CredentialSteamError, expected); XCTAssertFalse(error.localizedDescription.contains("FIXTURE_SECRET_CANARY")) }
            do { try await client.respond([CredentialConfirmation(id: "123", nonce: bytes("456"), type: 2)], accept: true, time: 2); XCTFail(mode) }
            catch { XCTAssertEqual(error as? CredentialSteamError, expected); XCTAssertFalse(error.localizedDescription.contains("FIXTURE_SECRET_CANARY")) }
        }
    }
}
