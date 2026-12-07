import Foundation
import VaultCore

struct BackpackUtilityState {
    var snapshot: BackpackSnapshot?
    var checkedAt: Date?
    var busy = false
    var usingItem = false
    /// Expanders requested in the current use, and how many Steam confirmed.
    var useTotal = 0
    var usedCount = 0
    var usedSlots: Int?
    var phase = ""
    var message: String?
    var succeeded = false
}

@MainActor
final class BackpackUtilityService {
    private weak var model: VaultModel?
    private struct Job {
        let id: UUID
        let worker: BackpackWorker
        var guardTask: Task<Void, Never>?
    }
    private var jobs: [UUID: Job] = [:]
    private var retiring: [BackpackWorker] = []
    var hasActiveConnections: Bool {
        retiring.removeAll { !$0.isRunning }
        return !jobs.isEmpty || !retiring.isEmpty
    }
    init(model: VaultModel) { self.model = model }

    func requirements(for account: Account) -> BackpackRequirements {
        let resources = Bundle.main.resourceURL
        let helperAvailable = resources.map { root in
            FileManager.default.isExecutableFile(atPath: "/usr/bin/sandbox-exec")
                && FileManager.default.isExecutableFile(atPath: root.appendingPathComponent("TF2Runtime/node").path)
                && ["worker.cjs", "engine.cjs", "identity.cjs", "node_modules/steam-user/package.json", "node_modules/@tf2autobot/tf2/package.json"].allSatisfy {
                    FileManager.default.fileExists(atPath: root.appendingPathComponent("TF2Utility/" + $0).path)
                }
        } ?? false
        return BackpackRequirements(account: account, helperAvailable: helperAvailable)
    }

    func inspect(accountID: UUID) { start(accountID: accountID) }

    /// Uses the listed owned expanders one at a time in a single Steam session.
    func useExpanders(accountID: UUID, assetIDs: [String], expectedSlots: Int) {
        guard let state = model?.backpacks[accountID], !state.busy, let snapshot = state.snapshot,
              !assetIDs.isEmpty, Set(assetIDs).count == assetIDs.count, assetIDs.count <= snapshot.usableExpanders,
              assetIDs.allSatisfy(snapshot.expanders.contains), snapshot.slots == expectedSlots else { return }
        start(accountID: accountID, assetIDs: assetIDs, expectedSlots: expectedSlots)
    }

    func cancel(accountID: UUID, clear: Bool = false) {
        if let job = jobs.removeValue(forKey: accountID) {
            job.guardTask?.cancel(); job.worker.cancel(); retiring.append(job.worker)
        }
        guard let model else { return }
        if clear { model.backpacks[accountID] = nil; return }
        var state = model.backpacks[accountID] ?? BackpackUtilityState()
        if state.busy {
            state.busy = false
            state.message = state.usingItem ? Self.useMessage("USE_UNCERTAIN", state: state) : "Check cancelled."
            if state.usingItem { state.snapshot = nil }
            state.usingItem = false
            model.backpacks[accountID] = state
        }
    }

    func lock() {
        for id in Array(jobs.keys) { cancel(accountID: id, clear: true) }
        model?.backpacks = [:]
    }

    private func start(accountID: UUID, assetIDs: [String] = [], expectedSlots: Int? = nil) {
        guard let model, model.unlocked, jobs[accountID] == nil,
              let account = model.accounts.first(where: { $0.id == accountID }), !account.archived else { return }
        var state = model.backpacks[accountID] ?? BackpackUtilityState()
        state.message = nil; state.succeeded = false
        do { try model.requireExternalConnection(for: accountID) }
        catch { state.message = error.localizedDescription; model.backpacks[accountID] = state; return }
        let requirements = requirements(for: account)
        guard requirements.ready else {
            state.message = requirements.issueSummary
            model.backpacks[accountID] = state
            return
        }
        guard let steamID = account.steamID, let resources = Bundle.main.resourceURL else { return }
        state.busy = true; state.usingItem = !assetIDs.isEmpty; state.phase = "Signing in to Steam…"
        state.useTotal = assetIDs.count; state.usedCount = 0; state.usedSlots = nil
        model.backpacks[accountID] = state
        let jobID = UUID()
        do {
            let worker = try BackpackWorker(runtime: resources.appendingPathComponent("TF2Runtime/node"),
                                             script: resources.appendingPathComponent("TF2Utility/worker.cjs"),
                                             proxyEndpoint: try model.proxySettings.route(for: accountID),
                                             timeout: BackpackWorker.timeout(using: assetIDs.count),
                                             receive: { [weak self] data in self?.receive(data, accountID: accountID, jobID: jobID) },
                                             stopped: { [weak self] in self?.failed("CONNECTION_LOST", accountID: accountID, jobID: jobID) })
            jobs[accountID] = Job(id: jobID, worker: worker)
            var command: [String: Any] = ["operation": assetIDs.isEmpty ? "inspect" : "use", "login": account.login,
                                          "password": account.password, "steamID": steamID]
            if let code = model.code(for: account) { command["code"] = code }
            if !assetIDs.isEmpty, let expectedSlots {
                command["assetIDs"] = assetIDs; command["expectedSlots"] = expectedSlots; command["confirm"] = true
            }
            try worker.send(command)
        } catch {
            if jobs[accountID] != nil { failed("CONNECTION_FAILED", accountID: accountID, jobID: jobID) }
            else {
                state.busy = false; state.usingItem = false; state.message = "Could not start the TF2 connection helper."
                model.backpacks[accountID] = state
            }
        }
    }

    private func receive(_ data: Data, accountID: UUID, jobID: UUID) {
        guard let model, model.unlocked, jobs[accountID]?.id == jobID,
              let event = try? JSONDecoder().decode(BackpackWorkerEvent.self, from: data),
              let account = model.accounts.first(where: { $0.id == accountID }) else { return }
        switch event.event {
        case "progress":
            switch event.phase {
            case "using":
                let total = model.backpacks[accountID]?.useTotal ?? 1
                model.backpacks[accountID]?.phase = total > 1 ? "Using expander \((event.index ?? 0) + 1) of \(total)…" : "Using one expander…"
            case "used":
                // Kept so a helper that stops mid-batch can still say how many were used.
                if let used = event.used, let state = model.backpacks[accountID], used > state.usedCount, used <= state.useTotal {
                    model.backpacks[accountID]?.usedCount = used
                    model.backpacks[accountID]?.usedSlots = event.slots
                }
            case "backpack": model.backpacks[accountID]?.phase = "Checking the TF2 backpack…"
            case "gc_connected": model.backpacks[accountID]?.phase = "Connected to TF2; waiting for backpack data…"
            case "backpack_loaded": model.backpacks[accountID]?.phase = "Backpack received; waiting for account details…"
            case "account_loaded": model.backpacks[accountID]?.phase = "Account details received; waiting for backpack…"
            default: model.backpacks[accountID]?.phase = "Signing in to Steam…"
            }
        case "guard":
            let wait = event.waitForNext == true
            model.backpacks[accountID]?.phase = wait ? "Waiting for a fresh Steam Guard code…" : "Verifying Steam Guard…"
            jobs[accountID]?.guardTask?.cancel()
            jobs[accountID]?.guardTask = Task { [weak self] in
                if wait { try? await Task.sleep(for: .seconds(31)) }
                guard !Task.isCancelled, let self, let model = self.model, model.unlocked,
                      self.jobs[accountID]?.id == jobID,
                      let current = model.accounts.first(where: { $0.id == accountID }), let code = model.code(for: current) else { return }
                do { try self.jobs[accountID]?.worker.send(["operation": "guard", "code": code]) }
                catch { self.failed("CONNECTION_LOST", accountID: accountID, jobID: jobID) }
            }
        case "result":
            guard let snapshot = try? JSONDecoder().decode(BackpackSnapshot.self, from: data),
                  snapshot.steamID == account.steamID, snapshot.slots >= 50, snapshot.occupied >= 0,
                  snapshot.expanders.count <= snapshot.occupied else {
                failed("ACCOUNT_MISMATCH", accountID: accountID, jobID: jobID); return
            }
            var state = model.backpacks[accountID] ?? BackpackUtilityState()
            state.succeeded = state.usingItem
            let used = event.used ?? state.useTotal
            state.message = !state.usingItem ? nil : used > 1 ? "\(used) expanders used. Backpack now has \(snapshot.slots) slots."
                : "One expander used. Backpack now has \(snapshot.slots) slots."
            state.busy = false; state.usingItem = false; state.snapshot = snapshot; state.checkedAt = Date()
            model.backpacks[accountID] = state
            finish(accountID)
        case "error":
            if let used = event.used, let state = model.backpacks[accountID], used >= state.usedCount, used <= state.useTotal {
                model.backpacks[accountID]?.usedCount = used
                model.backpacks[accountID]?.usedSlots = event.slots ?? state.usedSlots
            }
            failed(event.code ?? "CONNECTION_FAILED", accountID: accountID, jobID: jobID)
        default: break
        }
    }

    private func finish(_ accountID: UUID) {
        let job = jobs.removeValue(forKey: accountID)
        job?.guardTask?.cancel(); job?.worker.cancel()
        if let job { retiring.append(job.worker) }
    }

    private func failed(_ code: String, accountID: UUID, jobID: UUID) {
        guard jobs[accountID]?.id == jobID, let model else { return }
        var state = model.backpacks[accountID] ?? BackpackUtilityState()
        let uncertain = state.usingItem && ["CONNECTION_LOST", "CONNECTION_FAILED", "TIMEOUT", "USE_UNCERTAIN"].contains(code)
        state.message = state.usingItem ? Self.useMessage(uncertain ? "USE_UNCERTAIN" : code, state: state) : Self.message(code)
        state.busy = false; state.usingItem = false; state.succeeded = false
        state.snapshot = nil
        model.backpacks[accountID] = state
        finish(accountID)
    }

    /// A failed use says how far a batch got before it stopped.
    static func useMessage(_ code: String, state: BackpackUtilityState) -> String {
        let total = state.useTotal, used = min(state.usedCount, total)
        guard total > 1 else { return message(code) }
        let capacity = state.usedSlots.map { " Backpack now has \($0) slots." } ?? ""
        guard used < total else { return "All \(total) expanders used.\(capacity) Check the backpack again to refresh its details." }
        let reason = code == "USE_UNCERTAIN"
            ? "Steam has not confirmed expander \(used + 1) of \(total). It may have been used. Check the backpack again before retrying."
            : message(code)
        guard used > 0 else { return reason }
        return "Stopped after \(used) of \(total) expanders.\(capacity) \(reason)"
    }

    static func message(_ code: String) -> String {
        switch code {
        case "BAD_PASSWORD": return "Steam rejected the password. Update it in Account information."
        case "EMAIL_GUARD": return "Steam is asking for an email verification code. Verify this account in Steam first, then try again."
        case "GUARD_REJECTED": return "Steam rejected the Guard code. Check this account’s maFile and try again later."
        case "RATE_LIMITED": return "Steam is limiting sign-in attempts. Wait a few minutes before checking again."
        case "GAME_RUNNING", "SIGNED_IN_ELSEWHERE": return "This account is active in another Steam or bot session. Stop its game or bot before checking the backpack."
        case "ACCOUNT_MISMATCH": return "Steam’s account does not match the saved SteamID64. Check Account information."
        case "ITEM_UNAVAILABLE": return "That expander is no longer available. Check the backpack again."
        case "MAX_CAPACITY": return "This backpack is already at the 4,000-slot limit."
        case "BACKPACK_CHANGED": return "The backpack capacity changed. Check it again before using an expander."
        case "USE_UNCERTAIN": return "Steam has not confirmed the result. The expander may have been used. Check the backpack again before retrying."
        case "GC_TIMEOUT": return "Steam signed in, but TF2 did not establish a session in time. Try again later."
        case "BACKPACK_TIMEOUT": return "TF2 connected, but did not send the backpack in time. Try again later."
        case "ACCOUNT_TIMEOUT": return "TF2 sent the backpack, but did not send account details in time. Try again later."
        case "TIMEOUT": return "Steam took too long to respond. Check again in a moment."
        case "BACKPACK_UNAVAILABLE", "GC_DISCONNECTED": return "TF2 could not provide the backpack. Try again when its item servers are available."
        default: return "Could not connect to Steam. Check your connection and try again."
        }
    }
}
