import XCTest
@testable import VaultCore

final class TradeHoldTests: XCTestCase {
    private let now = Date(timeIntervalSince1970: 1_800_000_000)
    private let secret = "AAECAwQFBgcICQoLDA0ODxAREhM="

    private func account(serverTime: String? = nil, stamped: Date? = nil, guarded: Bool = true) -> Account {
        let json = serverTime.map { #"{"account_name":"alpha","shared_secret":"\#(secret)","server_time":\#($0)}"# }
        var account = Account(displayName: "Alpha", login: "alpha",
                              guardSecrets: guarded ? GuardSecrets(sharedSecret: secret, identitySecret: secret, maFileJSON: json) : nil)
        account.guardAddedAt = stamped
        return account
    }

    func testServerTimeAcceptsNumbersAndStringsAndRejectsJunk() {
        let linked = Date(timeIntervalSince1970: 1_799_000_000)
        XCTAssertEqual(TradeHold.serverTime(maFileJSON: #"{"server_time":1799000000}"#, now: now), linked)
        XCTAssertEqual(TradeHold.serverTime(maFileJSON: #"{"server_time":"1799000000"}"#, now: now), linked)
        XCTAssertNil(TradeHold.serverTime(maFileJSON: #"{"server_time":true}"#, now: now))
        XCTAssertNil(TradeHold.serverTime(maFileJSON: #"{"server_time":0}"#, now: now))
        XCTAssertNil(TradeHold.serverTime(maFileJSON: #"{"server_time":"soon"}"#, now: now))
        XCTAssertNil(TradeHold.serverTime(maFileJSON: #"{"account_name":"alpha"}"#, now: now))
        XCTAssertNil(TradeHold.serverTime(maFileJSON: "not json", now: now))
        // A link time days ahead of this Mac's clock would never count down.
        XCTAssertNil(TradeHold.serverTime(maFileJSON: #"{"server_time":1800500000}"#, now: now))
    }

    func testStartUsesTheLaterOfStampAndMaFileAndNeedsGuard() {
        let linked = Date(timeIntervalSince1970: 1_799_000_000)
        let stamped = Date(timeIntervalSince1970: 1_799_500_000)
        XCTAssertEqual(TradeHold.start(for: account(serverTime: "1799000000"), now: now), linked)
        XCTAssertEqual(TradeHold.start(for: account(stamped: stamped), now: now), stamped)
        XCTAssertEqual(TradeHold.start(for: account(serverTime: "1799000000", stamped: stamped), now: now), stamped)
        // A replaced maFile linked after an old stamp wins.
        XCTAssertEqual(TradeHold.start(for: account(serverTime: "1799000000", stamped: Date(timeIntervalSince1970: 1_700_000_000)), now: now), linked)
        XCTAssertNil(TradeHold.start(for: account(), now: now))
        XCTAssertNil(TradeHold.start(for: account(stamped: stamped, guarded: false), now: now))
        XCTAssertEqual(TradeHold.starts(in: [account(), account(stamped: stamped)], now: now).count, 1)
    }

    func testRemainingEndsAfterFifteenDaysAndLabelsRoundUp() {
        let start = now
        XCTAssertEqual(TradeHold.remaining(from: start, now: now), 15 * 86_400)
        XCTAssertNil(TradeHold.remaining(from: start, now: now.addingTimeInterval(15 * 86_400)))
        XCTAssertNil(TradeHold.remaining(from: start.addingTimeInterval(-16 * 86_400), now: now))
        XCTAssertEqual(TradeHold.shortLabel(14 * 86_400), "14d")
        XCTAssertEqual(TradeHold.shortLabel(13.2 * 86_400), "14d")
        XCTAssertEqual(TradeHold.shortLabel(86_400), "1d")
        XCTAssertEqual(TradeHold.shortLabel(4.5 * 3_600), "5h")
        XCTAssertEqual(TradeHold.shortLabel(12 * 60), "12m")
        XCTAssertEqual(TradeHold.shortLabel(20), "1m")
    }

    func testAccountsSavedBeforeTheStampStillDecode() throws {
        var object = try XCTUnwrap(JSONSerialization.jsonObject(with: JSONEncoder().encode(account(stamped: now))) as? [String: Any])
        XCTAssertNotNil(object.removeValue(forKey: "guardAddedAt"))
        let older = try JSONDecoder().decode(Account.self, from: JSONSerialization.data(withJSONObject: object))
        XCTAssertNil(older.guardAddedAt)
        XCTAssertEqual(older.login, "alpha")
        XCTAssertEqual(try JSONDecoder().decode(Account.self, from: JSONEncoder().encode(account(stamped: now))).guardAddedAt, now)
    }
}
