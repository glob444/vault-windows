import XCTest
@testable import VaultCore

final class VaultPreferencesTests: XCTestCase {
    func testDefaultsAndPartialOlderSettingsPreserveBehavior() throws {
        let defaults = VaultPreferences()
        XCTAssertEqual(defaults.autoLockSeconds, 0)
        XCTAssertEqual(defaults.clearClipboardSeconds, 0)
        XCTAssertFalse(defaults.lockOnSleep)
        XCTAssertTrue(defaults.copyCodeOnClick)
        XCTAssertEqual(defaults.deletedRetentionDays, 0)
        let older = try JSONDecoder().decode(VaultPreferences.self, from: Data(#"{"appearance":"dark"}"#.utf8))
        XCTAssertEqual(older.appearance, .dark)
        XCTAssertEqual(older.autoLockSeconds, defaults.autoLockSeconds)
        XCTAssertTrue(older.copyCodeOnClick)
        XCTAssertEqual(older.deletedRetentionDays, 0)
        XCTAssertEqual(defaults.accountSort, .name)
        XCTAssertEqual(older.accountSort, .name)
        XCTAssertTrue(older.collapsedSections.isEmpty)
        var folded = defaults
        folded.collapsedSections = ["ungrouped", "B1E5E0C2-0000-4000-8000-000000000001"]
        XCTAssertEqual(try JSONDecoder().decode(VaultPreferences.self, from: JSONEncoder().encode(folded)), folded)
    }
    func testAccountSortByNameAndDateAdded() {
        let day = { (n: Double) in Date(timeIntervalSince1970: 1_700_000_000 + n * 86_400) }
        let accounts = [
            Account(displayName: "Bravo", login: "bravo", createdAt: day(3)),
            Account(displayName: "alpha", login: "alpha", createdAt: day(2)),
            Account(displayName: "Delta 10", login: "delta10", createdAt: day(1)),
            Account(displayName: "Delta 9", login: "delta9", createdAt: day(1)),
        ]
        let names = { (sort: VaultPreferences.AccountSort) in sort.sorted(accounts).map(\.displayName) }
        XCTAssertEqual(names(.name), ["alpha", "Bravo", "Delta 9", "Delta 10"])
        // Equal dates (restores and bulk imports) fall back to name order.
        XCTAssertEqual(names(.newest), ["Bravo", "alpha", "Delta 9", "Delta 10"])
        XCTAssertEqual(names(.oldest), ["Delta 9", "Delta 10", "alpha", "Bravo"])
    }
    func testPreferencesRoundTripAndInvalidValues() throws {
        var values = VaultPreferences()
        values.autoLockSeconds = 300; values.clearClipboardSeconds = 30
        values.clearClipboardOnLock = true; values.lockOnSleep = true
        values.appearance = .dark; values.keepInDock = true
        values.hideListCodes = true; values.copyCodeOnClick = false
        values.deletedRetentionDays = 90
        values.accountSort = .newest
        XCTAssertEqual(try JSONDecoder().decode(VaultPreferences.self, from: JSONEncoder().encode(values)), values)
        let badSort = try JSONDecoder().decode(VaultPreferences.self, from: Data(#"{"accountSort":"sideways"}"#.utf8))
        XCTAssertEqual(badSort.accountSort, .name)
        let invalid = try JSONDecoder().decode(VaultPreferences.self, from: Data(#"{"autoLockSeconds":-1,"clearClipboardSeconds":999,"appearance":"unknown"}"#.utf8))
        XCTAssertEqual(invalid.autoLockSeconds, 0)
        XCTAssertEqual(invalid.clearClipboardSeconds, 0)
        XCTAssertEqual(invalid.appearance, .system)
        let badRetention = try JSONDecoder().decode(VaultPreferences.self, from: Data(#"{"deletedRetentionDays":1}"#.utf8))
        XCTAssertEqual(badRetention.deletedRetentionDays, 0)
    }
    func testIdleLockBoundaryAndDisabledState() {
        XCTAssertFalse(VaultSecurityPolicy.shouldLock(unlocked: true, idleSeconds: 299.9, timeout: 300))
        XCTAssertTrue(VaultSecurityPolicy.shouldLock(unlocked: true, idleSeconds: 300, timeout: 300))
        XCTAssertFalse(VaultSecurityPolicy.shouldLock(unlocked: false, idleSeconds: 400, timeout: 300))
        XCTAssertFalse(VaultSecurityPolicy.shouldLock(unlocked: true, idleSeconds: 10000, timeout: 0))
    }
    func testClipboardClearingNeverOverwritesAnotherCopy() {
        for locking in [false, true] {
            XCTAssertFalse(VaultSecurityPolicy.shouldClearClipboard(ownedChangeCount: 10, currentChangeCount: 11, elapsedSeconds: 500, timeout: 30, locking: locking, clearOnLock: true))
            XCTAssertFalse(VaultSecurityPolicy.shouldClearClipboard(ownedChangeCount: nil, currentChangeCount: 10, elapsedSeconds: 500, timeout: 30, locking: locking, clearOnLock: true))
        }
    }
    func testClipboardExpiryAndLockAreIndependent() {
        XCTAssertFalse(VaultSecurityPolicy.shouldClearClipboard(ownedChangeCount: 10, currentChangeCount: 10, elapsedSeconds: 29, timeout: 30, locking: false, clearOnLock: true))
        XCTAssertTrue(VaultSecurityPolicy.shouldClearClipboard(ownedChangeCount: 10, currentChangeCount: 10, elapsedSeconds: 30, timeout: 30, locking: false, clearOnLock: false))
        XCTAssertTrue(VaultSecurityPolicy.shouldClearClipboard(ownedChangeCount: 10, currentChangeCount: 10, elapsedSeconds: 1, timeout: 0, locking: true, clearOnLock: true))
        XCTAssertFalse(VaultSecurityPolicy.shouldClearClipboard(ownedChangeCount: 10, currentChangeCount: 10, elapsedSeconds: 500, timeout: 0, locking: true, clearOnLock: false))
    }
}
