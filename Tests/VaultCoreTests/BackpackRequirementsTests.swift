import XCTest
@testable import VaultCore

final class BackpackRequirementsTests: XCTestCase {
    private var complete: Account {
        Account(displayName: "Sample", login: "sample", password: "private-password", steamID: "76561198000000000",
                guardSecrets: GuardSecrets(sharedSecret: Data(repeating: 1, count: 20).base64EncodedString(), identitySecret: ""))
    }
    func testOnlyAbsentFieldsAreReportedMissing() {
        var account = complete
        account.password = ""
        account.guardSecrets = nil
        let result = BackpackRequirements(account: account)
        XCTAssertEqual(result.missing, ["Password", "Steam Guard"])
        XCTAssertEqual(result.available, ["Login", "SteamID64"])
        XCTAssertTrue(result.invalid.isEmpty)
        XCTAssertFalse(result.ready)
    }
    func testInvalidAndEmptyValuesAreDistinguished() {
        var account = complete
        account.steamID = "123"
        account.guardSecrets?.sharedSecret = "not base64!"
        var result = BackpackRequirements(account: account)
        XCTAssertEqual(result.invalid, ["SteamID64", "Steam Guard"])
        XCTAssertTrue(result.missing.isEmpty)
        account.guardSecrets?.sharedSecret = ""
        account.login = "   "
        result = BackpackRequirements(account: account)
        XCTAssertEqual(result.missing, ["Login", "Steam Guard"])
        XCTAssertFalse(result.ready)
    }
    func testReadyDoesNotExposeSecretsAndDoesNotRequireIdentitySecret() {
        let result = BackpackRequirements(account: complete)
        XCTAssertTrue(result.ready)
        XCTAssertEqual(result.available, ["Login", "Password", "SteamID64", "Steam Guard"])
        XCTAssertEqual(result.issueSummary, "")
        XCTAssertFalse(result.availableSummary.contains(complete.password))
        XCTAssertFalse(result.availableSummary.contains(complete.guardSecrets!.sharedSecret))
    }
    func testMissingHelperPreventsReadyEvenWithCompleteAccount() {
        let result = BackpackRequirements(account: complete, helperAvailable: false)
        XCTAssertEqual(result.missing, ["TF2 connection helper"])
        XCTAssertFalse(result.ready)
    }
}
