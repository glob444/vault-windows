import XCTest
@testable import VaultCore

final class GuardRefillTests: XCTestCase {
    func testRefillIsBoundToAccountOriginExactLoginPageAndExpiry() throws {
        var time: TimeInterval = 0
        let tokens = try GuardRefillTokens(extensionID: String(repeating: "a", count: 32), now: { time })
        let binding = AssistBinding(accountID: UUID(), accountName: "example", steamID: "76561198000000001", pageURL: BrowserAction.login.url.absoluteString)
        let token = try tokens.issue(binding)
        let page = "https://steamcommunity.com/login/home/?goto=tradeoffers"
        func validate(_ token: String, page p: String? = nil, origin: String? = nil, observed: String? = nil) throws {
            try tokens.validate(token, binding: binding, origin: origin ?? tokens.extensionOrigin, page: p ?? page, observedSteamID: observed)
        }
        XCTAssertNoThrow(try validate(token))
        time = 150
        XCTAssertNoThrow(try validate(token), "Refill outlives the one-time automatic login grant")
        XCTAssertNoThrow(try validate(token), "An explicit retry may request another current code")
        XCTAssertThrowsError(try validate(token, page: "https://steamcommunity.com/login/home/?changed=1"))
        XCTAssertThrowsError(try validate(token, page: "https://steamcommunity.com/dev/apikey"))
        XCTAssertThrowsError(try validate(token, origin: "https://steamcommunity.com"))
        XCTAssertThrowsError(try validate(token, observed: "76561198000000002"))
        let different = AssistBinding(accountID: UUID(), accountName: binding.accountName, steamID: binding.steamID, pageURL: binding.pageURL)
        XCTAssertThrowsError(try tokens.validate(token, binding: different, origin: tokens.extensionOrigin, page: page, observedSteamID: nil))
        let passwordTokens = try LoginAssistTokens(extensionID: String(repeating: "a", count: 32))
        XCTAssertThrowsError(try passwordTokens.consume(token, binding: binding, purpose: .bind, origin: tokens.extensionOrigin))
        let passwordToken = try passwordTokens.issue(binding, purpose: .bind)
        XCTAssertThrowsError(try validate(passwordToken))
        time = GuardRefillTokens.lifetime
        XCTAssertThrowsError(try validate(token))
        let next = try tokens.issue(binding)
        tokens.revoke(accountID: binding.accountID)
        XCTAssertThrowsError(try validate(next))
        let last = try tokens.issue(binding)
        tokens.revokeAll()
        XCTAssertThrowsError(try validate(last))
    }
}
