import Foundation
import CryptoKit
import VaultCore

/// Independent grant sessions; never assign these tokens to Account.webSession.
final class CargoGrantTokens: CustomStringConvertible, CustomDebugStringConvertible, CustomReflectable {
    var description: String { "CargoGrantTokens(<redacted>)" }
    var debugDescription: String { description }
    var customMirror: Mirror { Mirror(self, children: [:]) }
    private var client: Data
    private var web: Data
    init(client: Data, web: Data) {
        self.client = client.withUnsafeBytes { $0.isEmpty ? Data() : Data(bytes: $0.baseAddress!, count: $0.count) }
        self.web = web.withUnsafeBytes { $0.isEmpty ? Data() : Data(bytes: $0.baseAddress!, count: $0.count) }
    }
    func withBytes<Result>(_ body: (Data, Data) throws -> Result) rethrows -> Result { try body(client, web) }
    func zeroize() { client.resetBytes(in: 0..<client.count); web.resetBytes(in: 0..<web.count); client.removeAll(); web.removeAll() }
    deinit { zeroize() }
}

/// Drop server-provided text before an error can reach the Cargo UI.
struct CargoWebsiteLoginFailure: Error {
    let message: String
    init(_ error: Error) {
        let detail: String
        switch error {
        case SteamWebError.invalidPassword: detail = "Steam rejected the website sign-in password."
        case SteamWebError.guardCodeRejected: detail = "Steam rejected the website sign-in Guard code."
        case SteamWebError.needsEmailCode: detail = "The website sign-in requires an email Guard code."
        case SteamWebError.timedOut: detail = "The website sign-in timed out."
        case SteamWebError.eresult(let code, _) where (1...1000).contains(code): detail = "Website sign-in returned Steam error \(code)."
        case SteamWebError.http(let code) where (100...599).contains(code): detail = "Website sign-in returned HTTP \(code)."
        case SteamWebError.badResponse: detail = "Steam returned an invalid website sign-in reply."
        default: detail = "The website sign-in failed. Check the connection and try again."
        }
        message = "Steam client login succeeded. " + detail
    }
}

@MainActor
final class CargoGrantService: ObservableObject {
    typealias Login = (Account, ProxyEndpoint?, SteamConnection) async throws -> CargoGrantTokens
    private weak var model: VaultModel?
    let handoff: CargoHandoff
    private let readRecipient: () throws -> Data
    private let login: Login
    private var jobs: [UUID: Task<Void, Never>] = [:]
    private var generations: [UUID: UUID] = [:]
    @Published private(set) var busy: Set<UUID> = []
    @Published private(set) var messages: [UUID: String] = [:]
    @Published private(set) var signerFingerprint: String?
    @Published private(set) var pinnedFingerprint: String?
    @Published private(set) var candidate: CargoPublicKey?
    @Published private(set) var message: String?
    var hasActiveJobs: Bool { !jobs.isEmpty }
    var isUnlocked: Bool { model?.unlocked == true }

    convenience init(model: VaultModel) {
        self.init(model: model, handoff: CargoHandoff(), readRecipient: { try Data(contentsOf: CargoHandoff.cargoPublicURL) }, login: Self.liveLogin)
    }
    init(model: VaultModel, handoff: CargoHandoff, readRecipient: @escaping () throws -> Data, login: @escaping Login) {
        self.model = model; self.handoff = handoff; self.readRecipient = readRecipient; self.login = login
        reconcile()
    }
    func reconcile() {
        guard let model, model.unlocked else { return }
        if let pairing = model.document?.cargoPairing {
            signerFingerprint = (try? CargoHandoff.signingPublicKey(pairing))?.fingerprint
            pinnedFingerprint = pairing.cargoFingerprint
        }
        for account in model.accounts {
            guard let grant = account.cargoGrant, grant.revokedAt == nil, let steamID = account.steamID else { continue }
            if !handoff.exists(steamID: steamID) { messages[account.id] = "Grant file missing; grant again." }
        }
    }
    func createSigningKey() {
        guard let model, model.unlocked, !hasActiveJobs else { return }
        message = nil
        do {
            let pairing = model.document?.cargoPairing ?? CargoPairing(signingPrivateKey: Curve25519.Signing.PrivateKey().rawRepresentation)
            guard model.saveCargoPairing(pairing) else { throw CargoHandoffError.writeFailed }
            try handoff.publishSigner(pairing)
            reconcile()
        } catch { message = Self.safeMessage(error) }
    }
    func preparePin() {
        guard isUnlocked, !hasActiveJobs, model?.document?.cargoPairing != nil else { message = CargoHandoffError.pairingRequired.localizedDescription; return }
        candidate = nil; message = nil
        do { candidate = try CargoPublicKey(data: readRecipient(), expectedRole: .recipient) }
        catch { message = "Couldn’t read Cargo’s public key. Create its pairing key in Cargo Access first." }
    }
    func cancelPin() { candidate = nil }
    func confirmPin() {
        guard let model, model.unlocked, !hasActiveJobs, let candidate, var pairing = model.document?.cargoPairing else { return }
        pairing.cargoPublicKey = candidate.publicKey; pairing.cargoFingerprint = candidate.fingerprint
        if model.saveCargoPairing(pairing) { self.candidate = nil; reconcile() }
        else { message = CargoHandoffError.writeFailed.localizedDescription }
    }
    func grant(_ ids: [UUID]) { for id in Set(ids) { grant(id) } }
    func grant(_ id: UUID) {
        guard let model, model.unlocked, jobs[id] == nil, let account = model.accounts.first(where: { $0.id == id }) else { return }
        do {
            guard let pairing = model.document?.cargoPairing, pairing.cargoPublicKey != nil, pairing.cargoFingerprint != nil else { throw CargoHandoffError.pairingRequired }
            guard !account.login.isEmpty, !account.password.isEmpty, let steamID = account.steamID,
                  account.guardSecrets?.sharedSecretData?.count == 20, account.guardSecrets?.identitySecretData?.count == 20,
                  account.guardSecrets?.deviceID?.isEmpty == false else { throw CargoHandoffError.invalidAccount }
            try model.requireExternalConnection(for: id)
            let route = try model.proxySettings.route(for: id)
            // New client logins invalidate old client tokens. Revoke durably before either login.
            try handoff.revoke(steamID: steamID)
            if account.cargoGrant != nil { guard recordRevocation(id) else { throw CargoHandoffError.writeFailed } }
            let connection = model.steamNetwork.connection(for: id), generation = UUID()
            generations[id] = generation; busy.insert(id); messages[id] = "Signing in for Cargo…"
            jobs[id] = Task { [weak self] in
                guard let self else { return }
                defer {
                    if self.generations[id] == generation { self.jobs[id] = nil; self.generations[id] = nil; self.busy.remove(id) }
                }
                do {
                    let tokens = try await self.login(account, route, connection)
                    defer { tokens.zeroize() }
                    try Task.checkCancellation()
                    guard let model = self.model, model.unlocked, self.generations[id] == generation,
                          let current = model.accounts.first(where: { $0.id == id }), Self.sameCredentials(account, current),
                          model.document?.cargoPairing == pairing, try model.proxySettings.route(for: id) == route else { throw CargoHandoffError.accountChanged }
                    let sealed = try tokens.withBytes { try CargoHandoff.seal(account: current, clientToken: $0, webToken: $1, pairing: pairing, route: route) }
                    try self.handoff.write(sealed)
                    guard model.saveCargoGrant(sealed.metadata, accountID: id) else {
                        try self.handoff.revoke(steamID: steamID)
                        throw CargoHandoffError.writeFailed
                    }
                    self.messages[id] = "Granted to Cargo. Activate it in Cargo Access."
                } catch {
                    if self.generations[id] == generation, self.isUnlocked, !Task.isCancelled { self.messages[id] = Self.safeMessage(error) }
                }
            }
        } catch { messages[id] = Self.safeMessage(error) }
    }
    func revoke(_ ids: [UUID]) {
        guard isUnlocked else { return }
        for id in Set(ids) {
            cancel(id)
            guard let account = model?.accounts.first(where: { $0.id == id }), let steamID = account.steamID else { continue }
            do {
                try handoff.revoke(steamID: steamID)
                guard recordRevocation(id) else { throw CargoHandoffError.writeFailed }
                messages[id] = "Revoked from Cargo; account and history kept."
            } catch { messages[id] = Self.safeMessage(error) }
        }
    }
    private func recordRevocation(_ id: UUID) -> Bool {
        guard var metadata = model?.accounts.first(where: { $0.id == id })?.cargoGrant else { return true }
        metadata.revokedAt = Date()
        return model?.saveCargoGrant(metadata, accountID: id) == true
    }
    func accountChanged(_ old: Account, to new: Account?) {
        if new == nil || !Self.sameCredentials(old, new!) { cancel(old.id) }
    }
    private static func sameCredentials(_ a: Account, _ b: Account) -> Bool {
        a.login == b.login && a.password == b.password && a.steamID == b.steamID && a.guardSecrets == b.guardSecrets
    }
    private func cancel(_ id: UUID) {
        // Keep the account busy until its login actually exits: overlapping client
        // logins could invalidate the token produced by a newer grant.
        jobs[id]?.cancel()
    }
    func lock() {
        for id in Array(jobs.keys) { cancel(id) }
        messages = [:]; candidate = nil; signerFingerprint = nil; pinnedFingerprint = nil; message = nil
    }
    private static func safeMessage(_ error: Error) -> String {
        if let error = error as? CargoHandoffError { return error.localizedDescription }
        if let error = error as? CargoWebsiteLoginFailure { return error.message }
        if let error = error as? SteamClientLogin.Failure { return error.localizedDescription }
        if error is CancellationError { return "Cargo grant cancelled." }
        return "Couldn’t grant Cargo access. Check the account and connection, then try again."
    }
    /// Steam may reject reuse of the code consumed by the preceding client login.
    /// Wait locally for a new period; never submit the same code to both logins.
    static func freshWebsiteGuardCode(sharedSecret: String, excluding previous: String,
                                      now: @Sendable () async -> Int64 = { await SteamTime.shared.now() },
                                      wait: @Sendable (Int64) async throws -> Void = { try await Task.sleep(nanoseconds: UInt64($0) * 1_000_000_000) }) async -> String? {
        for attempt in 0..<3 {
            guard !Task.isCancelled else { return nil }
            let time = await now()
            guard time >= 0, let code = SteamGuard.code(sharedSecretBase64: sharedSecret, time: time) else { return nil }
            if code != previous { return code }
            guard attempt < 2 else { return nil }
            do { try await wait(SteamGuard.period - time % SteamGuard.period + 1) }
            catch { return nil }
        }
        return nil
    }

    private static func liveLogin(account: Account, route: ProxyEndpoint?, connection: SteamConnection) async throws -> CargoGrantTokens {
        guard let resources = Bundle.main.resourceURL, let steamID = account.steamID, let secret = account.guardSecrets?.sharedSecret,
              let code = SteamGuard.code(sharedSecretBase64: secret, time: await SteamTime.shared.now()) else { throw CargoHandoffError.invalidAccount }
        let client = try await SteamClientLogin(runtime: resources.appendingPathComponent("TF2Runtime/node"), script: resources.appendingPathComponent("TF2Utility/login.cjs"), steamID: steamID, proxyEndpoint: route)
            .signIn(login: account.login, password: account.password, code: code)
        defer { client.zeroize() }
        var web: SteamAuth.Tokens
        do {
            web = try await SteamAuth(connection: connection).signIn(accountName: account.login, password: account.password) {
                await Self.freshWebsiteGuardCode(sharedSecret: secret, excluding: code)
            }
        } catch { throw CargoWebsiteLoginFailure(error) }
        defer { web.refreshToken = ""; web.accessToken = "" }
        guard web.steamID == steamID else { throw CargoHandoffError.invalidToken }
        var webBytes = Data(web.refreshToken.utf8)
        defer { webBytes.resetBytes(in: 0..<webBytes.count) }
        return client.withBytes { CargoGrantTokens(client: $0, web: webBytes) }
    }
}

extension VaultModel {
    @discardableResult
    func saveCargoPairing(_ pairing: CargoPairing) -> Bool {
        guard unlocked, var doc = document, let key else { return false }
        doc.cargoPairing = pairing
        do { try store.save(doc, key: key); replaceDocument(doc); return true }
        catch { errorMessage = "Couldn’t save Cargo pairing."; return false }
    }
    @discardableResult
    func saveCargoGrant(_ metadata: CargoGrant, accountID: UUID) -> Bool {
        guard unlocked, flushAllHistory(), var doc = document, let index = doc.accounts.firstIndex(where: { $0.id == accountID }) else { return false }
        let before = doc.accounts[index]
        doc.accounts[index].cargoGrant = metadata
        return persist(doc, recording: [changeEntry(before: before, after: doc.accounts[index])])
    }
}
