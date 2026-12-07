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
    func testArchivedAccountIsNeverGranted() async throws {
        let (model, handoff, account, _) = try fixture()
        let service = CargoGrantService(model: model, handoff: handoff, readRecipient: { Data() }, login: { _,_,_ in try Self.tokens() })
        model.setArchived(account.id, true)
        service.grant(account.id); try await finish(service)
        XCTAssertFalse(handoff.exists(steamID: account.steamID!))
        XCTAssertNil(model.accounts[0].cargoGrant)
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
    func testTargetSelectionStagesExactFingerprintAndConfirmationRoutesGrantAndRevocation() async throws {
        let (model, normal, account, pairing) = try fixture()
        let testing = CargoHandoff(directory: normal.directory.deletingLastPathComponent().appendingPathComponent("test-handoff"))
        let tokens = try Self.tokens()
        defer { tokens.zeroize() }
        let old = try tokens.withBytes { try CargoHandoff.seal(account: account, clientToken: $0, webToken: $1, pairing: pairing, route: nil) }
        try normal.write(old); XCTAssertTrue(model.saveCargoGrant(old.metadata, accountID: account.id))
        let normalKey = try CargoPublicKey(role: .recipient, publicKey: pairing.cargoPublicKey!)
        let testKey = try CargoPublicKey(role: .recipient, publicKey: Curve25519.KeyAgreement.PrivateKey().publicKey.rawRepresentation)
        var reads: [CargoDestination] = [], logins = 0
        let service = CargoGrantService(model: model, allowsTestDestination: true,
            handoffs: { $0 == .cargo ? normal : testing }, readRecipient: { target in
                reads.append(target); return try (target == .cargo ? normalKey : testKey).encoded()
            }, login: { _, _, _ in
                logins += 1
                XCTAssertFalse(normal.exists(steamID: account.steamID!))
                XCTAssertFalse(testing.exists(steamID: account.steamID!))
                XCTAssertNotNil(model.accounts[0].cargoGrant?.revokedAt)
                return try Self.tokens()
            })
        service.selectDestination(.cargoTest); service.preparePin()
        XCTAssertEqual(reads, [.cargoTest]); XCTAssertEqual(service.candidateDestination, .cargoTest)
        XCTAssertEqual(service.candidate?.fingerprint, testKey.fingerprint)
        XCTAssertEqual(model.document?.cargoPairing, pairing)
        XCTAssertTrue(normal.exists(steamID: account.steamID!)); XCTAssertFalse(FileManager.default.fileExists(atPath: testing.directory.path))
        service.confirmPin()
        XCTAssertEqual(model.document?.cargoPairing?.destination, .cargoTest)
        XCTAssertEqual(model.document?.cargoPairing?.cargoFingerprint, testKey.fingerprint)
        XCTAssertTrue(FileManager.default.fileExists(atPath: testing.signingPublicURL.path))
        // Pairing does not transfer or revoke any existing account grant.
        XCTAssertTrue(normal.exists(steamID: account.steamID!)); XCTAssertEqual(logins, 0)
        service.reconcile(); XCTAssertNil(service.messages[account.id])
        service.grant(account.id); try await finish(service)
        XCTAssertEqual(logins, 1); XCTAssertNil(service.messages[account.id]?.range(of: "Couldn’t"))
        XCTAssertFalse(normal.exists(steamID: account.steamID!)); XCTAssertTrue(testing.exists(steamID: account.steamID!))
        XCTAssertEqual(model.accounts[0].cargoGrant?.destination, .cargoTest)
        XCTAssertEqual(model.accounts[0].webSession, account.webSession)
        // Changing the current pin must not redirect revoke away from the grant.
        service.selectDestination(.cargo); service.preparePin(); service.confirmPin()
        XCTAssertEqual(model.document?.cargoPairing?.destination, .cargo)
        service.revoke([account.id])
        XCTAssertFalse(testing.exists(steamID: account.steamID!))
        XCTAssertNotNil(model.accounts[0].cargoGrant?.revokedAt)
        XCTAssertEqual(model.accounts[0].cargoGrant?.destination, .cargoTest)
    }

    func testCrossTargetFailedRegrantRemovesBothFilesBeforeLoginAndKeepsOldDestinationRevoked() async throws {
        let (model, normal, account, pairing) = try fixture()
        let testing = CargoHandoff(directory: normal.directory.deletingLastPathComponent().appendingPathComponent("test-handoff"))
        let tokens = try Self.tokens(); defer { tokens.zeroize() }
        let old = try tokens.withBytes { try CargoHandoff.seal(account: account, clientToken: $0, webToken: $1, pairing: pairing, route: nil) }
        try normal.write(old); XCTAssertTrue(model.saveCargoGrant(old.metadata, accountID: account.id))
        var target = pairing; target.destination = .cargoTest
        let stale = try tokens.withBytes { try CargoHandoff.seal(account: account, clientToken: $0, webToken: $1, pairing: target, route: nil) }
        try testing.write(stale); XCTAssertTrue(model.saveCargoPairing(target))
        let service = CargoGrantService(model: model, allowsTestDestination: true,
            handoffs: { $0 == .cargo ? normal : testing }, readRecipient: { _ in Data() }, login: { _, _, _ in
                XCTAssertFalse(normal.exists(steamID: account.steamID!)); XCTAssertFalse(testing.exists(steamID: account.steamID!))
                throw CargoHandoffError.invalidToken
            })
        service.grant(account.id); try await finish(service)
        XCTAssertFalse(normal.exists(steamID: account.steamID!)); XCTAssertFalse(testing.exists(steamID: account.steamID!))
        XCTAssertEqual(model.accounts[0].cargoGrant?.destination, .cargo)
        XCTAssertNotNil(model.accounts[0].cargoGrant?.revokedAt)
    }

    func testNormalAppRejectsTestTargetAndChangingStagedTargetClearsCandidate() throws {
        let (model, normal, _, pairing) = try fixture()
        var reads = 0
        let key = try CargoPublicKey(role: .recipient, publicKey: pairing.cargoPublicKey!)
        let service = CargoGrantService(model: model, allowsTestDestination: false,
            handoffs: { _ in normal }, readRecipient: { _ in reads += 1; return try key.encoded() },
            login: { _, _, _ in XCTFail(); return try Self.tokens() })
        service.selectDestination(.cargoTest)
        XCTAssertEqual(service.selectedDestination, .cargo); XCTAssertEqual(reads, 0)
        service.preparePin(); XCTAssertNotNil(service.candidate)
        service.selectDestination(.cargo); XCTAssertNil(service.candidate); XCTAssertNil(service.candidateDestination)
        service.confirmPin(); XCTAssertEqual(model.document?.cargoPairing, pairing)
    }

}

private actor CargoGuardTestClock {
    var time: Int64 = 1000
    var waits: [Int64] = []
    func advance(_ seconds: Int64) { waits.append(seconds); time += seconds }
}
