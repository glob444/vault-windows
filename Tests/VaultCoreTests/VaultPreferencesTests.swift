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
    }
    func testPreferencesRoundTripAndInvalidValues() throws {
        var values = VaultPreferences()
        values.autoLockSeconds = 300; values.clearClipboardSeconds = 30
        values.clearClipboardOnLock = true; values.lockOnSleep = true
        values.appearance = .dark; values.keepInDock = true
        values.hideListCodes = true; values.copyCodeOnClick = false
        values.deletedRetentionDays = 90
        XCTAssertEqual(try JSONDecoder().decode(VaultPreferences.self, from: JSONEncoder().encode(values)), values)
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
