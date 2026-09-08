import XCTest
@testable import VaultCore

final class AccountMergeTests: XCTestCase {
    func testExistingPasswordIsNotOverwritten() {
        var account = Account(displayName: "Alice", login: "alice", password: "x")
        let original = account
        var imported = ImportedAccount(login: "alice")
        imported.password = "y"
        XCTAssertFalse(AccountMerge.fill(&account, from: imported))
        XCTAssertEqual(account, original)
    }

    func testDifferentMaFileCannotBeAddedToExistingGuard() {
        var account = Account(displayName: "Alice", login: "alice", guardSecrets: GuardSecrets(sharedSecret: "old", identitySecret: "old"))
        let original = account
        var imported = ImportedAccount(login: "alice")
        imported.sharedSecret = "new"
        imported.identitySecret = "new"
        imported.maFileJSON = "different maFile"
        XCTAssertFalse(AccountMerge.fill(&account, from: imported))
        XCTAssertEqual(account, original)
    }

    func testPartialFillDoesNotCountAsRetainingAllValues() {
        var account = Account(displayName: "Alice", login: "alice", password: "x")
        var imported = ImportedAccount(login: "alice")
        imported.password = "y"
        imported.addField("Phone", "123")
        XCTAssertTrue(AccountMerge.fill(&account, from: imported))
        XCTAssertEqual(account.password, "x")
        XCTAssertEqual(account.fields.first?.value, "123")
        XCTAssertFalse(AccountMerge.containsValues(from: imported, in: account))
    }
}
