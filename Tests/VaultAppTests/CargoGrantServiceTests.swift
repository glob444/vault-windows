import XCTest
import CryptoKit
@testable import VaultCore
@testable import VaultApp

@MainActor
final class CargoGrantServiceTests: XCTestCase {
    private func fixture() throws -> (VaultModel, CargoHandoff, Account, CargoPairing) {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("vault-cargo-service-\(UUID())")
        addTeardownBlock { try? FileManager.default.removeItem(at: root) }
        var account = Account(displayName: "Fixture", login: "fixture", password: "fixture-password", steamID: "76561198000000000",
            guardSecrets: GuardSecrets(sharedSecret: Data(repeating: 1, count: 20).base64EncodedString(), identitySecret: Data(repeating: 2, count: 20).base64EncodedString(), deviceID: "android:fixture"), notes: "preserve")
        account.webSession = WebSession(steamID: account.steamID!, accessToken: "OLD-ACCESS", refreshToken: "OLD-REFRESH")
        let recipient = Curve25519.KeyAgreement.PrivateKey()
        let pairing = CargoPairing(signingPrivateKey: Curve25519.Signing.PrivateKey().rawRepresentation, cargoPublicKey: recipient.publicKey.rawRepresentation, cargoFingerprint: CargoPublicKey.fingerprint(recipient.publicKey.rawRepresentation))
        var document = VaultDocument(accounts: [account]); document.cargoPairing = pairing
        let store = VaultStore(directory: root.appendingPathComponent("store")), key = SymmetricKey(size: .bits256)
        try store.save(document, key: key)
        let model = VaultModel(store: store, key: key, document: document, accountsDirectory: root.appendingPathComponent("inbox"))
        return (model, CargoHandoff(directory: root.appendingPathComponent("handoff")), account, pairing)
    }
    private static func tokens() throws -> CargoGrantTokens {
        func token(_ aud: [String]) throws -> Data {
            let body = try JSONSerialization.data(withJSONObject: ["sub":"76561198000000000", "aud":aud, "iat":1600000000, "exp":4102444800]).base64EncodedString().replacingOccurrences(of: "+", with: "-").replacingOccurrences(of: "/", with: "_").replacingOccurrences(of: "=", with: "")
            return Data("e30.\(body).SYNTHETIC".utf8)
        }
        return try CargoGrantTokens(client: token(["client", "web"]), web: token(["mobile", "web"]))
    }
    private func finish(_ service: CargoGrantService) async throws {
        let deadline = ContinuousClock.now + .seconds(3)
        while service.hasActiveJobs && ContinuousClock.now < deadline { try await Task.sleep(for: .milliseconds(10)) }
        XCTAssertFalse(service.hasActiveJobs)
    }
    func testGrantRevokePreserveNotebookAndMobileSessionAndStaleEditorsCannotUndoMetadata() async throws {
        let (model, handoff, account, _) = try fixture()
        let service = CargoGrantService(model: model, handoff: handoff, readRecipient: { Data() }, login: { _,_,_ in try Self.tokens() })
        service.grant(account.id); try await finish(service)
        XCTAssertTrue(handoff.exists(steamID: account.steamID!))
        var current = model.accounts[0]
        XCTAssertNotNil(current.cargoGrant); XCTAssertNil(current.cargoGrant?.revokedAt)
        current.cargoGrant = nil
        XCTAssertEqual(current, account)
        var stale = account; stale.notes = "new note"; model.update(stale)
        XCTAssertNotNil(model.accounts[0].cargoGrant)
        XCTAssertEqual(model.accounts[0].webSession, account.webSession)
        service.revoke([account.id])
        XCTAssertFalse(handoff.exists(steamID: account.steamID!))
        XCTAssertNotNil(model.accounts[0].cargoGrant?.revokedAt)
        XCTAssertEqual(model.accounts[0].notes, "new note")
        XCTAssertTrue(model.history!.entries.contains { $0.summary == "Granted to Cargo" })
        XCTAssertTrue(model.history!.entries.contains { $0.summary == "Revoked from Cargo" })
    }
    func testRegrantDeletesOldFileBeforeLoginAndFailedReplacementStaysRevoked() async throws {
        let (model, handoff, account, pairing) = try fixture(), tokens = try Self.tokens()
        let sealed = try tokens.withBytes { try CargoHandoff.seal(account: account, clientToken: $0, webToken: $1, pairing: pairing, route: nil) }
        try handoff.write(sealed); XCTAssertTrue(model.saveCargoGrant(sealed.metadata, accountID: account.id))
        let service = CargoGrantService(model: model, handoff: handoff, readRecipient: { Data() }, login: { _,_,_ in
            XCTAssertFalse(handoff.exists(steamID: account.steamID!))
            throw CargoHandoffError.invalidToken
        })
        service.grant(account.id); try await finish(service)
        XCTAssertFalse(handoff.exists(steamID: account.steamID!))
        XCTAssertNotNil(model.accounts[0].cargoGrant?.revokedAt)
        XCTAssertEqual(model.accounts[0].webSession, account.webSession)
    }
    func testLockDuringLoginCannotPublishLateGrant() async throws {
        let (model, handoff, account, _) = try fixture()
        var continuation: CheckedContinuation<CargoGrantTokens,Never>?
        let service = CargoGrantService(model: model, handoff: handoff, readRecipient: { Data() }, login: { _,_,_ in await withCheckedContinuation { continuation = $0 } })
        service.grant(account.id)
        while continuation == nil { await Task.yield() }
        service.lock(); model.lock()
        continuation?.resume(returning: try Self.tokens())
        try await Task.sleep(for: .milliseconds(50))
        XCTAssertFalse(handoff.exists(steamID: account.steamID!))
        XCTAssertFalse(service.hasActiveJobs)
    }
    func testRevokeDuringLoginPreventsOverlappingReplacementAndLatePublication() async throws {
        let (model, handoff, account, _) = try fixture()
        var continuation: CheckedContinuation<CargoGrantTokens,Never>?
        var loginCount = 0
        let service = CargoGrantService(model: model, handoff: handoff, readRecipient: { Data() }, login: { _,_,_ in
            loginCount += 1
            return await withCheckedContinuation { continuation = $0 }
        })
        service.grant(account.id)
        while continuation == nil { await Task.yield() }
        service.revoke([account.id])
        service.grant(account.id)
        XCTAssertTrue(service.hasActiveJobs)
        XCTAssertEqual(loginCount, 1)
        let tokens = try Self.tokens()
        XCTAssertEqual(String(describing: tokens), "CargoGrantTokens(<redacted>)")
        XCTAssertEqual(Mirror(reflecting: tokens).children.count, 0)
        continuation?.resume(returning: tokens)
        try await finish(service)
        XCTAssertFalse(handoff.exists(steamID: account.steamID!))
        XCTAssertNil(model.accounts[0].cargoGrant)
        tokens.withBytes { XCTAssertTrue($0.isEmpty); XCTAssertTrue($1.isEmpty) }
    }
    func testWebsiteGuardWaitsForDifferentCodeAndCancellationStopsWaiting() async throws {
        let secret = Data(repeating: 4, count: 20).base64EncodedString()
        let previous = try XCTUnwrap(SteamGuard.code(sharedSecretBase64: secret, time: 1000))
        let clock = CargoGuardTestClock()
        let next = await CargoGrantService.freshWebsiteGuardCode(sharedSecret: secret, excluding: previous,
            now: { await clock.time }, wait: { await clock.advance($0) })
        XCTAssertNotNil(next); XCTAssertNotEqual(next, previous)
        let waits = await clock.waits
        XCTAssertEqual(waits, [21])
        let cancelled = await CargoGrantService.freshWebsiteGuardCode(sharedSecret: secret, excluding: previous,
            now: { 1000 }, wait: { _ in throw CancellationError() })
        XCTAssertNil(cancelled)
    }
    func testWebsiteFailureNeverDisplaysServerText() throws {
        for error in [SteamWebError.eresult(88, "CANARY-SECRET-SERVER-TEXT"), .steam("CANARY-SECRET-SERVER-TEXT"), .needsEmailCode("CANARY-SECRET-SERVER-TEXT")] {
            let failure = CargoWebsiteLoginFailure(error)
            XCTAssertTrue(failure.message.hasPrefix("Steam client login succeeded."))
            XCTAssertFalse(failure.message.contains("CANARY"))
        }
        XCTAssertTrue(CargoWebsiteLoginFailure(SteamWebError.eresult(88, nil)).message.contains("Steam error 88"))
    }
    func testPinRequiresConfirmationAndMissingFileIsReported() throws {
        let (model, handoff, account, _) = try fixture()
        let candidate = try CargoPublicKey(role: .recipient, publicKey: Curve25519.KeyAgreement.PrivateKey().publicKey.rawRepresentation)
        let other = try CargoPublicKey(role: .recipient, publicKey: Curve25519.KeyAgreement.PrivateKey().publicKey.rawRepresentation)
        var published = try candidate.encoded()
        let service = CargoGrantService(model: model, handoff: handoff, readRecipient: { published }, login: { _,_,_ in XCTFail(); return try Self.tokens() })
        let before = model.document!.cargoPairing
        service.preparePin(); published = try other.encoded()
        XCTAssertEqual(model.document!.cargoPairing, before)
        service.confirmPin()
        XCTAssertEqual(model.document?.cargoPairing?.cargoPublicKey, candidate.publicKey)
        XCTAssertEqual(model.document?.cargoPairing?.cargoFingerprint, candidate.fingerprint)
        XCTAssertTrue(model.saveCargoGrant(CargoGrant(grantID: UUID(), grantedAt: Date(), tokenExpiresAt: .distantFuture), accountID: account.id))
        service.reconcile()
        XCTAssertEqual(service.messages[account.id], "Grant file missing; grant again.")
    }
}

private actor CargoGuardTestClock {
    var time: Int64 = 1000
    var waits: [Int64] = []
    func advance(_ seconds: Int64) { waits.append(seconds); time += seconds }
}
