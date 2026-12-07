import XCTest
import Combine
import CryptoKit
import VaultCore
@testable import VaultApp

@MainActor
final class SteamGuardClockTests: XCTestCase {
    func testTicksUpdateCodesWithoutInvalidatingTheModelThatOwnsMenus() throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("vault-clock-\(UUID())")
        defer { try? FileManager.default.removeItem(at: root) }
        let secret = Data(repeating: 1, count: 20)
        let account = Account(displayName: "Clock fixture", login: "fixture", guardSecrets:
            GuardSecrets(sharedSecret: secret.base64EncodedString(), identitySecret: secret.base64EncodedString()))
        let model = VaultModel(store: VaultStore(directory: root), key: SymmetricKey(size: .bits256),
            document: VaultDocument(accounts: [account]), accountsDirectory: root.appendingPathComponent("accounts"))
        var modelChanges = 0, clockChanges = 0
        let modelObservation = model.objectWillChange.sink { modelChanges += 1 }
        let clockObservation = model.guardClock.objectWillChange.sink { clockChanges += 1 }
        defer { modelObservation.cancel(); clockObservation.cancel() }
        model.guardClock.update(59)
        XCTAssertEqual(model.secondsRemaining, 1)
        XCTAssertEqual(model.code(for: account), SteamGuard.code(sharedSecret: secret, time: 59))
        model.guardClock.update(60)
        XCTAssertEqual(model.secondsRemaining, 30)
        XCTAssertEqual(model.code(for: account), SteamGuard.code(sharedSecret: secret, time: 60))
        XCTAssertEqual(model.guardClock.code(for: account), model.code(for: account))
        XCTAssertEqual(clockChanges, 2)
        XCTAssertEqual(modelChanges, 0, "Countdown ticks must not rebuild the account context menu")
        model.guardClock.update(60)
        XCTAssertEqual(clockChanges, 2, "Repeated timestamps must not publish another redraw")
        model.selectedID = account.id
        XCTAssertGreaterThan(modelChanges, 0, "Real account changes must still reach menus and rows")
    }
}
