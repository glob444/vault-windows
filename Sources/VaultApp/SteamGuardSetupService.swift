import Foundation
import VaultCore

struct SteamGuardSetupPresentation: Identifiable { let id: UUID }

private actor PendingGuardCode {
    private(set) var used = false
    func generate(secret: String?, offset: Int64) -> String? {
        let value = secret.flatMap { SteamGuard.code(sharedSecretBase64: $0, time: Int64(Date().timeIntervalSince1970) + offset) }
        used = value != nil
        return value
    }
}

@MainActor
final class SteamGuardSetupService: ObservableObject {
    enum Step { case working, loginCode, phone, phoneEmail, phoneCode, activation, done, failed }
    struct Input { var value: String; var country: String; var revocationCode: String }
    @Published var step: Step = .working
    @Published var message = ""
    @Published var recoveryCode = ""
    @Published var accountName = ""
    @Published var country = ""
    @Published private(set) var recoverySaveVerified = false
    @Published private(set) var backupURL: URL?
    let requiresExternalBackup: Bool
    private weak var model: VaultModel?
    private var task: Task<Void, Never>?
    private var continuation: CheckedContinuation<Input, Error>?
    private var accountID: UUID?
    private var generation = UUID()
    private var saving = false
    private struct PendingResponse {
        let id: UUID
        let login: String
        let steamID: String
        let record: SteamGuardSetupRecord
        var finalized = false
    }
    private var pendingResponse: PendingResponse?
    private let makeAuthenticator: (SteamConnection) -> SteamAuthenticator
    private let authenticateOverride: ((String, String, @Sendable () async -> String?) async throws -> SteamAuth.Tokens)?
    var hasActiveOperation: Bool { task != nil }

    init(model: VaultModel, makeAuthenticator: @escaping (SteamConnection) -> SteamAuthenticator = { SteamAuthenticator(connection: $0) },
         authenticate: ((String, String, @Sendable () async -> String?) async throws -> SteamAuth.Tokens)? = nil,
         requiresExternalBackup: Bool? = nil) {
        self.model = model; self.makeAuthenticator = makeAuthenticator; self.authenticateOverride = authenticate
        self.requiresExternalBackup = requiresExternalBackup ?? model.usesDisposableStorage
    }

    func start(accountID: UUID) {
        guard let model, model.unlocked, task == nil else { return }
        self.accountID = accountID
        generation = UUID(); let run = generation
        step = .working; recoveryCode = ""; accountName = ""; country = ""
        recoverySaveVerified = false; backupURL = nil
        message = "Signing in with the saved account details…"
        model.guardSetupPresentation = SteamGuardSetupPresentation(id: accountID)
        task = Task {
            do { try await runSetup(accountID: accountID, run: run) }
            catch {
                guard self.generation == run else { return }
                self.step = .failed
                self.message = error.localizedDescription
            }
            if self.generation == run { self.task = nil }
        }
    }

    func submit(_ value: String = "", country: String = "", revocationCode: String = "") {
        guard let waiting = continuation else { return }
        continuation = nil
        step = .working; message = "Checking with Steam…"
        waiting.resume(returning: Input(value: value.trimmingCharacters(in: .whitespacesAndNewlines), country: country.uppercased(),
            revocationCode: revocationCode.trimmingCharacters(in: .whitespacesAndNewlines).uppercased()))
    }

    func close() {
        generation = UUID(); task?.cancel(); task = nil
        continuation?.resume(throwing: CancellationError()); continuation = nil
        recoveryCode = ""; accountName = ""; country = ""; model?.guardSetupPresentation = nil
        recoverySaveVerified = false; backupURL = nil
    }
    func lock() { close(); pendingResponse = nil }
    func accountChanged(_ old: Account, to new: Account?) {
        guard !saving, old.id == accountID else { return }
        if new == nil || new?.archived != old.archived || new?.login != old.login || new?.password != old.password ||
            new?.steamID != old.steamID || new?.guardSecrets != old.guardSecrets || new?.steamGuardSetup != old.steamGuardSetup {
            close()
        }
    }

    private func ask(_ next: Step, _ text: String) async throws -> Input {
        try Task.checkCancellation()
        step = next; message = text
        return try await withCheckedThrowingContinuation { continuation = $0 }
    }

    private func checked(_ id: UUID, run: UUID, login: String? = nil, password: String? = nil) throws -> Account {
        try Task.checkCancellation()
        guard generation == run, let model, model.unlocked,
              let account = model.accounts.first(where: { $0.id == id }), !account.archived, account.guardSecrets == nil,
              login == nil || account.login == login, password == nil || account.password == password else { throw CancellationError() }
        return account
    }

    private func save(_ id: UUID, run: UUID, recording: Bool = false, change: (inout Account) throws -> Void) throws {
        _ = try checked(id, run: run)
        guard let model, var doc = model.document, let index = doc.accounts.firstIndex(where: { $0.id == id }) else { throw CancellationError() }
        let previous = doc.accounts[index]
        try change(&doc.accounts[index]); doc.accounts[index].updatedAt = Date()
        saving = true; defer { saving = false }
        let saved = recording ? model.persist(doc, recording: [model.changeEntry(before: previous, after: doc.accounts[index])]) : model.persist(doc)
        guard saved else { throw SteamWebError.steam("Vault could not save the latest setup state. Fix the storage issue, then retry. Previously saved authenticator secrets remain encrypted in Vault.") }
    }

    /// Read from the encrypted file, not just the model's in-memory copy. Date
    /// fields intentionally are not compared because disk encoding rounds them.
    private func verifiedSavedSetup(_ id: UUID, run: UUID, expected: SteamGuardSetupRecord) throws -> SteamGuardSetupRecord {
        let account = try checked(id, run: run)
        guard let model, let key = model.key,
              let stored = try model.store.load(key: key).accounts.first(where: { $0.id == id }),
              stored.login == account.login, stored.steamID == account.steamID,
              let pending = stored.steamGuardSetup, pending.stage == .activation,
              pending.deviceID == expected.deviceID, pending.secrets == expected.secrets,
              let secrets = pending.secrets, let raw = secrets.maFileJSON,
              let revocation = secrets.revocationCode, !revocation.isEmpty else {
            throw SteamWebError.steam("Vault could not verify the saved authenticator. Activation has not been sent. Keep this setup open and fix the storage issue.")
        }
        let maFile = try MaFile.parse(Data(raw.utf8))
        guard maFile.revocationCode == revocation, maFile.sharedSecret == secrets.sharedSecret,
              maFile.identitySecret == secrets.identitySecret, maFile.deviceID == pending.deviceID,
              maFile.steamID == account.steamID, maFile.accountName.caseInsensitiveCompare(account.login) == .orderedSame else {
            throw SteamWebError.badResponse
        }
        return pending
    }

    func saveBackup(to url: URL) throws {
        guard step == .activation, let id = accountID,
              let record = try checked(id, run: generation).steamGuardSetup else { throw CancellationError() }
        let saved = try verifiedSavedSetup(id, run: generation, expected: record)
        guard let raw = saved.secrets?.maFileJSON else { throw SteamWebError.badResponse }
        try writeVerifiedBackup(raw, to: url)
        backupURL = url
    }

    private func writeVerifiedBackup(_ raw: String, to url: URL) throws {
        let data = Data(raw.utf8)
        try data.write(to: url, options: [.atomic])
        try FileManager.default.setAttributes([.posixPermissions: 0o600], ofItemAtPath: url.path)
        guard try Data(contentsOf: url) == data else { throw SteamWebError.steam("The maFile backup could not be verified. Save it again before activating.") }
    }

    private func verifyRequiredBackup(record: SteamGuardSetupRecord) throws {
        guard requiresExternalBackup else { return }
        guard let url = backupURL, let raw = record.secrets?.maFileJSON,
              (try? Data(contentsOf: url)) == Data(raw.utf8) else {
            throw SteamWebError.steam("Save a maFile backup before activation. Vault Test discards its encryption key when it quits.")
        }
    }

    private func runSetup(accountID id: UUID, run: UUID) async throws {
        guard let model else { throw CancellationError() }
        var account = try checked(id, run: run)
        if account.steamRegistration?.pending == true {
            saving = true
            defer { saving = false }
            try model.finishSteamRegistration(accountID: id)
        }
        account = try checked(id, run: run)
        guard BrowserPagePolicy.validAccountName(account.login), !account.password.isEmpty else {
            throw SteamWebError.steam("Save a login and password first, or finish entering them in the signup tab.")
        }
        accountName = account.login
        country = account.steamGuardSetup?.country ?? account.steamRegistration?.country ?? ""
        let login = account.login, password = account.password
        if let pending = pendingResponse, pending.id == id {
            guard pending.login == login, pending.steamID == account.steamID else { throw SteamWebError.badResponse }
            if pending.finalized {
                try save(id, run: run, recording: true) { $0.guardSecrets = pending.record.secrets; $0.guardAddedAt = Date(); $0.steamGuardSetup = nil }
                pendingResponse = nil
                recoveryCode = pending.record.secrets?.revocationCode ?? ""
                step = .done; message = "Steam Guard is active and saved in Vault."
                return
            }
            try save(id, run: run) { $0.steamGuardSetup = pending.record }
            pendingResponse = nil
            account = try checked(id, run: run)
        }
        let connection = model.steamNetwork.connection(for: id)
        let api = makeAuthenticator(connection)
        let pendingSecret = account.steamGuardSetup?.secrets?.sharedSecret
        let pendingTimeOffset = account.steamGuardSetup?.serverTimeOffset ?? 0
        let pendingCode = PendingGuardCode()
        let deviceCode: @Sendable () async -> String? = { await pendingCode.generate(secret: pendingSecret, offset: pendingTimeOffset) }
        if let raw = account.steamGuardSetup?.secrets?.maFileJSON {
            let maFile = try MaFile.parse(Data(raw.utf8))
            guard maFile.accountName.caseInsensitiveCompare(login) == .orderedSame, maFile.steamID == account.steamID else {
                throw SteamWebError.steam("The saved pending authenticator belongs to different account details. Restore this account’s original login before resuming setup.")
            }
        }
        let tokens: SteamAuth.Tokens
        if let authenticateOverride { tokens = try await authenticateOverride(login, password, deviceCode) }
        else {
            tokens = try await SteamAuth(connection: connection).signIn(accountName: login, password: password, emailCode: { [weak self] hint in
                guard let self else { throw CancellationError() }
                return try await self.ask(.loginCode, "Enter the Steam sign-in code sent to \(hint ?? "your email").").value
            }, code: deviceCode)
        }
        account = try checked(id, run: run, login: login, password: password)
        guard tokens.accountName.caseInsensitiveCompare(login) == .orderedSame, BrowserPagePolicy.validSteamID(tokens.steamID),
              account.steamID == nil || account.steamID == tokens.steamID,
              !model.accounts.contains(where: { $0.id != id && $0.steamID == tokens.steamID }) else {
            throw SteamWebError.steam("Steam’s signed-in identity does not match this account. No authenticator was added.")
        }
        let session = WebSession(steamID: tokens.steamID, accessToken: tokens.accessToken, refreshToken: tokens.refreshToken)
        try save(id, run: run) {
            $0.steamID = tokens.steamID; $0.webSession = session
            if $0.steamRegistration != nil { $0.steamRegistration?.verified = true }
        }
        var record = try checked(id, run: run).steamGuardSetup ?? SteamGuardSetupRecord()
        // A completed sign-in that accepted this pending secret's device code
        // proves it is active, even if Vault quit before saving finalization.
        if await pendingCode.used, var secrets = record.secrets,
           let json = secrets.maFileJSON,
           var raw = try JSONSerialization.jsonObject(with: Data(json.utf8)) as? [String: Any] {
            raw["fully_enrolled"] = true
            raw["Session"] = ["SteamID": session.steamID, "AccessToken": session.accessToken, "RefreshToken": session.refreshToken, "SessionID": session.sessionID]
            secrets.maFileJSON = String(decoding: try JSONSerialization.data(withJSONObject: raw, options: [.sortedKeys]), as: UTF8.self)
            record.secrets = secrets
            pendingResponse = PendingResponse(id: id, login: login, steamID: session.steamID, record: record, finalized: true)
            try save(id, run: run, recording: true) { $0.guardSecrets = secrets; $0.guardAddedAt = Date(); $0.steamGuardSetup = nil }
            pendingResponse = nil
            recoveryCode = secrets.revocationCode ?? ""
            step = .done; message = "Steam accepted the saved authenticator. Steam Guard is active and ready in Vault."
            return
        }
        var phonePasses = 0
        while record.stage != .activation {
            _ = try checked(id, run: run)
            if record.stage != .requesting {
                phonePasses += 1
                guard phonePasses <= 1 else { throw SteamAuthenticatorError.phoneRequired }
                try await addPhone(api: api, session: session, record: &record, id: id, run: run)
            }
            record.stage = .requesting
            try save(id, run: run) { $0.steamGuardSetup = record }
            step = .working; message = "Adding a Steam Guard authenticator…"
            do {
                let response = try await api.add(session: session, login: login, record: record)
                _ = try checked(id, run: run)
                pendingResponse = PendingResponse(id: id, login: login, steamID: session.steamID, record: response)
                try save(id, run: run) { $0.steamGuardSetup = response }
                pendingResponse = nil; record = response
            } catch SteamAuthenticatorError.phoneRequired {
                record.stage = .phone
                try save(id, run: run) { $0.steamGuardSetup = record }
            }
        }
        let saved = try verifiedSavedSetup(id, run: run, expected: record)
        recoveryCode = saved.secrets?.revocationCode ?? ""
        recoverySaveVerified = true
        var prompt = "Save your revocation code, then re-enter it to confirm your copy. Enter Steam’s activation code when you’re ready to enable Steam Guard."
        while true {
            let input = try await ask(.activation, prompt)
            _ = try checked(id, run: run)
            guard input.revocationCode == recoveryCode.uppercased() else {
                prompt = "The revocation code does not match. Re-enter the code you saved. Steam Guard has not been activated."
                continue
            }
            _ = try verifiedSavedSetup(id, run: run, expected: record)
            try verifyRequiredBackup(record: record)
            do {
                let secrets = try await api.finalize(session: session, record: record, activationCode: input.value)
                _ = try checked(id, run: run)
                var completed = record; completed.secrets = secrets
                pendingResponse = PendingResponse(id: id, login: login, steamID: session.steamID, record: completed, finalized: true)
                try save(id, run: run, recording: true) { $0.guardSecrets = secrets; $0.guardAddedAt = Date(); $0.steamGuardSetup = nil }
                pendingResponse = nil
                step = .done
                message = "Steam Guard is active. Vault now generates codes for \(login); its SDA-compatible maFile is ready to export."
                if let url = backupURL, let raw = secrets.maFileJSON {
                    do {
                        try writeVerifiedBackup(raw, to: url)
                    } catch {
                        message += " The backup could not be updated after activation. Export a fresh maFile before quitting."
                        backupURL = nil
                    }
                }
                model.statusMessage = "Steam Guard added for \(login)"
                return
            } catch SteamAuthenticatorError.invalidCode { prompt = SteamAuthenticatorError.invalidCode.localizedDescription }
        }
    }

    private func addPhone(api: SteamAuthenticator, session: WebSession, record: inout SteamGuardSetupRecord, id: UUID, run: UUID) async throws {
        if try await api.phoneVerified(session: session) {
            record.stage = .requesting
            try saveVerifiedPhone(record, id: id, run: run)
            return
        }
        _ = try checked(id, run: run)
        if record.stage == .phone {
            let input = try await ask(.phone, "Steam requires a verified phone number. Enter it with the country prefix and the two-letter country code.")
            _ = try checked(id, run: run)
            let email = try await api.setPhone(session: session, number: input.value, country: input.country)
            _ = try checked(id, run: run)
            record.phoneNumber = input.value; record.country = input.country; record.emailHint = email; record.stage = .phoneEmail
            try save(id, run: run) { $0.steamGuardSetup = record }
        }
        if record.stage == .phoneEmail {
            repeat {
                _ = try await ask(.phoneEmail, "Open Steam’s confirmation link sent to \(record.emailHint ?? "your email"), then continue.")
                _ = try checked(id, run: run)
            } while try await api.awaitingPhoneEmail(session: session)
            try await api.sendPhoneSMS(session: session)
            _ = try checked(id, run: run)
            record.stage = .phoneSMS
            try save(id, run: run) { $0.steamGuardSetup = record }
        }
        if record.stage == .phoneSMS {
            let input = try await ask(.phoneCode, "Enter the phone-verification code Steam sent by SMS.")
            _ = try checked(id, run: run)
            try await api.verifyPhone(session: session, code: input.value)
            _ = try checked(id, run: run)
            record.stage = .requesting
            try saveVerifiedPhone(record, id: id, run: run)
        }
    }

    private func saveVerifiedPhone(_ record: SteamGuardSetupRecord, id: UUID, run: UUID) throws {
        try save(id, run: run) { account in
            account.steamGuardSetup = record
            guard let phone = record.phoneNumber, !phone.isEmpty else { return }
            if let index = account.fields.firstIndex(where: { $0.label.caseInsensitiveCompare("Phone number") == .orderedSame }) {
                account.fields[index].value = phone
            } else { account.fields.append(Field(label: "Phone number", value: phone, kind: .text)) }
        }
    }
}
