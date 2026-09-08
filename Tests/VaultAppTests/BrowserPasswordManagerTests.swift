import XCTest
import CryptoKit
import VaultCore
@testable import VaultApp

final class BrowserPasswordManagerTests: XCTestCase {
    @MainActor
    func testReceiptsReturnPersistedValuesForTheBoundAccountOnlyAndClearOnLock() async throws {
        let (model, root) = try fixture()
        defer { model.browser.lock(); try? FileManager.default.removeItem(at: root) }
        var a = model.accounts[0]
        a.steamDetailsOptions = SteamDetailsOptions(); a.steamDetailsOptions?.enabled = true
        model.update(a); model.selectedID = model.accounts[1].id
        let value = "0123456789ABCDEF0123456789ABCDEF"
        _ = try model.captureSteamDetail(accountID: a.id, steamID: a.steamID!, page: "https://steamcommunity.com/dev/apikey", detail: .apiKey, value: value)
        let token = try model.browser.credentialGrants.issue(accountID: a.id)
        func send(_ request: [String: Any]) async throws -> [String: Any] {
            let data = try JSONSerialization.data(withJSONObject: ["token": token, "request": request])
            return try JSONSerialization.jsonObject(with: await model.browser.handleNativeMessage(data)) as! [String: Any]
        }
        let request: [String: Any] = ["action": "captureReceipts", "accountID": a.id.uuidString, "accountName": a.login]
        let result = try await send(request)
        XCTAssertEqual(result["accountName"] as? String, a.login)
        XCTAssertEqual(result["displayName"] as? String, a.displayName)
        let receipt = (result["receipts"] as? [[String: Any]])?.first
        XCTAssertEqual(receipt?["value"] as? String, value)
        XCTAssertEqual(receipt?["outcome"] as? String, "saved")
        XCTAssertNil(result["password"]); XCTAssertNil(result["code"])
        let context = try await send(["action": "context"])
        XCTAssertNil(context["receipts"])
        let wrong = try await send(request.merging(["accountID": model.accounts[1].id.uuidString]) { _, value in value })
        XCTAssertEqual(wrong["ok"] as? Bool, false); XCTAssertNil(wrong["receipts"])
        model.lock()
        XCTAssertTrue(model.browserCaptureReceipts.isEmpty)
        let locked = try await send(request)
        XCTAssertEqual(locked["ok"] as? Bool, false); XCTAssertNil(locked["receipts"])
    }
    @MainActor
    func testAutomaticLoginRequiresAOneTimeLaunchForTheBoundAccount() async throws {
        let (model, root) = try fixture()
        defer { model.browser.lock(); try? FileManager.default.removeItem(at: root) }
        let a = model.accounts[0], b = model.accounts[1]
        model.selectedID = b.id
        let token = try model.browser.credentialGrants.issue(accountID: a.id)
        func send(_ request: [String: Any]) async throws -> [String: Any] {
            let data = try JSONSerialization.data(withJSONObject: ["token": token, "request": request])
            return try JSONSerialization.jsonObject(with: await model.browser.handleNativeMessage(data)) as! [String: Any]
        }
        var request: [String: Any] = ["action": "autoLogin", "accountID": a.id.uuidString, "accountName": a.login,
                                      "pageURL": BrowserAction.login.url.absoluteString]
        let missing = try await send(request)
        XCTAssertEqual(missing["ok"] as? Bool, false)
        let otherLaunch = try model.browser.launchGrants.issue(accountID: b.id, lifetime: 120)
        let wrong = try await send(["action": "prepareLogin", "accountID": a.id.uuidString, "accountName": a.login, "launchToken": otherLaunch])
        XCTAssertEqual(wrong["ok"] as? Bool, false)
        let launch = try model.browser.launchGrants.issue(accountID: a.id, lifetime: 120)
        let preparation: [String: Any] = ["action": "prepareLogin", "accountID": a.id.uuidString, "accountName": a.login, "launchToken": launch]
        let prepared = try await send(preparation)
        XCTAssertEqual(prepared["ok"] as? Bool, true)
        XCTAssertNil(prepared["password"])
        let replayedLaunch = try await send(preparation)
        XCTAssertEqual(replayedLaunch["ok"] as? Bool, false)
        request["launchToken"] = prepared["fillToken"]
        let filled = try await send(request)
        XCTAssertEqual(filled["password"] as? String, a.password)
        let repeated = try await send(request)
        XCTAssertEqual(repeated["ok"] as? Bool, false)
        XCTAssertNil(repeated["password"])
        let revoked = try model.browser.automaticFillGrants.issue(accountID: a.id, lifetime: 120)
        model.browser.revoke(accountID: a.id)
        XCTAssertThrowsError(try model.browser.automaticFillGrants.accountID(for: revoked))
    }
    @MainActor
    func testOverlayMetadataIsBoundAndCannotEnableThirdPartyFilling() async throws {
        let (model, root) = try fixture()
        defer { model.browser.lock(); try? FileManager.default.removeItem(at: root) }
        let a = model.accounts[0]
        let token = try model.browser.credentialGrants.issue(accountID: a.id)
        func send(_ page: [String: Any], accountID: UUID? = nil) async throws -> [String: Any] {
            let request: [String: Any] = ["action": "overlayPoll", "accountID": (accountID ?? a.id).uuidString,
                "accountName": a.login, "overlayPage": page]
            let data = try JSONSerialization.data(withJSONObject: ["token": token, "request": request])
            return try JSONSerialization.jsonObject(with: await model.browser.handleNativeMessage(data)) as! [String: Any]
        }
        let standby = try await send(["tabID": 1])
        XCTAssertEqual(standby["ok"] as? Bool, true)
        XCTAssertNil(standby["password"]); XCTAssertNil(standby["code"]); XCTAssertNil(standby["command"])
        let thirdParty = try await send(["tabID": 1, "documentID": "doc", "pageURL": "https://next.backpack.tf/", "screen": "login"])
        XCTAssertEqual(thirdParty["ok"] as? Bool, false)
        let wrongAccount = try await send(["tabID": 1], accountID: model.accounts[1].id)
        XCTAssertEqual(wrongAccount["ok"] as? Bool, false)
        model.lock()
        let locked = try await send(["tabID": 1])
        XCTAssertEqual(locked["ok"] as? Bool, false)
    }
    @MainActor
    private func fixture() throws -> (VaultModel, URL) {
        let root = FileManager.default.temporaryDirectory.resolvingSymlinksInPath().appendingPathComponent("vault-password-test-\(UUID())")
        let store = VaultStore(directory: root), key = SymmetricKey(size: .bits256)
        let a = Account(displayName: "First", login: "fixture_first", password: "fixture-first-password", steamID: "76561198000000001",
                        guardSecrets: GuardSecrets(sharedSecret: "AAECAwQFBgcICQoLDA0ODxAREhM=", identitySecret: ""))
        let b = Account(displayName: "Second", login: "fixture_second", password: "fixture-second-password", steamID: "76561198000000002")
        let document = VaultDocument(accounts: [a, b])
        try store.save(document, key: key)
        return (VaultModel(store: store, key: key, document: document, accountsDirectory: root.appendingPathComponent("inbox")), root)
    }
    @MainActor
    func testRequestsUseBoundAccountAndNeverCurrentSelection() async throws {
        let (model, root) = try fixture()
        defer { model.browser.lock(); try? FileManager.default.removeItem(at: root) }
        let a = model.accounts[0], b = model.accounts[1]
        model.selectedID = b.id
        let token = try model.browser.credentialGrants.issue(accountID: a.id)
        func send(_ request: [String: Any], grant: String? = nil) async throws -> [String: Any] {
            let data = try JSONSerialization.data(withJSONObject: ["token": grant ?? token, "request": request])
            return try JSONSerialization.jsonObject(with: await model.browser.handleNativeMessage(data)) as! [String: Any]
        }
        let context = try await send(["action": "context"])
        XCTAssertEqual(context["accountID"] as? String, a.id.uuidString)
        XCTAssertNil(context["password"]); XCTAssertNil(context["code"])
        var request: [String: Any] = ["action": "login", "accountID": a.id.uuidString, "accountName": a.login,
                                      "pageURL": BrowserAction.login.url.absoluteString]
        let filled = try await send(request)
        XCTAssertEqual(filled["password"] as? String, a.password)
        for changes in [["accountID": b.id.uuidString], ["accountName": b.login], ["pageURL": "https://evil.test/login/"],
                        ["pageURL": "http://steamcommunity.com/login/"], ["pageURL": "https://steamcommunity.com/login/#other"],
                        ["observedSteamID": b.steamID!], ["observedAccountName": b.login], ["action": "guardCode"]] {
            let denied = try await send(request.merging(changes) { _, new in new })
            XCTAssertEqual(denied["ok"] as? Bool, false)
            XCTAssertNil(denied["password"]); XCTAssertNil(denied["code"])
        }
        request["action"] = "guardCode"; request["observedAccountName"] = a.login
        let guardResult = try await send(request)
        // Near a time boundary the app asks for a fresh click, never a stale code.
        if guardResult["ok"] as? Bool == true {
            XCTAssertEqual((guardResult["code"] as? String)?.count, 5)
            XCTAssertNil(guardResult["password"]); XCTAssertNil(guardResult["sharedSecret"])
        } else { XCTAssertTrue((guardResult["error"] as? String)?.contains("about to change") == true) }
        model.browser.revoke(accountID: a.id)
        let revoked = try await send(["action": "context"])
        XCTAssertEqual(revoked["ok"] as? Bool, false)
        let fresh = try model.browser.credentialGrants.issue(accountID: a.id)
        model.lock()
        let locked = try await send(["action": "context"], grant: fresh)
        XCTAssertEqual(locked["ok"] as? Bool, false)
    }

    @MainActor
    func testCompiledHelperConnectsToPrivateAppSocketAndRejectsOtherOrigins() async throws {
        let (model, root) = try fixture()
        defer { model.browser.lock(); try? FileManager.default.removeItem(at: root) }
        let source = URL(fileURLWithPath: FileManager.default.currentDirectoryPath).appendingPathComponent(".build/debug/VaultBrowserBridge")
        guard FileManager.default.isExecutableFile(atPath: source.path) else { throw XCTSkip("Build VaultBrowserBridge first") }
        let directory = root.appendingPathComponent("NativeMessagingHosts")
        let helper = directory.appendingPathComponent("VaultBrowserBridge")
        let origin = "chrome-extension://" + String(repeating: "a", count: 32)
        let socket = try await model.browser.nativeServer.start()
        let config = BrowserNativeConfiguration(socketPath: socket, token: try model.browser.credentialGrants.issue(accountID: model.accounts[0].id), extensionOrigin: origin)
        let configURL = directory.appendingPathComponent("binding.json")
        try BrowserNativeInstallation.install(profile: root, helperSource: source, configuration: config)
        XCTAssertEqual((try FileManager.default.attributesOfItem(atPath: configURL.path)[.posixPermissions] as? NSNumber)?.intValue, 0o600)
        let host = try JSONSerialization.jsonObject(with: Data(contentsOf: directory.appendingPathComponent("local.vault.browser.json"))) as! [String: Any]
        XCTAssertEqual(host["path"] as? String, helper.path)
        XCTAssertEqual(host["allowed_origins"] as? [String], [origin + "/"])
        let run: @Sendable (String) async throws -> [String: String] = { argument in
            try await Task.detached {
                let process = Process(), input = Pipe(), output = Pipe()
                process.executableURL = helper; process.arguments = [argument]
                process.standardInput = input; process.standardOutput = output; process.standardError = FileHandle.nullDevice
                try process.run()
                try input.fileHandleForWriting.write(contentsOf: BrowserNativeFrame.encode(Data("{\"action\":\"context\"}".utf8)))
                try input.fileHandleForWriting.close()
                let response = try BrowserNativeFrame.read(from: output.fileHandleForReading)
                process.waitUntilExit()
                let object = try JSONSerialization.jsonObject(with: response) as! [String: Any]
                return ["ok": String(object["ok"] as? Bool ?? false), "accountName": object["accountName"] as? String ?? ""]
            }.value
        }
        let valid = try await run(origin + "/")
        XCTAssertEqual(valid["ok"], "true"); XCTAssertEqual(valid["accountName"], model.accounts[0].login)
        let invalid = try await run("chrome-extension://" + String(repeating: "b", count: 32) + "/")
        XCTAssertEqual(invalid["ok"], "false")
        model.browser.lock()
        let locked = try await run(origin + "/")
        XCTAssertEqual(locked["ok"], "false")
    }
}
