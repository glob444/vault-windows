import XCTest
@testable import VaultCore

final class ConfirmationDetailsTests: XCTestCase {
    func testDetailsRequestBindsAccountAndConfirmationWithCorrectTag() throws {
        let session = WebSession(steamID: "76561198000000001", accessToken: "test-token", refreshToken: "test-refresh")
        let client = SteamConfirmations(session: session, identitySecret: Data([1, 2, 3]), deviceID: "android:test")
        let confirmation = Confirmation(id: "123456789", nonce: "987", type: 2)
        let request = try client.detailsRequest(for: confirmation, time: 1700000000)
        let parts = try XCTUnwrap(URLComponents(url: request.url!, resolvingAgainstBaseURL: false))
        let query = Dictionary(uniqueKeysWithValues: parts.queryItems!.map { ($0.name, $0.value!) })
        XCTAssertEqual(parts.host, "steamcommunity.com")
        XCTAssertEqual(parts.path, "/mobileconf/detailspage/123456789")
        XCTAssertEqual(query["a"], session.steamID)
        XCTAssertEqual(query["tag"], "details")
        XCTAssertEqual(query["k"], SteamGuard.confirmationKey(identitySecret: Data([1, 2, 3]), time: 1700000000, tag: "details"))
        XCTAssertEqual(request.value(forHTTPHeaderField: "Cookie"), session.cookieHeader)
        XCTAssertFalse(request.url!.absoluteString.contains("test-token"))
        XCTAssertThrowsError(try client.detailsRequest(for: Confirmation(id: "../ajaxop", nonce: "1", type: 2), time: 1))
    }

    func testDetailPageAndLegacyJSONKeepFullTradeMarkup() throws {
        let html = #"<div class="mobileconf_details"><div class="tradeoffer">You give: Key<br>You receive: Metal</div></div>"#
        let page = try ConfirmationDetails.parse(Data(html.utf8), responseURL: nil)
        XCTAssertEqual(page.html, html)
        let json = try JSONSerialization.data(withJSONObject: ["success": true, "html": html])
        XCTAssertEqual(try ConfirmationDetails.parse(json, responseURL: nil), page)
        XCTAssertTrue(page.readOnlyHTML.contains(html))
        XCTAssertTrue(page.readOnlyHTML.contains("script-src 'none'"))
        XCTAssertTrue(page.readOnlyHTML.contains("form-action 'none'"))
        XCTAssertTrue(page.readOnlyHTML.contains("connect-src 'none'"))
        XCTAssertLessThan(page.readOnlyHTML.range(of: "Content-Security-Policy")!.lowerBound, page.readOnlyHTML.range(of: "mobileconf_details")!.lowerBound)
    }

    func testExpiredMissingAndInvalidResponsesAreNotRenderedAsDetails() throws {
        XCTAssertThrowsError(try ConfirmationDetails.parse(Data(#"{"success":false,"needauth":true}"#.utf8), responseURL: nil)) {
            XCTAssertEqual($0 as? SteamWebError, .sessionExpired)
        }
        XCTAssertThrowsError(try ConfirmationDetails.parse(Data("<div>Sign in</div>".utf8), responseURL: URL(string: "https://steamcommunity.com/login/home/"))) {
            XCTAssertEqual($0 as? SteamWebError, .sessionExpired)
        }
        for body in ["", "<html>Steam error</html>", #"{"success":false,"message":"Gone"}"#] {
            XCTAssertThrowsError(try ConfirmationDetails.parse(Data(body.utf8), responseURL: nil))
        }
    }
}
