import XCTest
import CryptoKit
@testable import VaultCore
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
        XCTAssertNil(finished["capture"], "signup still completes when no capture grant can be issued")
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
    func testFinishedSignupGetsACaptureGrantForTheSameBrowser() async throws {
        let (model, root, _) = try fixture()
        defer { model.browser.lock(); try? FileManager.default.removeItem(at: root) }
        let tokens = try BrowserCaptureTokens(extensionID: String(repeating: "a", count: 32))
        model.browser.captureTokens = tokens
        let port = try await model.browser.server.start()
        let id = try XCTUnwrap(model.createSteamRegistrationDraft())
        let token = try model.browser.registrationGrants.issue(accountID: id)
        let launch = try model.browser.launchGrants.issue(accountID: id, lifetime: 120)
        let armed = try await send(model, token, ["accountID": id.uuidString, "action": "prepareSignup", "launchToken": launch])
        XCTAssertEqual(armed["ok"] as? Bool, true)
        let saved = try await send(model, token, ["accountID": id.uuidString, "action": "signupCapture",
            "pageURL": "https://store.steampowered.com/join/completesignup?creationid=fixture",
            "registration": ["email": "fixture@example.test", "login": "fresh_fixture", "password": "fixture-password", "submitted": true]])
        XCTAssertEqual(saved["ok"] as? Bool, true)
        XCTAssertNil(saved["capture"], "no grant before Steam shows the new account signed in")
        let steamID = "76561198000000001"
        let finished = try await send(model, token, ["accountID": id.uuidString, "action": "signupComplete", "pageURL": "https://store.steampowered.com/",
                                                      "observedSteamID": steamID, "observedAccountName": "FRESH_FIXTURE"])
        XCTAssertEqual(finished["complete"] as? Bool, true)
        let capture = try XCTUnwrap(finished["capture"] as? [String: Any])
        XCTAssertEqual(Set(capture.keys), ["accountID", "accountName", "steamid64", "targetUrl", "endpoint", "token", "expiresAt", "selected"])
        XCTAssertEqual(capture["accountID"] as? String, id.uuidString)
        XCTAssertEqual(capture["accountName"] as? String, "fresh_fixture", "the login as Vault saved it, which later saves compare exactly")
        XCTAssertEqual(capture["steamid64"] as? String, steamID)
        XCTAssertEqual(capture["targetUrl"] as? String, BrowserAction.steam.url.absoluteString)
        XCTAssertEqual(capture["endpoint"] as? String, "http://127.0.0.1:\(port)/api/browser/capture")
        XCTAssertEqual(Set(capture["selected"] as? [String] ?? []), Set(SteamDetail.allCases.map(\.rawValue)))
        let expires = try XCTUnwrap(capture["expiresAt"] as? Double) / 1000
        XCTAssertGreaterThan(expires, Date().timeIntervalSince1970)
        XCTAssertLessThanOrEqual(expires, Date().timeIntervalSince1970 + BrowserCaptureTokens.lifetime)
        // The grant survives the revocation that saving the new login triggers, and is bound to this account only.
        let grant = try XCTUnwrap(capture["token"] as? String)
        let binding = AssistBinding(accountID: id, accountName: "fresh_fixture", steamID: steamID, pageURL: BrowserAction.steam.url.absoluteString)
        XCTAssertNoThrow(try tokens.validate(grant, binding: binding, origin: tokens.extensionOrigin, observedSteamID: steamID,
                                             page: BrowserAction.apiKey.url.absoluteString))
        let other = AssistBinding(accountID: model.accounts[0].id, accountName: "existing", steamID: "76561198000000002", pageURL: binding.pageURL)
        XCTAssertThrowsError(try tokens.validate(grant, binding: other, origin: tokens.extensionOrigin, observedSteamID: "76561198000000002",
                                                 page: BrowserAction.apiKey.url.absoluteString))
        // Vault's capture endpoint accepts a save from the API key page for the account it just created,
        // sent exactly as the extension builds it from the grant.
        let key = "0123456789ABCDEF0123456789ABCDEF"
        func save(_ page: String, name: Any? = nil) throws -> (Int, [String: Any]) {
            let body: [String: Any] = ["token": grant, "accountID": capture["accountID"]!, "accountName": name ?? capture["accountName"]!,
                                       "steamid64": capture["steamid64"]!, "targetUrl": capture["targetUrl"]!, "pageUrl": page,
                                       "detail": "apiKey", "observedSteamid64": steamID, "value": key, "redemptionConfirmed": false]
            let response = model.browser.handleCapture(BrowserHTTPRequest(method: "POST", path: "/api/browser/capture",
                headers: ["origin": tokens.extensionOrigin, "content-type": "application/json"], body: try JSONSerialization.data(withJSONObject: body)))
            return (response.status, try JSONSerialization.jsonObject(with: response.body) as? [String: Any] ?? [:])
        }
        XCTAssertEqual(try save(BrowserAction.apiKey.url.absoluteString, name: "FRESH_FIXTURE").0, 403, "the login must match Vault's exactly")
        XCTAssertEqual(try save("https://steamcommunity.com/").0, 403, "only a page that shows this detail may save it")
        let stored = try save(BrowserAction.apiKey.url.absoluteString)
        XCTAssertEqual(stored.0, 200); XCTAssertEqual(stored.1["ok"] as? Bool, true); XCTAssertEqual(stored.1["outcome"] as? String, "saved")
        let created = try XCTUnwrap(model.accounts.first(where: { $0.id == id }))
        XCTAssertEqual(created.fields.first(where: { SteamDetail.apiKey.matches($0) })?.value.uppercased(), key)
        XCTAssertEqual(model.accounts[0].fields.count, 0, "the other account is untouched")
        model.browser.revoke(accountID: id)
        XCTAssertEqual(try save(BrowserAction.apiKey.url.absoluteString).0, 403)
        XCTAssertThrowsError(try tokens.validate(grant, binding: binding, origin: tokens.extensionOrigin, observedSteamID: steamID,
                                                 page: BrowserAction.apiKey.url.absoluteString))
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

    @MainActor
    func testPasswordTypedIntoAccountFillsMissedCaptureForSteamGuardSetup() throws {
        let (model, root, _) = try fixture()
        defer { model.browser.lock(); try? FileManager.default.removeItem(at: root) }
        let id = try XCTUnwrap(model.createSteamRegistrationDraft())
        // Capture saved the login, then disconnected before the password was typed.
        try model.captureSteamRegistration(accountID: id, input: .init(login: "fresh_fixture", email: "test@example.test"))
        var account = try XCTUnwrap(model.accounts.first(where: { $0.id == id }))
        XCTAssertEqual(account.signupCredentials.password, "")
        account.login = "Fresh_Fixture"; account.password = "typed-by-hand"
        model.update(account)
        account = try XCTUnwrap(model.accounts.first(where: { $0.id == id }))
        XCTAssertEqual(account.signupCredentials.login, "fresh_fixture")
        XCTAssertEqual(account.signupCredentials.password, "typed-by-hand")
        try model.finishSteamRegistration(accountID: id)
        let finished = try XCTUnwrap(model.accounts.first(where: { $0.id == id }))
        XCTAssertEqual(finished.login, "fresh_fixture"); XCTAssertEqual(finished.password, "typed-by-hand")
        XCTAssertEqual(finished.steamRegistration?.pending, false); XCTAssertEqual(finished.steamRegistration?.verified, false)
        XCTAssertEqual(finished.steamRegistration?.password, "")
        XCTAssertEqual(model.accounts[0].password, "original")
    }

    @MainActor
    func testDifferentLoginTypedIntoAccountStillBlocksFinishing() throws {
        let (model, root, _) = try fixture()
        defer { model.browser.lock(); try? FileManager.default.removeItem(at: root) }
        let id = try XCTUnwrap(model.createSteamRegistrationDraft())
        try model.captureSteamRegistration(accountID: id, input: .init(login: "fresh_fixture"))
        var account = try XCTUnwrap(model.accounts.first(where: { $0.id == id }))
        account.login = "other_fixture"; account.password = "typed-by-hand"
        model.update(account)
        XCTAssertThrowsError(try model.finishSteamRegistration(accountID: id))
        XCTAssertEqual(model.accounts.first(where: { $0.id == id })?.steamRegistration?.pending, true)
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
