import XCTest
import CryptoKit
import VaultCore
@testable import VaultApp

final class SteamRegistrationTests: XCTestCase {
    @MainActor
    private func fixture() throws -> (VaultModel, URL, SymmetricKey) {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("vault-signup-test-\(UUID())")
        let key = SymmetricKey(size: .bits256), store = VaultStore(directory: root)
        let document = VaultDocument(accounts: [Account(displayName: "Existing", login: "existing", password: "original", steamID: "76561198000000002")])
        try store.save(document, key: key)
        return (VaultModel(store: store, key: key, document: document, accountsDirectory: root.appendingPathComponent("inbox")), root, key)
    }

    @MainActor
    private func send(_ model: VaultModel, _ token: String, _ request: [String: Any]) async throws -> [String: Any] {
        let data = try JSONSerialization.data(withJSONObject: ["token": token, "request": request])
        return try JSONSerialization.jsonObject(with: await model.browser.handleNativeMessage(data)) as! [String: Any]
    }

    @MainActor
    func testNativeSignupSavesAcrossPagesAndPromotesOnlyMatchingSubmittedAccount() async throws {
        let (model, root, key) = try fixture()
        defer { model.browser.lock(); try? FileManager.default.removeItem(at: root) }
        let id = try XCTUnwrap(model.createSteamRegistrationDraft())
        model.selectedID = model.accounts[0].id
        let token = try model.browser.registrationGrants.issue(accountID: id)
        var request: [String: Any] = ["accountID": id.uuidString, "action": "signupCapture", "pageURL": SteamRegistrationPolicy.url.absoluteString,
                                      "registration": ["email": "fixture@example.test", "country": "TR"]]
        let unarmed = try await send(model, token, request)
        XCTAssertEqual(unarmed["ok"] as? Bool, false)
        let launch = try model.browser.launchGrants.issue(accountID: id, lifetime: 120)
        let armed = try await send(model, token, ["accountID": id.uuidString, "action": "prepareSignup", "launchToken": launch])
        XCTAssertEqual(armed["ok"] as? Bool, true)
        let email = try await send(model, token, request)
        XCTAssertEqual(email["ok"] as? Bool, true)
        XCTAssertNil(email["registration"]); XCTAssertNil(email["password"])
        request["pageURL"] = "https://store.steampowered.com/join/completesignup?creationid=fixture"
        request["registration"] = ["login": "fresh_fixture", "password": "fixture-password", "submitted": true]
        let saved = try await send(model, token, request)
        XCTAssertEqual(saved["ok"] as? Bool, true)
        let draftAccount = try XCTUnwrap(model.accounts.first(where: { $0.id == id }))
        XCTAssertEqual(draftAccount.login, "")
        XCTAssertEqual(draftAccount.steamRegistration?.email, "fixture@example.test")
        XCTAssertEqual(draftAccount.steamRegistration?.password, "fixture-password")
        let reloaded = try XCTUnwrap(try model.store.load(key: key).accounts.first(where: { $0.id == id }))
        XCTAssertEqual(reloaded.steamRegistration?.email, draftAccount.steamRegistration?.email)
        XCTAssertEqual(reloaded.steamRegistration?.password, draftAccount.steamRegistration?.password)
        XCTAssertEqual(reloaded.steamRegistration?.submitted, true)
        let context = try await send(model, token, ["action": "context"])
        XCTAssertNil(context["password"]); XCTAssertNil(context["email"]); XCTAssertNil(context["registration"])
        var complete: [String: Any] = ["accountID": id.uuidString, "action": "signupComplete", "pageURL": "https://store.steampowered.com/",
                                       "observedSteamID": "76561198000000001", "observedAccountName": "wrong_account"]
        let mismatch = try await send(model, token, complete)
        XCTAssertEqual(mismatch["ok"] as? Bool, false)
        XCTAssertTrue(model.accounts.first(where: { $0.id == id })!.steamRegistration!.pending)
        complete["observedAccountName"] = "FRESH_FIXTURE"
        let finished = try await send(model, token, complete)
        XCTAssertEqual(finished["complete"] as? Bool, true)
        let account = try XCTUnwrap(model.accounts.first(where: { $0.id == id }))
        XCTAssertEqual(account.login, "fresh_fixture"); XCTAssertEqual(account.password, "fixture-password")
        XCTAssertEqual(account.steamID, "76561198000000001")
        XCTAssertEqual(account.fields.first(where: { $0.label == "Email" })?.value, "fixture@example.test")
        XCTAssertEqual(account.fields.first(where: { $0.label == "Country of residence" })?.value, "TR")
        XCTAssertEqual(account.steamRegistration?.password, "")
        XCTAssertEqual(account.steamRegistration?.verified, true)
        XCTAssertEqual(model.accounts[0].password, "original")
        let replay = try await send(model, token, request)
        XCTAssertEqual(replay["ok"] as? Bool, false)
        XCTAssertFalse(AccountDiff.summary(from: draftAccount, to: account).contains("fixture-password"))
    }

    @MainActor
    func testWrongPageAccountAndCredentialReadsAreRejectedAndLockKeepsEncryptedDraft() async throws {
        let (model, root, key) = try fixture()
        defer { model.browser.lock(); try? FileManager.default.removeItem(at: root) }
        let id = try XCTUnwrap(model.createSteamRegistrationDraft())
        let token = try model.browser.registrationGrants.issue(accountID: id)
        let launch = try model.browser.launchGrants.issue(accountID: id)
        _ = try await send(model, token, ["accountID": id.uuidString, "action": "prepareSignup", "launchToken": launch])
        let request: [String: Any] = ["accountID": id.uuidString, "action": "signupCapture", "pageURL": SteamRegistrationPolicy.url.absoluteString,
                                      "registration": ["login": "fixture", "password": "fixture-only-password", "email": "fixture@example.test"]]
        for change: [String: Any] in [["accountID": model.accounts[0].id.uuidString], ["pageURL": "https://evil.test/join/"],
            ["pageURL": "https://steamcommunity.com/join/"], ["pageURL": "https://store.steampowered.com/login/"],
            ["pageURL": "https://store.steampowered.com/join/#other"], ["action": "login"], ["action": "guardCode"]] {
            let rejected = try await send(model, token, request.merging(change) { _, new in new })
            XCTAssertEqual(rejected["ok"] as? Bool, false); XCTAssertNil(rejected["password"])
        }
        _ = try await send(model, token, request)
        let complete = try await send(model, token, ["accountID": id.uuidString, "action": "signupComplete", "pageURL": "https://store.steampowered.com/",
                                                   "observedAccountName": "fixture", "observedSteamID": "76561198000000001"])
        XCTAssertEqual(complete["ok"] as? Bool, false, "Typing without submitting must not verify a signup")
        model.lock()
        let locked = try await send(model, token, request)
        XCTAssertEqual(locked["ok"] as? Bool, false)
        XCTAssertEqual(try model.store.load(key: key).accounts.first(where: { $0.id == id })?.steamRegistration?.password, "fixture-only-password")
    }

    @MainActor
    func testDuplicateAndEditedAccountsKeepDraftAndNeverOverwriteExistingCredentials() throws {
        let (model, root, _) = try fixture()
        defer { model.browser.lock(); try? FileManager.default.removeItem(at: root) }
        let id = try XCTUnwrap(model.createSteamRegistrationDraft())
        try model.captureSteamRegistration(accountID: id, input: .init(login: "existing", password: "new-password", email: "test@example.test", submitted: true))
        XCTAssertThrowsError(try model.finishSteamRegistration(accountID: id))
        XCTAssertEqual(model.accounts[0].password, "original")
        XCTAssertEqual(model.accounts.first(where: { $0.id == id })?.steamRegistration?.password, "new-password")
        try model.captureSteamRegistration(accountID: id, input: .init(login: "fresh_fixture"))
        XCTAssertEqual(model.accounts.first(where: { $0.id == id })?.steamRegistration?.submitted, false)
        var account = model.accounts.first(where: { $0.id == id })!
        account.password = "manually-edited"
        model.update(account)
        XCTAssertThrowsError(try model.finishSteamRegistration(accountID: id))
        XCTAssertEqual(model.accounts.first(where: { $0.id == id })?.password, "manually-edited")
    }

    func testDraftMergingBoundsAndExactSignupPages() throws {
        var previous = SteamRegistration()
        previous.email = "kept@example.test"; previous.password = "kept password"; previous.login = "fixture"; previous.submitted = true
        let changed = try SteamRegistrationInput(password: "  new password  ").applying(to: previous)
        XCTAssertEqual(changed.password, "  new password  "); XCTAssertEqual(changed.email, previous.email)
        XCTAssertFalse(changed.submitted)
        XCTAssertThrowsError(try SteamRegistrationInput(password: String(repeating: "a", count: 257)).applying(to: previous))
        XCTAssertThrowsError(try SteamRegistrationInput(country: "bad").applying(to: previous))
        for page in ["http://store.steampowered.com/join/", "https://store.steampowered.com:444/join/", "https://store.steampowered.com.evil.test/join/",
                     "https://store.steampowered.com/join/createaccount/", "https://steamcommunity.com/join/"] {
            XCTAssertFalse(SteamRegistrationPolicy.isSignupPage(page))
        }
        XCTAssertTrue(SteamRegistrationPolicy.isSignupPage("https://store.steampowered.com/join/completesignup?creationid=fixture"))
    }
}
