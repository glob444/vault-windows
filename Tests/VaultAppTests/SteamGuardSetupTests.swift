import XCTest
import CryptoKit
import SwiftUI
import AppKit
@testable import VaultCore
@testable import VaultApp

private actor EnrollmentFixture {
    var methods: [String] = []
    var rejectActivation = false
    var needsPhone = false
    var phoneVerified = false
    var storageFailure: (String, URL)?
    func configure(reject: Bool = false, phone: Bool = false) { rejectActivation = reject; needsPhone = phone }
    func failSavingAfter(_ method: String, backups: URL) { storageFailure = (method, backups) }
    func count(_ method: String) -> Int { methods.filter { $0 == method }.count }
    func answer(_ request: URLRequest) throws -> (Data, HTTPURLResponse) {
        XCTAssertNil(request.url?.query, "Tokens and codes must stay out of URLs")
        XCTAssertEqual(request.httpMethod, "POST")
        XCTAssertEqual(request.url?.host, "api.steampowered.com")
        let method = request.url!.path.split(separator: "/").dropLast().last.map(String.init)!
        methods.append(method)
        var response: [String: Any]
        switch method {
        case "AddAuthenticator":
            if needsPhone && !phoneVerified { response = ["status": 2] }
            else {
                response = ["status": 1, "account_name": "setup_fixture", "shared_secret": Data(repeating: 1, count: 20).base64EncodedString(),
                            "identity_secret": Data(repeating: 2, count: 20).base64EncodedString(), "revocation_code": "R12345",
                            "server_time": String(Int64(Date().timeIntervalSince1970)), "serial_number": "123456", "token_gid": "fixture-token"]
            }
        case "FinalizeAddAuthenticator": response = rejectActivation ? ["status": 89, "success": false] : ["status": 1, "success": true]
        case "AccountPhoneStatus": response = ["verified_phone": phoneVerified]
        case "SetAccountPhoneNumber": response = ["confirmation_email_address": "fixture@example.test"]
        case "IsAccountWaitingForEmailConfirmation": response = ["awaiting_email_confirmation": false]
        case "SendPhoneVerificationCode": response = [:]
        case "VerifyAccountPhoneWithCode": phoneVerified = true; response = [:]
        default: throw SteamWebError.badResponse
        }
        let body = String(decoding: request.httpBody ?? Data(), as: UTF8.self)
        XCTAssertTrue(body.contains("access_token=fixture-access"))
        if let (target, backups) = storageFailure, target == method {
            storageFailure = nil
            try FileManager.default.moveItem(at: backups, to: backups.appendingPathExtension("held"))
            try Data("storage failure fixture".utf8).write(to: backups)
        }
        return (try JSONSerialization.data(withJSONObject: ["response": response]), HTTPURLResponse(url: request.url!, statusCode: 200, httpVersion: nil, headerFields: ["x-eresult": "1"])!)
    }
}

final class SteamGuardSetupTests: XCTestCase {
    @MainActor
    private func fixture(draft: Bool = false, requireBackup: Bool = false) throws -> (VaultModel, URL, SymmetricKey, EnrollmentFixture) {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("vault-guard-setup-\(UUID())")
        let key = SymmetricKey(size: .bits256), store = VaultStore(directory: root)
        var account = Account(displayName: draft ? "New Steam account" : "Setup fixture", login: draft ? "" : "setup_fixture", password: draft ? "" : "fixture-password")
        if draft {
            var capture = SteamRegistration(); capture.login = "setup_fixture"; capture.password = "fixture-password"
            capture.email = "fixture@example.test"; capture.country = "TR"; capture.submitted = true
            account.steamRegistration = capture
        }
        let document = VaultDocument(accounts: [account])
        try store.save(document, key: key)
        let model = VaultModel(store: store, key: key, document: document, accountsDirectory: root.appendingPathComponent("inbox"))
        let server = EnrollmentFixture()
        model.guardSetup = SteamGuardSetupService(model: model, makeAuthenticator: { _ in SteamAuthenticator(send: { try await server.answer($0) }) }, authenticate: { login, password, _ in
            XCTAssertEqual(login, "setup_fixture"); XCTAssertEqual(password, "fixture-password")
            return SteamAuth.Tokens(steamID: "76561198000000001", accessToken: "fixture-access", refreshToken: "fixture-refresh", accountName: login)
        }, requiresExternalBackup: requireBackup)
        return (model, root, key, server)
    }

    @MainActor
    private func wait(_ service: SteamGuardSetupService, for step: SteamGuardSetupService.Step) async throws {
        for _ in 0..<200 {
            if service.step == step { return }
            if service.step == .failed { XCTFail(service.message); return }
            try await Task.sleep(for: .milliseconds(10))
        }
        XCTFail("Setup did not reach the expected step")
    }

    @MainActor
    private func snapshot<V: View>(_ view: V, name: String) async throws {
        guard let destination = ProcessInfo.processInfo.environment["VAULT_SDA_SNAPSHOT_DIR"] else { return }
        try FileManager.default.createDirectory(atPath: destination, withIntermediateDirectories: true)
        let hosting = NSHostingView(rootView: view.environment(\.colorScheme, .dark).background(Color(nsColor: .windowBackgroundColor)))
        let window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 430, height: 700), styleMask: [.borderless], backing: .buffered, defer: false)
        window.isReleasedWhenClosed = false; window.appearance = NSAppearance(named: .darkAqua)
        window.contentView = hosting; window.orderFront(nil)
        defer { window.close() }
        try await Task.sleep(for: .milliseconds(150))
        hosting.layoutSubtreeIfNeeded()
        window.setContentSize(hosting.fittingSize)
        hosting.layoutSubtreeIfNeeded()
        let bitmap = try XCTUnwrap(hosting.bitmapImageRepForCachingDisplay(in: hosting.bounds))
        hosting.cacheDisplay(in: hosting.bounds, to: bitmap)
        try XCTUnwrap(bitmap.representation(using: .png, properties: [:])).write(to: URL(fileURLWithPath: destination).appendingPathComponent(name + ".png"))
    }

    @MainActor
    func testOneClickPromotesSignupAndDurablySavesSecretsBeforeActivation() async throws {
        let (model, root, key, server) = try fixture(draft: true)
        defer { model.guardSetup.close(); model.browser.lock(); try? FileManager.default.removeItem(at: root) }
        let id = model.accounts[0].id
        try await snapshot(SteamRegistrationCard(accountID: id).environmentObject(model).padding(16).frame(width: 430), name: "signup-card")
        model.guardSetup.start(accountID: id)
        try await wait(model.guardSetup, for: .activation)
        XCTAssertEqual(model.accounts[0].login, "setup_fixture")
        XCTAssertEqual(model.accounts[0].steamRegistration?.verified, true)
        XCTAssertEqual(model.accounts[0].steamID, "76561198000000001")
        XCTAssertFalse(model.accounts[0].hasGuard)
        let stored = try model.store.load(key: key).accounts[0]
        XCTAssertEqual(stored.steamGuardSetup?.secrets?.revocationCode, "R12345")
        try await snapshot(SteamGuardSetupView(service: model.guardSetup, accountID: id).environmentObject(model), name: "activation")
        // Closing a rendered sheet also pauses its service, as closing the real sheet does.
        if ProcessInfo.processInfo.environment["VAULT_SDA_SNAPSHOT_DIR"] != nil {
            model.guardSetup.start(accountID: id)
            try await wait(model.guardSetup, for: .activation)
        }
        XCTAssertNotNil(stored.steamGuardSetup?.secrets?.sharedSecretData)
        let finalizedBeforeCode = await server.count("FinalizeAddAuthenticator")
        XCTAssertEqual(finalizedBeforeCode, 0)
        let deviceID = stored.steamGuardSetup?.deviceID
        model.guardSetup.close()
        model.guardSetup.start(accountID: id)
        try await wait(model.guardSetup, for: .activation)
        let adds = await server.count("AddAuthenticator")
        XCTAssertEqual(adds, 1, "Resuming must not create a second authenticator")
        XCTAssertEqual(model.accounts[0].steamGuardSetup?.deviceID, deviceID)
        model.guardSetup.submit("123456", revocationCode: "R12345")
        try await wait(model.guardSetup, for: .done)
        XCTAssertTrue(model.accounts[0].hasGuard)
        XCTAssertNil(model.accounts[0].steamGuardSetup)
        let raw = try XCTUnwrap(model.accounts[0].guardSecrets?.maFileJSON)
        XCTAssertEqual((try JSONSerialization.jsonObject(with: Data(raw.utf8)) as? [String: Any])?["fully_enrolled"] as? Bool, true)
        let ma = try MaFile.parse(Data(raw.utf8))
        XCTAssertEqual(ma.accountName, "setup_fixture"); XCTAssertEqual(ma.steamID, "76561198000000001")
        XCTAssertEqual(ma.deviceID, deviceID)
        XCTAssertTrue(try model.store.load(key: key).accounts[0].hasGuard)
    }

    @MainActor
    func testRejectedActivationKeepsPendingMaterialAndLockCancelsThePrompt() async throws {
        let (model, root, key, server) = try fixture()
        defer { model.guardSetup.close(); model.browser.lock(); try? FileManager.default.removeItem(at: root) }
        await server.configure(reject: true)
        model.guardSetup.start(accountID: model.accounts[0].id)
        try await wait(model.guardSetup, for: .activation)
        model.guardSetup.submit("bad-code", revocationCode: "R12345")
        try await wait(model.guardSetup, for: .activation)
        XCTAssertFalse(model.accounts[0].hasGuard)
        XCTAssertNotNil(model.accounts[0].steamGuardSetup?.secrets)
        model.lock()
        XCTAssertNil(model.guardSetupPresentation)
        XCTAssertFalse(model.guardSetup.hasActiveOperation)
        XCTAssertTrue(model.guardSetup.recoveryCode.isEmpty)
        XCTAssertNotNil(try model.store.load(key: key).accounts[0].steamGuardSetup?.secrets)
    }

    @MainActor
    func testPhoneRequirementContinuesThroughEmailAndSMSBeforeEnrollment() async throws {
        let (model, root, _, server) = try fixture()
        defer { model.guardSetup.close(); model.browser.lock(); try? FileManager.default.removeItem(at: root) }
        await server.configure(phone: true)
        model.guardSetup.start(accountID: model.accounts[0].id)
        try await wait(model.guardSetup, for: .phone)
        model.guardSetup.submit("+905551234567", country: "TR")
        try await wait(model.guardSetup, for: .phoneEmail)
        XCTAssertEqual(model.accounts[0].steamGuardSetup?.stage, .phoneEmail)
        model.guardSetup.submit()
        try await wait(model.guardSetup, for: .phoneCode)
        model.guardSetup.submit("123456", revocationCode: "R12345")
        try await wait(model.guardSetup, for: .activation)
        let sends = await server.count("SendPhoneVerificationCode")
        XCTAssertEqual(sends, 1)
        XCTAssertFalse(model.accounts[0].hasGuard)
        XCTAssertEqual(model.accounts[0].fields.first(where: { $0.label == "Phone number" })?.value, "+905551234567")
    }

    @MainActor
    func testCredentialEditCancelsSetupAndExistingAuthenticatorIsNeverReplaced() async throws {
        let (model, root, _, server) = try fixture()
        defer { model.guardSetup.close(); model.browser.lock(); try? FileManager.default.removeItem(at: root) }
        model.guardSetup.start(accountID: model.accounts[0].id)
        try await wait(model.guardSetup, for: .activation)
        var changed = model.accounts[0]; changed.password = "changed-password"
        model.update(changed)
        XCTAssertNil(model.guardSetupPresentation)
        XCTAssertFalse(model.guardSetup.hasActiveOperation)
        let finalizes = await server.count("FinalizeAddAuthenticator")
        XCTAssertEqual(finalizes, 0)
        changed = model.accounts[0]; changed.guardSecrets = changed.steamGuardSetup?.secrets
        model.update(changed)
        model.guardSetup.start(accountID: changed.id)
        try await Task.sleep(for: .milliseconds(30))
        XCTAssertEqual(model.guardSetup.step, .failed)
        let adds = await server.count("AddAuthenticator")
        XCTAssertEqual(adds, 1)
    }

    @MainActor
    func testStorageFailureNeverStartsActivationAndRetriesDoNotRepeatEnrollment() async throws {
        for method in ["AddAuthenticator", "FinalizeAddAuthenticator"] {
            let (model, root, key, server) = try fixture()
            defer { model.guardSetup.close(); model.browser.lock(); try? FileManager.default.removeItem(at: root) }
            let id = model.accounts[0].id, backups = model.store.backupsDirectory
            await server.failSavingAfter(method, backups: backups)
            model.guardSetup.start(accountID: id)
            if method == "FinalizeAddAuthenticator" {
                try await wait(model.guardSetup, for: .activation)
                model.guardSetup.submit("123456", revocationCode: "R12345")
            }
            try await wait(model.guardSetup, for: .failed)
            XCTAssertFalse(model.accounts[0].hasGuard)
            let finalizes = await server.count("FinalizeAddAuthenticator")
            XCTAssertEqual(finalizes, method == "AddAuthenticator" ? 0 : 1)
            if method == "FinalizeAddAuthenticator" { XCTAssertNotNil(try model.store.load(key: key).accounts[0].steamGuardSetup?.secrets) }
            try FileManager.default.removeItem(at: backups)
            try FileManager.default.moveItem(at: backups.appendingPathExtension("held"), to: backups)
            model.guardSetup.start(accountID: id)
            try await wait(model.guardSetup, for: method == "AddAuthenticator" ? .activation : .done)
            let adds = await server.count("AddAuthenticator"), finalizedAfterRetry = await server.count("FinalizeAddAuthenticator")
            XCTAssertEqual(adds, 1)
            XCTAssertEqual(finalizedAfterRetry, finalizes)
            if method == "AddAuthenticator" { XCTAssertNotNil(try model.store.load(key: key).accounts[0].steamGuardSetup?.secrets) }
            else { XCTAssertTrue(try model.store.load(key: key).accounts[0].hasGuard) }
        }
    }

    @MainActor
    func testAcceptedPendingDeviceCodeRecoversAnInterruptedActivation() async throws {
        let (model, root, key, server) = try fixture()
        defer { model.guardSetup.close(); model.browser.lock(); try? FileManager.default.removeItem(at: root) }
        let id = model.accounts[0].id
        model.guardSetup.start(accountID: id)
        try await wait(model.guardSetup, for: .activation)
        model.guardSetup.close()
        // Recreate the service, discarding all in-memory state as on app restart.
        model.guardSetup = SteamGuardSetupService(model: model,
            makeAuthenticator: { _ in SteamAuthenticator(send: { _ in XCTFail("Recovery must not enroll or finalize again"); throw SteamWebError.badResponse }) },
            authenticate: { login, _, code in
                let deviceCode = await code()
                XCTAssertEqual(deviceCode?.count, 5)
                return SteamAuth.Tokens(steamID: "76561198000000001", accessToken: "fixture-access", refreshToken: "fixture-refresh", accountName: login)
            })
        model.guardSetup.start(accountID: id)
        try await wait(model.guardSetup, for: .done)
        let stored = try model.store.load(key: key).accounts[0]
        XCTAssertTrue(stored.hasGuard)
        XCTAssertNil(stored.steamGuardSetup)
        XCTAssertEqual(stored.guardSecrets?.revocationCode, "R12345")
        let adds = await server.count("AddAuthenticator")
        XCTAssertEqual(adds, 1)
    }

    @MainActor
    func testRevocationConfirmationIsRequiredBeforeAnyActivationRequest() async throws {
        let (model, root, _, server) = try fixture()
        defer { model.guardSetup.close(); model.browser.lock(); try? FileManager.default.removeItem(at: root) }
        model.guardSetup.start(accountID: model.accounts[0].id)
        try await wait(model.guardSetup, for: .activation)
        XCTAssertTrue(model.guardSetup.recoverySaveVerified)
        XCTAssertEqual(model.guardSetup.recoveryCode, "R12345")
        for confirmation in ["", "R99999"] {
            model.guardSetup.submit("123456", revocationCode: confirmation)
            try await wait(model.guardSetup, for: .activation)
            let requests = await server.count("FinalizeAddAuthenticator")
            XCTAssertEqual(requests, 0)
            XCTAssertTrue(model.guardSetup.message.contains("does not match"))
        }
        model.guardSetup.submit("123456", revocationCode: " r12345 ")
        try await wait(model.guardSetup, for: .done)
        let requests = await server.count("FinalizeAddAuthenticator")
        XCTAssertEqual(requests, 1)
    }

    @MainActor
    func testActivationReadsSavedSecretsAgainAndRejectsAChangedFile() async throws {
        let (model, root, key, server) = try fixture()
        defer { model.guardSetup.close(); model.browser.lock(); try? FileManager.default.removeItem(at: root) }
        model.guardSetup.start(accountID: model.accounts[0].id)
        try await wait(model.guardSetup, for: .activation)
        var stored = try model.store.load(key: key)
        stored.accounts[0].steamGuardSetup?.secrets?.revocationCode = "R99999"
        try model.store.save(stored, key: key)
        model.guardSetup.submit("123456", revocationCode: "R12345")
        try await wait(model.guardSetup, for: .failed)
        XCTAssertTrue(model.guardSetup.message.contains("could not verify"))
        let requests = await server.count("FinalizeAddAuthenticator")
        XCTAssertEqual(requests, 0)
    }

    @MainActor
    func testDisposableSetupRequiresAReadableVerifiedBackupBeforeActivation() async throws {
        let (model, root, _, server) = try fixture(requireBackup: true)
        defer { model.guardSetup.close(); model.browser.lock(); try? FileManager.default.removeItem(at: root) }
        let id = model.accounts[0].id
        model.guardSetup.start(accountID: id)
        try await wait(model.guardSetup, for: .activation)
        model.guardSetup.submit("123456", revocationCode: "R12345")
        try await wait(model.guardSetup, for: .failed)
        XCTAssertTrue(model.guardSetup.message.contains("Save a maFile backup"))
        let requests = await server.count("FinalizeAddAuthenticator")
        XCTAssertEqual(requests, 0)
        model.guardSetup.start(accountID: id)
        try await wait(model.guardSetup, for: .activation)
        let url = root.appendingPathComponent("backup.maFile")
        try model.guardSetup.saveBackup(to: url)
        XCTAssertEqual(model.guardSetup.backupURL, url)
        let before = try MaFile.parse(Data(contentsOf: url))
        XCTAssertEqual(before.revocationCode, "R12345")
        XCTAssertEqual((try FileManager.default.attributesOfItem(atPath: url.path)[.posixPermissions] as? NSNumber)?.intValue, 0o600)
        model.guardSetup.submit("123456", revocationCode: "R12345")
        try await wait(model.guardSetup, for: .done)
        let exported = try XCTUnwrap(try JSONSerialization.jsonObject(with: Data(contentsOf: url)) as? [String: Any])
        XCTAssertEqual(exported["fully_enrolled"] as? Bool, true)
        XCTAssertEqual(exported["revocation_code"] as? String, "R12345")
    }

    @MainActor
    func testDeletingTheBackupBeforeActivationPreventsTheRequest() async throws {
        let (model, root, _, server) = try fixture(requireBackup: true)
        defer { model.guardSetup.close(); model.browser.lock(); try? FileManager.default.removeItem(at: root) }
        model.guardSetup.start(accountID: model.accounts[0].id)
        try await wait(model.guardSetup, for: .activation)
        let url = root.appendingPathComponent("backup.maFile")
        try model.guardSetup.saveBackup(to: url)
        try FileManager.default.removeItem(at: url)
        model.guardSetup.submit("123456", revocationCode: "R12345")
        try await wait(model.guardSetup, for: .failed)
        let requests = await server.count("FinalizeAddAuthenticator")
        XCTAssertEqual(requests, 0)
    }
}
