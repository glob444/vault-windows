import XCTest
@testable import VaultCore

final class BrowserNativeTests: XCTestCase {
    func testShortLivedGrantsCanOnlyBeConsumedOnceByTheirAccount() throws {
        var now: TimeInterval = 100
        let grants = BrowserCredentialGrants(now: { now }), a = UUID(), b = UUID()
        let token = try grants.issue(accountID: a, lifetime: 120)
        XCTAssertThrowsError(try grants.consume(token, accountID: b))
        try grants.consume(token, accountID: a)
        XCTAssertThrowsError(try grants.accountID(for: token))
        let expired = try grants.issue(accountID: a, lifetime: 120)
        now += 120
        XCTAssertThrowsError(try grants.consume(expired, accountID: a))
    }
    func testAccountGrantsAreBoundRotatedExpiredAndRevoked() throws {
        var now: TimeInterval = 100
        let grants = BrowserCredentialGrants(now: { now }), a = UUID(), b = UUID()
        let first = try grants.issue(accountID: a), second = try grants.issue(accountID: b)
        XCTAssertEqual(try grants.accountID(for: first), a)
        XCTAssertEqual(try grants.accountID(for: second), b)
        let replacement = try grants.issue(accountID: a)
        XCTAssertThrowsError(try grants.accountID(for: first))
        grants.revoke(accountID: b)
        XCTAssertThrowsError(try grants.accountID(for: second))
        XCTAssertEqual(try grants.accountID(for: replacement), a)
        now += BrowserCredentialGrants.lifetime
        XCTAssertThrowsError(try grants.accountID(for: replacement))
        let latest = try grants.issue(accountID: a)
        grants.revokeAll()
        XCTAssertThrowsError(try grants.accountID(for: latest))
    }
    func testFramesRejectOversizeTrailingAndEmptyMessages() throws {
        let body = Data("{\"action\":\"context\"}".utf8)
        let frame = try BrowserNativeFrame.encode(body)
        XCTAssertEqual(try BrowserNativeFrame.decode(frame), body)
        for count in 0..<frame.count { XCTAssertNil(try BrowserNativeFrame.decode(frame.prefix(count))) }
        XCTAssertThrowsError(try BrowserNativeFrame.decode(frame + Data([0])))
        XCTAssertThrowsError(try BrowserNativeFrame.decode(Data([0, 0, 0, 0])))
        XCTAssertThrowsError(try BrowserNativeFrame.decode(Data([255, 255, 255, 255])))
        XCTAssertThrowsError(try BrowserNativeFrame.encode(Data(count: BrowserNativeFrame.maximumBytes + 1)))
    }
}
