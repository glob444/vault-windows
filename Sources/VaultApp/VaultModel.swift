import Foundation
import AppKit
import SwiftUI // for Transaction. Note SwiftUI.Group shadows VaultCore.Group here: write VaultCore.Group.
import CryptoKit
import LocalAuthentication
import VaultCore

/// Window and control sizes. One place to tune density.
enum Metrics {
    /// Expanded mode only: All accounts, Favorites, Groups.
    static let sidebarWidth: CGFloat = 190
    static let listWidth: CGFloat = 300
    static let detailsWidth: CGFloat = 500
    static let contentHeight: CGFloat = 560
    static let rowHeight: CGFloat = 56
    static let avatar: CGFloat = 36
    static let ring: CGFloat = 22
    static let popoverSize = CGSize(width: 320, height: 460)
}

struct ImportSummary {
    var imported = 0, updated = 0, skipped = 0, failed: [String] = []
    var text: String {
        var parts: [String] = []
        if imported > 0 || (updated == 0 && skipped == 0) { parts.append("Imported \(imported)") }
        if updated > 0 { parts.append("updated \(updated)") }
        if skipped > 0 { parts.append("skipped \(skipped) already present") }
        if !failed.isEmpty { parts.append("failed: " + failed.prefix(5).joined(separator: ", ") + (failed.count > 5 ? "…" : "")) }
        return parts.joined(separator: ", ")
    }
}

struct VaultRecoveryKeys {
    var load: () throws -> (SymmetricKey, KeyProtection)?
    var create: () throws -> (SymmetricKey, KeyProtection)
    var delete: () throws -> Void
    static var production: Self {
        Self(load: { try KeychainKey.load() }, create: { try KeychainKey.create() }, delete: { try KeychainKey.delete() })
    }
}

@MainActor
final class VaultModel: ObservableObject {
    @Published var preferences = VaultPreferences.load() {
        didSet {
            preferences.save()
            // Folding a sidebar section saves often; it must not reapply appearance or Dock state.
            var others = preferences; others.collapsedSections = oldValue.collapsedSections
            guard others != oldValue else { return }
            applyAppearance()
            updateDockVisibility()
            security.preferencesChanged()
        }
    }
    let steamNetwork = SteamNetwork()
    lazy var security = VaultSecurity(model: self)
    private var desktopWindows: Set<String> = []
    private var lockGeneration = UUID()
    private var didWarnAboutDuplicateLogins = false
    @Published private(set) var unlocked = false
    @Published private(set) var document: VaultDocument? { didSet { tradeHoldStarts = TradeHold.starts(in: document?.accounts ?? []) } }
    /// Parsed once per document change, not per row render.
    private(set) var tradeHoldStarts: [UUID: Date] = [:]
    @Published private(set) var history: HistoryDocument?
    @Published private(set) var historyByteCount = 0
    private var pendingHistory: [UUID: (before: Account, task: Task<Void, Never>)] = [:]
    private var lifecycleObservers: [NSObjectProtocol] = []
    private let authenticateOwner: @MainActor (String) async throws -> Bool
    private let recoveryKeys: VaultRecoveryKeys?
    private let recoveryPreflight: () throws -> Void
    @Published var showingRecovery = false
    @Published var showingGroups = false
    var recoveryArchiveURL: URL?
    @Published private(set) var recoveryBusy = false
    var recoveryAvailable: Bool { recoveryKeys != nil }
    enum HistoryAction: Hashable { case delete(UUID), deleteForever(UUID), clearHistory }
    private var historyAuthorizations: [HistoryAction: Date] = [:]
    @Published private(set) var keyProtection: KeyProtection?
    let guardClock = SteamGuardClock()
    var now: Int64 { guardClock.now }
    @Published private(set) var copiedID: UUID?
    @Published var timeSynced = false
    @Published var errorMessage: String?
    @Published var statusMessage: String?
    @Published var confirmations: [UUID: [Confirmation]] = [:]
    @Published var confirmationErrors: [UUID: String] = [:]
    @Published var loadingConfirmations: Set<UUID> = []
    @Published var signingIn: Set<UUID> = []
    private var lastActionTime: Int64 = 0
    @Published var browserRunning: Set<UUID> = []
    @Published var browserCaptureNotices: [UUID: BrowserCaptureNotice] = [:]
    var browserCaptureReceipts: [UUID: [BrowserCaptureReceipt]] = [:]
    var browserReceiptDidCapture: ((BrowserCaptureReceipt, Account) -> Void)?
    lazy var browser = AccountBrowserService(model: self)
    lazy var proxyLocations = ProxyLocationService(file: store.directory.appendingPathComponent("Browser/Proxy Locations.json"))
    @Published var guardSetupPresentation: SteamGuardSetupPresentation?
    lazy var guardSetup = SteamGuardSetupService(model: self)
    @Published var backpacks: [UUID: BackpackUtilityState] = [:]
    lazy var backpackUtility = BackpackUtilityService(model: self)
    lazy var cargo = CargoGrantService(model: self)
    @Published var cargoSelection: Set<UUID> = []
    @Published var selectedID: UUID? {
        didSet { if oldValue != selectedID, let oldValue { flushHistory(for: oldValue) } }
    }
    /// The main window opens expanded (list + details); the footer button collapses it.
    @Published var showDetails = true
    @Published var searchText = ""
    /// nil = all groups; a group id filters to it; `archivedFilter` shows archived accounts instead.
    @Published var filterGroupID: UUID?
    @Published var archivedFilter = false
    @Published var deletedFilter = false
    /// Shows starred accounts only (across groups).
    @Published var favoritesFilter = false
    /// Shows only accounts with no group (or whose group is gone).
    @Published var ungroupedFilter = false
    /// Shows the customer ledger in the list and details columns instead of accounts.
    @Published var customersFilter = false
    // Customer ledger state; the logic lives in CustomerLedgerModel.swift.
    /// nil while locked, and when customers.bin exists but could not be read (then nothing saves over it).
    @Published var customerLedger: CustomerLedger?
    @Published var customerLedgerError: String?
    @Published var selectedCustomerID: UUID?
    @Published var customerSearchText = ""

    let store: VaultStore
    let accountsDirectory: URL
    private(set) var key: SymmetricKey?
    private var timer: Timer?
    #if DEBUG
    private var passwordlessTestMode = false
    private var disposableTestMode = false
    #endif
    var usesDisposableStorage: Bool {
        #if DEBUG
        return disposableTestMode
        #else
        return false
        #endif
    }
    // Per-account drop folders (see AccountFolders.swift).
    var folderWatcher: FolderWatcher?
    var folderScanTask: Task<Void, Never>?
    var failedFolderFiles: Set<String> = []
    /// Every document mutation refreshes open editors, including menu imports and sessions.
    @Published private(set) var accountsChangedTick = 0

    init() {
        store = .defaultLocation()
        accountsDirectory = Self.accountsRoot
        authenticateOwner = VaultSecurity.authenticate
        recoveryKeys = .production
        let profiles = store.directory.appendingPathComponent("Browser/Profiles").path + "/"
        recoveryPreflight = {
            if try AccountBrowser.processes().contains(where: { process in
                process.arguments.contains { $0.hasPrefix("--user-data-dir=" + profiles) }
            }) { throw VaultRecoveryError.busy }
        }
        _ = security
        applyAppearance()
        updateDockVisibility()
        startClock()
        observeHistoryLifecycle()
        enableBrowserReceiptOverlay()
    }

    private func startClock() {
        timer = Timer.scheduledTimer(withTimeInterval: 1, repeats: true) { [weak self] _ in
            Task { @MainActor in
                guard let self else { return }
                self.security.tick()
                self.guardClock.update(await SteamTime.shared.now())
            }
        }
        if let timer { RunLoop.main.add(timer, forMode: .common) }
    }

    #if DEBUG
    func startTestSession(disposable: Bool = false) {
        precondition(Bundle.main.bundleIdentifier == "local.vault.testing")
        passwordlessTestMode = true
        disposableTestMode = disposable
        enableBrowserReceiptOverlay()
        applyAppearance()
        updateDockVisibility()
        startClock()
        if unlocked {
            cargo.reconcile()
            startFolderWatcher()
            syncSteamClock()
        }
    }
    #endif

    /// An isolated store without UI services, Keychain access, or background work.
    init(store: VaultStore, key: SymmetricKey?, document: VaultDocument?, accountsDirectory: URL,
         history: HistoryDocument = HistoryDocument(), preferences: VaultPreferences = VaultPreferences(),
         authenticate: @escaping @MainActor (String) async throws -> Bool = { _ in false },
         recoveryKeys: VaultRecoveryKeys? = nil, recoveryPreflight: @escaping () throws -> Void = {}) {
        self.store = store
        self.key = key
        self.document = document
        self.tradeHoldStarts = TradeHold.starts(in: document?.accounts ?? [])
        self.accountsDirectory = accountsDirectory
        self.unlocked = key != nil && document != nil
        self.history = key != nil && document != nil ? history : nil
        self.preferences = preferences
        self.authenticateOwner = authenticate
        self.recoveryKeys = recoveryKeys
        self.recoveryPreflight = recoveryPreflight
        try? steamNetwork.configure(document?.proxySettings ?? ProxySettings())
        observeHistoryLifecycle()
        refreshHistorySize()
        if unlocked { loadCustomerLedger() }
    }

    // MARK: Lock state

    func unlock() {
        #if DEBUG
        if passwordlessTestMode {
            guard !unlocked, !showingRecovery, !recoveryBusy, let recoveryKeys else { return }
            do {
                try applyOpenedStore(VaultStorage(store: store).open(loadKey: recoveryKeys.load, createKey: recoveryKeys.create))
            } catch { errorMessage = error.localizedDescription }
            return
        }
        #endif
        guard !unlocked, !showingRecovery, !recoveryBusy else { return }
        let generation = lockGeneration
        let context = LAContext()
        context.localizedCancelTitle = "Cancel"
        context.touchIDAuthenticationAllowableReuseDuration = 10
        // Touch ID when enrolled, otherwise the account password.
        context.evaluatePolicy(.deviceOwnerAuthentication, localizedReason: "unlock Vault") { [weak self] ok, err in
            Task { @MainActor in
                guard let self, self.lockGeneration == generation else { return }
                guard ok else {
                    if let e = err as? LAError, e.code == .userCancel { return }
                    self.errorMessage = err?.localizedDescription ?? "Could not unlock"
                    return
                }
                self.openStore(context: context)
            }
        }
    }

    private func openStore(context: LAContext) {
        do {
            let opened = try VaultStorage(store: store).open(
                loadKey: { try KeychainKey.load(context: context) },
                createKey: { try KeychainKey.create(context: context) })
            try applyOpenedStore(opened)
        } catch {
            errorMessage = error.localizedDescription
            unlocked = false
            self.key = nil
            keyProtection = nil
            document = nil
            history = nil
            historyByteCount = 0
        }
    }

    private func applyOpenedStore(_ opened: VaultStorage.Opened) throws {
        try steamNetwork.configure(opened.document.proxySettings ?? ProxySettings())
        self.key = opened.key
        keyProtection = opened.protection
        document = opened.document
        history = opened.history
        refreshHistorySize()
        unlocked = true
        lockGeneration = UUID()
        security.unlocked()
        errorMessage = nil
        cargo.reconcile()
        proxyLocations.refresh(opened.document.proxySettings ?? ProxySettings())
        warnAboutDuplicateLogins()
        purgeExpiredDeleted()
        loadCustomerLedger()
        if selectedID == nil { selectedID = filteredAccounts.first?.id }
        startFolderWatcher()
        syncSteamClock()
    }

    func beginRecovery(archiveURL: URL? = nil) {
        guard recoveryAvailable, !recoveryBusy else { return }
        if unlocked, !flushAllHistory() { return }
        recoveryArchiveURL = archiveURL
        showingRecovery = true
        lock()
    }

    /// Authentication happens after the user reviews a fully decoded archive
    /// (or the reset warning). A sleep/lock during authentication invalidates it.
    func performRecovery(archive: ArchiveRestore?, confirmation: String) async throws -> VaultRecovery.Result {
        guard let recoveryKeys, !unlocked, !recoveryBusy else { throw VaultRecoveryError.authenticationRequired }
        guard confirmation == (archive == nil ? "RESET" : "RESTORE") else { throw VaultRecoveryError.confirmationRequired }
        recoveryBusy = true
        defer { recoveryBusy = false }
        let generation = lockGeneration
        let reason = archive == nil ? "reset Vault and erase its old encryption key" : "restore Vault from an encrypted archive"
        guard try await authenticateOwner(reason), generation == lockGeneration, !unlocked else {
            throw VaultRecoveryError.authenticationRequired
        }
        try recoveryPreflight()
        guard !backpackUtility.hasActiveConnections else { throw VaultRecoveryError.busy }
        let recovery = VaultRecovery(store: store, accountsDirectory: accountsDirectory)
        let result: VaultRecovery.Result
        if let archive {
            result = try recovery.restore(archive, loadKey: recoveryKeys.load, createKey: recoveryKeys.create)
        } else {
            result = try recovery.reset(loadKey: recoveryKeys.load, createKey: recoveryKeys.create, deleteKey: recoveryKeys.delete)
        }
        selectedID = nil; filterGroupID = nil; archivedFilter = false; deletedFilter = false; favoritesFilter = false; ungroupedFilter = false; searchText = ""
        customersFilter = false
        failedFolderFiles.removeAll(); pendingSDAStore = nil
        didWarnAboutDuplicateLogins = false
        errorMessage = nil
        statusMessage = archive.map { "Restored \($0.document.accounts.count) accounts. Unlock Vault to continue." }
            ?? "New empty vault created. Unlock Vault to continue."
        return result
    }

    func lock() {
        cargo.lock(); cargoSelection = []
        guardSetup.lock()
        #if DEBUG
        if passwordlessTestMode && !showingRecovery {
            flushAllHistory()
            browser.lock()
            proxyLocations.lock()
            security.locked()
            statusMessage = disposableTestMode
                ? "Test browser access revoked. This disposable test vault stays passwordless."
                : "Test browser access revoked. Your test accounts remain saved."
            return
        }
        #endif
        flushAllHistory()
        for pending in pendingHistory.values { pending.task.cancel() }
        pendingHistory.removeAll()
        historyAuthorizations.removeAll()
        lockGeneration = UUID()
        steamNetwork.lock()
        security.locked()
        signingIn = []
        loadingConfirmations = []
        browser.lock()
        proxyLocations.lock()
        backpackUtility.lock()
        stopFolderWatcher()
        unlocked = false
        key = nil
        document = nil
        history = nil
        historyByteCount = 0
        clearCustomerLedger()
        copiedID = nil
        confirmations = [:]
        confirmationErrors = [:]
    }

    // MARK: Steam sessions

    var signedInAccounts: [Account] { accounts.filter { $0.webSession != nil && !$0.archived } }
    func pendingCount(for account: Account) -> Int { confirmations[account.id]?.count ?? 0 }
    var totalPending: Int { signedInAccounts.reduce(0) { $0 + pendingCount(for: $1) } }

    /// One-click sign-in: login, password and a fresh Guard code all come from the vault.
    func signIn(_ account: Account) {
        guard unlocked, !isArchived(account.id), !signingIn.contains(account.id) else { return }
        guard !account.password.isEmpty else { confirmationErrors[account.id] = "Add the account password first."; return }
        guard let secret = account.guardSecrets?.sharedSecret else { confirmationErrors[account.id] = "No Steam Guard secret on this account."; return }
        signingIn.insert(account.id)
        confirmationErrors[account.id] = nil
        let connection = steamNetwork.connection(for: account.id)
        let login = account.login, password = account.password, id = account.id
        let generation = lockGeneration
        Task {
            do {
                let tokens = try await SteamAuth(connection: connection).signIn(accountName: login, password: password) {
                    SteamGuard.code(sharedSecretBase64: secret, time: await SteamTime.shared.now())
                }
                guard unlocked, generation == lockGeneration else { return }
                setSession(WebSession(steamID: tokens.steamID, accessToken: tokens.accessToken, refreshToken: tokens.refreshToken), for: id)
                statusMessage = "Signed in \(login)"
                signingIn.remove(id)
            } catch {
                guard unlocked, generation == lockGeneration else { return }
                signingIn.remove(id)
                confirmationErrors[id] = error.localizedDescription
            }
        }
    }

    func signOut(_ account: Account) {
        setSession(nil, for: account.id)
        confirmations[account.id] = nil
        confirmationErrors[account.id] = nil
    }

    private func client(for account: Account) async throws -> SteamConfirmations {
        let generation = lockGeneration
        guard unlocked else { throw SteamWebError.notSignedIn }
        let connection = steamNetwork.connection(for: account.id)
        guard var session = account.webSession else { throw SteamWebError.notSignedIn }
        guard let secret = account.guardSecrets?.identitySecretData else { throw SteamWebError.steam("No identity secret on this account.") }
        if session.refreshTokenExpired { setSession(nil, for: account.id); throw SteamWebError.sessionExpired }
        if session.accessTokenStale {
            do {
                session.accessToken = try await SteamAuth.refreshAccessToken(refreshToken: session.refreshToken, steamID: session.steamID, connection: connection)
                guard unlocked, generation == lockGeneration else { throw CancellationError() }
                session.accessTokenSetAt = Date()
                setSession(session, for: account.id)
            } catch SteamWebError.sessionExpired {
                guard unlocked, generation == lockGeneration else { throw CancellationError() }
                setSession(nil, for: account.id); throw SteamWebError.sessionExpired
            }
        }
        let deviceID = account.guardSecrets?.deviceID ?? SteamGuard.deviceID(steamID: session.steamID)
        return SteamConfirmations(session: session, identitySecret: secret, deviceID: deviceID, connection: connection)
    }

    /// Fetches the pending list for one account. Vault never does this on its own:
    /// it runs only when the Confirmations window opens, when Refresh is pressed
    /// there, and after an accept/deny. So the accounts are only seen hitting
    /// Steam through their selected routes while you are actually looking.
    func refreshConfirmations(for account: Account) async {
        guard account.webSession != nil, !isArchived(account.id), !loadingConfirmations.contains(account.id) else { return }
        let generation = lockGeneration
        loadingConfirmations.insert(account.id)
        defer { if generation == lockGeneration { loadingConfirmations.remove(account.id) } }
        do {
            let c = try await client(for: account)
            let list = try await c.fetch(time: await SteamTime.shared.now())
            guard unlocked, generation == lockGeneration else { return }
            confirmations[account.id] = list
            confirmationErrors[account.id] = nil
        } catch {
            guard unlocked, generation == lockGeneration else { return }
            confirmationErrors[account.id] = error.localizedDescription
            if case SteamWebError.sessionExpired = error {
                setSession(nil, for: account.id)
                confirmations[account.id] = nil
            }
        }
    }

    func confirmationDetails(_ confirmation: Confirmation, accountID: UUID) async throws -> ConfirmationDetails {
        let generation = lockGeneration
        guard unlocked, let account = accounts.first(where: { $0.id == accountID }), !account.archived,
              confirmations[accountID]?.contains(where: { $0.id == confirmation.id && $0.nonce == confirmation.nonce }) == true else {
            throw SteamWebError.steam("This confirmation is no longer available. Refresh the list.")
        }
        let client = try await client(for: account)
        let time = await SteamTime.shared.now()
        try Task.checkCancellation()
        guard unlocked, generation == lockGeneration, accounts.first(where: { $0.id == accountID })?.webSession?.steamID == client.session.steamID else {
            throw SteamWebError.notSignedIn
        }
        let details = try await client.details(for: confirmation, time: time)
        try Task.checkCancellation()
        guard unlocked, generation == lockGeneration, let current = accounts.first(where: { $0.id == accountID }),
              current.webSession?.steamID == client.session.steamID,
              current.guardSecrets == account.guardSecrets, current.login == account.login, current.steamID == account.steamID,
              confirmations[accountID]?.contains(where: { $0.id == confirmation.id && $0.nonce == confirmation.nonce }) == true else {
            throw SteamWebError.notSignedIn
        }
        return details
    }

    func respond(_ confs: [Confirmation], for account: Account, accept: Bool) async {
        guard unlocked, !confs.isEmpty, !isArchived(account.id) else { return }
        let generation = lockGeneration
        do {
            let c = try await client(for: account)
            var t = await SteamTime.shared.now()
            if t <= lastActionTime { t = lastActionTime + 1 }   // Steam rejects a reused action timestamp
            lastActionTime = t
            guard unlocked, generation == lockGeneration else { return }
            try await c.respond(confs, accept: accept, time: t)
            guard unlocked, generation == lockGeneration else { return }
            let ids = Set(confs.map(\.id))
            confirmations[account.id]?.removeAll { ids.contains($0.id) }
            statusMessage = "\(accept ? "Accepted" : "Denied") \(confs.count) for \(account.displayName)"
            confirmationErrors[account.id] = nil
        } catch {
            guard unlocked, generation == lockGeneration else { return }
            confirmationErrors[account.id] = error.localizedDescription
            if case SteamWebError.sessionExpired = error {
                setSession(nil, for: account.id)
                confirmations[account.id] = nil
                return
            }
        }
        guard unlocked, generation == lockGeneration else { return }
        await refreshConfirmations(for: account)
    }

    /// For extensions in other files (the document setter is private).
    func replaceDocument(_ doc: VaultDocument) {
        guard document != doc else { return }
        for old in accounts {
            let current = doc.accounts.first(where: { $0.id == old.id })
            guardSetup.accountChanged(old, to: current)
            cargo.accountChanged(old, to: current)
            if current == nil || current?.login != old.login || current?.steamID != old.steamID ||
                current?.password != old.password || current?.guardSecrets != old.guardSecrets ||
                current?.archived != old.archived || current?.steamDetailsOptions != old.steamDetailsOptions ||
                current?.steamRegistration?.pending != old.steamRegistration?.pending {
                browser.revoke(accountID: old.id)
            }
        }
        document = doc
        accountsChangedTick += 1
    }

    @discardableResult
    func persist(_ proposed: VaultDocument) -> Bool {
        guard let key, document != nil else { return false }
        var proposed = proposed
        // Account edits/imports/restores cannot replace routing. Only the atomic
        // saveProxySettings path is allowed to change the encrypted policy.
        proposed.proxySettings = document?.proxySettings
        // The one exception: an account without a proxy port of its own is given
        // one. No port already given moves, so no existing route changes. When
        // the range is full the account stays without one and is blocked.
        try? proposed.proxySettings?.assignPorts(to: proposed.accounts.map(\.id))
        proposed.cargoPairing = document?.cargoPairing
        guard proposed != document else { return true }
        do {
            try store.save(proposed, key: key)
            if let settings = proposed.proxySettings, settings != document?.proxySettings { steamNetwork.adoptNewAccountPorts(settings) }
            replaceDocument(proposed)
            return true
        } catch {
            errorMessage = error.localizedDescription
            return false
        }
    }

    // MARK: Accounts

    var groups: [VaultCore.Group] { document?.groups ?? [] }
    var accounts: [Account] { document?.accounts ?? [] }

    /// Accounts in the current list and search, in sidebar order. Collapsed sections still count.
    var filteredAccounts: [Account] {
        archivedFilter ? matchingAccounts : accountSections.flatMap(\.accounts)
    }

    private var matchingAccounts: [Account] {
        var list = accounts.filter { $0.archived == archivedFilter }
        if !archivedFilter, let g = filterGroupID { list = list.filter { $0.groupID == g } }
        if !archivedFilter, favoritesFilter { list = list.filter(\.isFavorite) }
        if !archivedFilter, ungroupedFilter { list = list.filter { !isKnownGroup($0.groupID) } }
        if isSearching {
            let q = searchText.trimmingCharacters(in: .whitespaces).lowercased()
            list = list.filter { $0.displayName.lowercased().contains(q) || $0.login.lowercased().contains(q) }
        }
        return preferences.accountSort.sorted(list)
    }

    var isSearching: Bool { !searchText.trimmingCharacters(in: .whitespaces).isEmpty }

    /// One sidebar section per group that has accounts to show, in group order.
    /// Accounts without a group (or whose group is gone) come last.
    struct AccountSection: Identifiable {
        static let ungroupedID = "ungrouped"
        let id: String
        let group: VaultCore.Group?
        let accounts: [Account]
        var title: String { group?.name ?? "Ungrouped" }
    }

    var accountSections: [AccountSection] {
        guard !archivedFilter else { return [] }
        let list = matchingAccounts
        var sections = groups.compactMap { group -> AccountSection? in
            let members = list.filter { $0.groupID == group.id }
            return members.isEmpty ? nil : AccountSection(id: group.id.uuidString, group: group, accounts: members)
        }
        let loose = list.filter { !isKnownGroup($0.groupID) }
        if !loose.isEmpty { sections.append(AccountSection(id: AccountSection.ungroupedID, group: nil, accounts: loose)) }
        return sections
    }

    private func isKnownGroup(_ id: UUID?) -> Bool {
        guard let id else { return false }
        return groups.contains { $0.id == id }
    }

    /// Live accounts with no group, or whose group no longer exists.
    var ungroupedCount: Int { accounts.filter { !$0.archived && !isKnownGroup($0.groupID) }.count }

    /// Headers only help once some account sits in a group.
    var showsSectionHeaders: Bool { accountSections.contains { $0.group != nil } }

    /// A search shows every match, so folding is set aside until it is cleared.
    func isCollapsed(_ section: AccountSection) -> Bool {
        !isSearching && preferences.collapsedSections.contains(section.id)
    }

    var allSectionsCollapsed: Bool {
        let sections = accountSections
        return !sections.isEmpty && sections.allSatisfy { preferences.collapsedSections.contains($0.id) }
    }

    private var sectionIDs: Set<String> { Set(groups.map(\.id.uuidString) + [AccountSection.ungroupedID]) }

    func toggleSection(_ id: String) {
        guard !isSearching else { return }
        // Pruning against every group keeps the state of groups that are empty right now.
        var collapsed = preferences.collapsedSections.intersection(sectionIDs)
        if collapsed.remove(id) == nil { collapsed.insert(id) }
        preferences.collapsedSections = collapsed
    }

    func setAllSectionsCollapsed(_ collapsed: Bool) {
        guard !isSearching else { return }
        preferences.collapsedSections = collapsed ? sectionIDs : []
    }

    var selected: Account? { deletedFilter ? nil : accounts.first { $0.id == selectedID } }

    /// What the sidebar lists: one group (nil = all), starred accounts, archived accounts, deleted ones,
    /// or the customer ledger (which swaps both the list and the details column).
    enum ListFilter: Equatable { case group(UUID?), favorites, ungrouped, archived, deleted, customers }

    var listFilter: ListFilter {
        if customersFilter { return .customers }
        return deletedFilter ? .deleted : (archivedFilter ? .archived : (favoritesFilter ? .favorites : (ungroupedFilter ? .ungrouped : .group(filterGroupID))))
    }

    /// Switches the sidebar list. The selected account stays selected when the new list still shows it.
    func showList(_ filter: ListFilter) {
        flushAllHistory()
        deletedFilter = filter == .deleted
        archivedFilter = filter == .archived
        favoritesFilter = filter == .favorites
        ungroupedFilter = filter == .ungrouped
        customersFilter = filter == .customers
        if case .group(let id) = filter { filterGroupID = id } else { filterGroupID = nil }
        if customersFilter, selectedCustomerID == nil { selectedCustomerID = filteredCustomers.first?.id }
        keepSelectionListed()
    }

    func keepSelectionListed() {
        let listed = deletedFilter ? filteredDeletedEntries.map(\.accountID) : filteredAccounts.map(\.id)
        if let id = selectedID, listed.contains(id) { return }
        selectedID = listed.first
    }

    /// Live (not archived) accounts in a group; nil counts every live account.
    func accountCount(inGroup id: UUID?) -> Int {
        accounts.filter { !$0.archived && (id == nil || $0.groupID == id) }.count
    }

    var archivedCount: Int { accounts.filter(\.archived).count }

    /// Live (not archived) starred accounts.
    var favoritesCount: Int { accounts.filter { !$0.archived && $0.isFavorite }.count }

    /// Stars or unstars an account. Not an edit: no history entry and no "last edited" change.
    func toggleFavorite(_ id: UUID) {
        guard unlocked, var doc = document, let i = doc.accounts.firstIndex(where: { $0.id == id }) else { return }
        doc.accounts[i].favorite = doc.accounts[i].isFavorite ? nil : true
        guard persist(doc) else { return }
        if favoritesFilter { keepSelectionListed() }
    }

    /// Opens the existing Confirmations window for one account. Opening it is the only
    /// thing that checks Steam, and only for this account (see ConfirmationsView).
    func openConfirmations(_ id: UUID, using openWindow: OpenWindowAction) {
        selectedID = id
        openWindow(id: "confirmations", value: id)
        NSApp.activate(ignoringOtherApps: true)
    }

    func loginConflict(_ login: String, excluding id: UUID? = nil) -> Account? {
        let login = login.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !login.isEmpty else { return nil }
        return accounts.first {
            $0.id != id && $0.login.trimmingCharacters(in: .whitespacesAndNewlines).caseInsensitiveCompare(login) == .orderedSame
        }
    }

    func warnAboutDuplicateLogins() {
        guard !didWarnAboutDuplicateLogins else { return }
        let byLogin = Dictionary(grouping: accounts) { $0.login.trimmingCharacters(in: .whitespacesAndNewlines).lowercased() }
        let duplicates = byLogin.filter { !$0.key.isEmpty && $0.value.count > 1 }.sorted { $0.key < $1.key }
        guard !duplicates.isEmpty else { return }
        didWarnAboutDuplicateLogins = true
        errorMessage = "Duplicate logins found: " + duplicates.map { login, accounts in
            "\(login) (" + accounts.map(\.displayName).joined(separator: ", ") + ")"
        }.joined(separator: "; ") + ". Rename the conflicting logins before importing. No accounts were merged."
    }

    func group(for account: Account) -> VaultCore.Group? { groups.first { $0.id == account.groupID } }

    var secondsRemaining: Int { SteamGuard.secondsRemaining(at: now) }

    func code(for account: Account) -> String? {
        guard let secret = account.guardSecrets?.sharedSecretData else { return nil }
        return SteamGuard.code(sharedSecret: secret, time: now)
    }

    func copy(_ account: Account) {
        selectedID = account.id
        guard !isArchived(account.id), let code = code(for: account) else { return }
        copyText(code)
        copiedID = account.id
        Task { @MainActor in
            try? await Task.sleep(for: .seconds(1.5))
            if copiedID == account.id { copiedID = nil }
        }
    }

    func copyText(_ text: String) {
        let pb = NSPasteboard.general
        pb.clearContents()
        pb.setString(text, forType: .string)
        security.copied(changeCount: pb.changeCount)
    }

    func update(_ account: Account) {
        guard var doc = document, let i = doc.accounts.firstIndex(where: { $0.id == account.id }) else { return }
        let previous = doc.accounts[i]
        var a = account
        a.updatedAt = doc.accounts[i].updatedAt
        a.webSession = doc.accounts[i].webSession   // sessions change only through signIn/signOut
        a.steamDetailsLastSavedAt = previous.steamDetailsLastSavedAt
        a.steamDetailsSummary = previous.steamDetailsSummary
        a.steamRegistration = previous.steamRegistration
        a.steamGuardSetup = previous.steamGuardSetup
        a.cargoGrant = previous.cargoGrant
        a.guardAddedAt = previous.guardAddedAt
        a.favorite = previous.favorite   // stars change only through toggleFavorite
        guard a != doc.accounts[i] else { return }
        if let conflict = loginConflict(account.login, excluding: account.id) {
            errorMessage = "An account with login \(account.login) already exists (\(conflict.displayName))"
            return
        }
        a.updatedAt = Date()
        if a.login != doc.accounts[i].login || a.steamID != doc.accounts[i].steamID || a.password != doc.accounts[i].password || a.guardSecrets != doc.accounts[i].guardSecrets || (a.archived && !previous.archived) {
            browser.revoke(accountID: a.id)
            backpackUtility.cancel(accountID: a.id, clear: true)
        }
        doc.accounts[i] = a
        if persist(doc) {
            scheduleHistory(before: previous)
            if previous.login != a.login { moveFolderAfterLoginChange(from: previous, to: a) }
        }
    }

    /// Archived accounts are out of use (unused or banned): Vault keeps them read-only until restored.
    func isArchived(_ id: UUID) -> Bool { accounts.first(where: { $0.id == id })?.archived == true }

    func setArchived(_ id: UUID, _ archived: Bool) {
        guard unlocked, var account = accounts.first(where: { $0.id == id }), account.archived != archived else { return }
        account.archived = archived
        update(account)
        guard isArchived(id) == archived else { return }
        if archived {
            cargoSelection.remove(id)
            confirmations[id] = nil
            confirmationErrors[id] = nil
            if selectedID == id && !archivedFilter { selectedID = filteredAccounts.first?.id }
            statusMessage = "Archived \(account.displayName)"
        } else {
            archivedFilter = false; deletedFilter = false; favoritesFilter = false; ungroupedFilter = false; customersFilter = false; filterGroupID = nil; searchText = ""
            selectedID = id
            statusMessage = "Restored \(account.displayName)"
        }
    }

    /// For authenticators whose link time Vault could not learn, such as typed secrets.
    func startTradeHold(for id: UUID) {
        guard var doc = document, let i = doc.accounts.firstIndex(where: { $0.id == id }),
              doc.accounts[i].hasGuard, !doc.accounts[i].archived else { return }
        doc.accounts[i].guardAddedAt = Date()
        doc.accounts[i].updatedAt = Date()
        persist(doc)
    }

    func setSession(_ session: WebSession?, for id: UUID) {
        guard var doc = document, let i = doc.accounts.firstIndex(where: { $0.id == id }) else { return }
        guard doc.accounts[i].webSession != session else { return }
        doc.accounts[i].webSession = session
        doc.accounts[i].updatedAt = Date()
        persist(doc)
    }

    @discardableResult
    func add(_ account: Account) -> Bool {
        guard var doc = document else { return false }
        if let conflict = loginConflict(account.login) {
            errorMessage = "An account with login \(account.login) already exists (\(conflict.displayName))"
            return false
        }
        guard !doc.accounts.contains(where: { $0.id == account.id }) else {
            errorMessage = "This account already exists in Vault."
            return false
        }
        doc.accounts.append(account)
        let entry = HistoryEntry(accountID: account.id, kind: .created, summary: "Account created")
        guard persist(doc, recording: [entry]) else { return false }
        selectedID = account.id
        return true
    }

    func delete(_ account: Account) {
        guard consumeAuthorization(.delete(account.id)), flushHistory(for: account.id) else { return }
        guard var doc = document, let current = doc.accounts.first(where: { $0.id == account.id }) else { return }
        let groupName = group(for: current)?.name ?? "no group"
        let entry = HistoryEntry(accountID: current.id, kind: .deleted, summary: "Deleted from \(groupName)", before: current)
        doc.accounts.removeAll { $0.id == account.id }
        guard persist(doc, recording: [entry]) else { return }
        browser.revoke(accountID: account.id)
        backpackUtility.cancel(accountID: account.id, clear: true)
        confirmations[account.id] = nil
        confirmationErrors[account.id] = nil
        if selectedID == account.id { selectedID = filteredAccounts.first?.id }
    }

    // MARK: Attachments

    func addAttachments(to account: Account) {
        let panel = NSOpenPanel()
        panel.title = "Add attachment"
        panel.canChooseFiles = true
        panel.canChooseDirectories = false
        panel.allowsMultipleSelection = true
        NSApp.activate(ignoringOtherApps: true)
        guard panel.runModal() == .OK, let key else { return }
        var a = accounts.first { $0.id == account.id } ?? account
        for url in panel.urls {
            do {
                let data = try Data(contentsOf: url)
                let att = Attachment(filename: url.lastPathComponent, label: url.deletingPathExtension().lastPathComponent, byteCount: data.count)
                try store.saveAttachment(data, id: att.id, key: key)
                a.attachments.append(att)
            } catch {
                errorMessage = "Could not attach \(url.lastPathComponent): \(error.localizedDescription)"
            }
        }
        update(a)
    }

    func attachmentData(_ att: Attachment) -> Data? {
        guard let key else { return nil }
        return try? store.loadAttachment(id: att.id, key: key)
    }

    func saveAttachmentAs(_ att: Attachment) {
        guard let data = attachmentData(att) else { return }
        let panel = NSSavePanel()
        panel.nameFieldStringValue = att.filename
        NSApp.activate(ignoringOtherApps: true)
        guard panel.runModal() == .OK, let url = panel.url else { return }
        do { try data.write(to: url, options: [.atomic]) } catch { errorMessage = error.localizedDescription }
    }

    func removeAttachment(_ att: Attachment, from account: Account) {
        var a = accounts.first { $0.id == account.id } ?? account
        a.attachments.removeAll { $0.id == att.id }
        update(a)
    }

    // MARK: Groups

    func updateGroups(_ groups: [VaultCore.Group]) {
        guard flushAllHistory(), var doc = document else { return }
        let before = doc
        let ids = Set(groups.map(\.id))
        doc.groups = groups
        for i in doc.accounts.indices where doc.accounts[i].groupID.map({ !ids.contains($0) }) ?? false {
            doc.accounts[i].groupID = nil
        }
        let filterRemoved = filterGroupID.map { !ids.contains($0) } ?? false
        if filterRemoved { filterGroupID = nil }
        let entries = doc.accounts.compactMap { account -> HistoryEntry? in
            guard let old = before.accounts.first(where: { $0.id == account.id }),
                  !AccountDiff.changedFields(from: old, to: account).isEmpty else { return nil }
            return changeEntry(before: old, after: account)
        }
        persist(doc, recording: entries)
        if filterRemoved { keepSelectionListed() }
    }

    func setGroupLogo(_ id: UUID, svg: String?) {
        guard unlocked else { return }
        var list = groups
        guard let i = list.firstIndex(where: { $0.id == id }), list[i].logoSVG != svg else { return }
        list[i].logoSVG = svg
        updateGroups(list)
    }

    // MARK: Sidebar order

    /// Dragging needs the full list: a search, Archived, and Deleted show partial or read-only lists.
    var canReorder: Bool { unlocked && !archivedFilter && !deletedFilter && !favoritesFilter && !ungroupedFilter && !isSearching }

    enum AccountDropTarget: Equatable {
        /// Beside another account. The moved account joins that account's group.
        case account(UUID, after: Bool)
        /// Onto a section header: the top of that group. Nil is Ungrouped.
        case section(UUID?)
    }

    /// A group that no longer exists counts as Ungrouped, matching the sidebar.
    private func liveGroupID(_ id: UUID?) -> UUID? {
        id.flatMap { id in groups.contains { $0.id == id } ? id : nil }
    }

    /// The group an account dropped at this target ends up in. Nil means Ungrouped.
    func destinationGroup(for target: AccountDropTarget) -> UUID? {
        switch target {
        case .account(let id, _): liveGroupID(accounts.first { $0.id == id }?.groupID)
        case .section(let id): liveGroupID(id)
        }
    }

    /// Moves an account in the stored order and switches the list to Custom order.
    /// Dropping it among another group's accounts moves it into that group, with a history entry.
    func moveAccount(_ id: UUID, to target: AccountDropTarget) {
        if case .account(let other, _) = target, other == id { return }
        guard canReorder, flushHistory(for: id), var doc = document else { return }
        // The order on screen becomes the stored order, so leaving Name or date order moves nothing else.
        if preferences.accountSort != .custom { doc.accounts = preferences.accountSort.sorted(doc.accounts) }
        guard let from = doc.accounts.firstIndex(where: { $0.id == id }) else { return }
        let before = doc.accounts.remove(at: from)
        let group = destinationGroup(for: target)
        var moved = before
        if liveGroupID(before.groupID) != group { moved.groupID = group; moved.updatedAt = Date() }
        let index: Int
        switch target {
        case .account(let other, let after):
            guard let i = doc.accounts.firstIndex(where: { $0.id == other }) else { return }
            index = after ? i + 1 : i
        case .section:
            index = doc.accounts.firstIndex { !$0.archived && liveGroupID($0.groupID) == group } ?? doc.accounts.endIndex
        }
        doc.accounts.insert(moved, at: index)
        let entries = moved == before ? [] : [changeEntry(before: before, after: moved)]
        guard persist(doc, recording: entries) else { return }
        preferences.accountSort = .custom
    }

    /// Moves a group before or after another. A nil target is the Ungrouped section, which always stays last.
    func moveGroup(_ id: UUID, to target: UUID?, after: Bool) {
        guard canReorder, id != target else { return }
        var list = groups
        guard let from = list.firstIndex(where: { $0.id == id }) else { return }
        let moved = list.remove(at: from)
        if let target, let i = list.firstIndex(where: { $0.id == target }) {
            list.insert(moved, at: after ? i + 1 : i)
        } else {
            list.append(moved)
        }
        guard list != groups else { return }
        updateGroups(list)
    }

    // MARK: Export

    /// External, removable volumes such as a flash drive.
    var externalVolumes: [URL] {
        let keys: [URLResourceKey] = [.volumeIsInternalKey, .volumeIsRemovableKey, .volumeIsEjectableKey, .volumeNameKey, .volumeIsReadOnlyKey]
        let urls = FileManager.default.mountedVolumeURLs(includingResourceValuesForKeys: keys, options: [.skipHiddenVolumes]) ?? []
        return urls.filter { url in
            guard let v = try? url.resourceValues(forKeys: Set(keys)) else { return false }
            let external = (v.volumeIsInternal == false) || (v.volumeIsRemovable == true) || (v.volumeIsEjectable == true)
            return external && v.volumeIsReadOnly != true && url.path.hasPrefix("/Volumes/")
        }
    }

    func volumeName(_ url: URL) -> String {
        (try? url.resourceValues(forKeys: [.volumeNameKey]).volumeName) ?? url.lastPathComponent
    }

    func export(accounts: [Account], to destination: URL, format: ExportFormat, includeAttachments: Bool) -> Result<URL, Error> {
        guard let key, let document else { return .failure(ExportError.nothingToExport) }
        do {
            let url = try Exporter(store: store, key: key).export(document: document, accounts: accounts, to: destination, format: format, includeAttachments: includeAttachments)
            statusMessage = "Exported \(accounts.count) to \(volumeName(destination))"
            return .success(url)
        } catch {
            return .failure(error)
        }
    }

    // MARK: Import

    /// Files or folders in any format Vault understands (maFiles, seller text
    /// sheets, combine/auth lines). Folders are walked; images and lone keys in an
    /// account's folder are attached to it.
    func importFiles() {
        let panel = NSOpenPanel()
        panel.title = "Import"
        panel.message = "Choose account files or folders. maFiles, seller text files and Steam Combine/Auth lines are understood."
        panel.canChooseFiles = true
        panel.canChooseDirectories = true
        panel.allowsMultipleSelection = true
        panel.prompt = "Import"
        NSApp.activate(ignoringOtherApps: true)
        guard panel.runModal() == .OK else { return }
        if routeRecoveryArchive(panel.urls) { return }
        statusMessage = importFiles(at: panel.urls).text
    }

    /// Files dragged onto the window or the popover.
    func importDropped(_ providers: [NSItemProvider]) -> Bool {
        let fileProviders = providers.filter { $0.hasItemConformingToTypeIdentifier("public.file-url") }
        guard !fileProviders.isEmpty else { return false }
        Task { @MainActor in
            var urls: [URL] = []
            for p in fileProviders {
                if let url = await withCheckedContinuation({ (c: CheckedContinuation<URL?, Never>) in
                    p.loadItem(forTypeIdentifier: "public.file-url", options: nil) { item, _ in
                        if let data = item as? Data { c.resume(returning: URL(dataRepresentation: data, relativeTo: nil)) }
                        else if let url = item as? URL { c.resume(returning: url) }
                        else { c.resume(returning: nil) }
                    }
                }) { urls.append(url) }
            }
            if routeRecoveryArchive(urls) { return }
            guard unlocked else { statusMessage = "Unlock Vault before importing"; return }
            statusMessage = importFiles(at: urls).text
        }
        return true
    }

    private func routeRecoveryArchive(_ urls: [URL]) -> Bool {
        guard urls.contains(where: { $0.pathExtension.lowercased() == "vaultexport" }) else { return false }
        guard recoveryAvailable else { errorMessage = "Archive recovery is available in the production Vault app."; return true }
        guard urls.count == 1 else { errorMessage = "Choose one .vaultexport archive by itself to restore Vault."; return true }
        beginRecovery(archiveURL: urls[0])
        return true
    }

    /// Kept for callers that only have maFiles; same engine.
    func importMaFiles() { importFiles() }
    func importMaFiles(at urls: [URL]) -> ImportSummary { importFiles(at: urls) }

    /// One folder's worth of parsed files, before folder-level attachment.
    private struct FolderScan {
        var accounts: [ImportedAccount] = []
        var loneValues: [(label: String, value: String)] = []
        var images: [(name: String, data: Data)] = []
    }

    func importFiles(at urls: [URL]) -> ImportSummary {
        var summary = ImportSummary()
        var scans: [URL: FolderScan] = [:]
        let fm = FileManager.default

        func scan(file: URL, into folder: URL) {
            let name = file.lastPathComponent
            if name.hasPrefix(".") { return }
            guard let data = try? Data(contentsOf: file) else { summary.failed.append(name); return }
            var f = scans[folder] ?? FolderScan()
            if AccountImporter.imageExtensions.contains(file.pathExtension.lowercased()) {
                f.images.append((name, data))
            } else {
                let found = AccountImporter.parse(data, filename: name)
                if !found.isEmpty {
                    f.accounts += found
                } else if let v = AccountImporter.loneValue(in: data) {
                    f.loneValues.append((file.deletingPathExtension().lastPathComponent, v))
                } else if file.pathExtension.lowercased() == "mafile" {
                    summary.failed.append(name)
                }
            }
            scans[folder] = f
        }

        for url in urls {
            var isDir: ObjCBool = false
            guard fm.fileExists(atPath: url.path, isDirectory: &isDir) else { summary.failed.append(url.lastPathComponent); continue }
            if isDir.boolValue {
                let keys: [URLResourceKey] = [.isDirectoryKey]
                guard let it = fm.enumerator(at: url, includingPropertiesForKeys: keys, options: [.skipsHiddenFiles, .skipsPackageDescendants]) else { continue }
                for case let item as URL in it {
                    if (try? item.resourceValues(forKeys: Set(keys)))?.isDirectory == true { continue }
                    scan(file: item, into: item.deletingLastPathComponent())
                }
            } else {
                scan(file: url, into: url.deletingLastPathComponent())
            }
        }

        // Folder context: a folder with exactly one account owns its loose files.
        var merged: [ImportedAccount] = []
        var attachmentsByLogin: [String: [(name: String, data: Data)]] = [:]
        for (_, f) in scans {
            let accounts = AccountImporter.merge(f.accounts)
            if accounts.count == 1 {
                var a = accounts[0]
                for lone in f.loneValues { a.addField(AccountImporter.prettyLabel(lone.label), lone.value) }
                attachmentsByLogin[a.login.lowercased(), default: []] += f.images
                merged.append(a)
            } else {
                merged += accounts
            }
        }
        merged = AccountImporter.merge(merged)

        guard flushAllHistory(), var doc = document, let key else { return summary }
        let beforeImport = doc
        let runners = doc.groups.first { $0.grantsEngineAccess }?.id
        for imported in merged {
            let matches = doc.accounts.indices.filter {
                doc.accounts[$0].login.trimmingCharacters(in: .whitespacesAndNewlines)
                    .caseInsensitiveCompare(imported.login.trimmingCharacters(in: .whitespacesAndNewlines)) == .orderedSame
            }
            guard matches.count <= 1 else {
                summary.failed.append("\(imported.login): multiple accounts have this login; rename them before importing")
                continue
            }
            var attachments: [Attachment] = []
            for img in attachmentsByLogin[imported.login.lowercased()] ?? [] {
                let att = Attachment(filename: img.name, label: (img.name as NSString).deletingPathExtension, byteCount: img.data.count)
                if (try? store.saveAttachment(img.data, id: att.id, key: key)) != nil { attachments.append(att) }
            }
            if let i = matches.first {
                var a = doc.accounts[i]
                if AccountMerge.fill(&a, from: imported, attachments: attachments) { doc.accounts[i] = a; summary.updated += 1 } else { summary.skipped += 1 }
            } else {
                var a = Account(displayName: imported.login, login: imported.login, password: imported.password ?? "",
                                steamID: imported.steamID, guardSecrets: imported.guardSecrets, groupID: runners,
                                fields: imported.fields, attachments: attachments)
                if !imported.sources.isEmpty { a.notes = "Imported from " + imported.sources.joined(separator: ", ") }
                doc.accounts.append(a)
                summary.imported += 1
            }
        }
        if !persist(doc, recording: importEntries(from: beforeImport, to: doc)) {
            summary.failed.append("Could not save the vault")
            summary.imported = 0
            summary.updated = 0
        }
        if selectedID == nil { selectedID = filteredAccounts.first?.id }
        return summary
    }

    /// Adds accounts from already-loaded maFile JSON (used by the SDA importer).
    func importMaFileData(_ files: [(name: String, data: Data)], into start: ImportSummary = ImportSummary()) -> ImportSummary {
        var summary = start
        guard flushAllHistory(), var doc = document else { return summary }
        let beforeImport = doc
        let runners = doc.groups.first { $0.grantsEngineAccess }?.id
        for file in files {
            do {
                let ma = try MaFile.parse(file.data)
                if doc.accounts.contains(where: {
                    $0.login.trimmingCharacters(in: .whitespacesAndNewlines)
                        .caseInsensitiveCompare(ma.accountName.trimmingCharacters(in: .whitespacesAndNewlines)) == .orderedSame
                }) {
                    summary.skipped += 1
                    continue
                }
                doc.accounts.append(Account(maFile: ma, rawJSON: String(data: file.data, encoding: .utf8), groupID: runners))
                summary.imported += 1
            } catch {
                summary.failed.append(file.name)
            }
        }
        if !persist(doc, recording: importEntries(from: beforeImport, to: doc)) {
            summary.failed.append("Could not save the vault")
            summary.imported = start.imported
            summary.updated = start.updated
        }
        if selectedID == nil { selectedID = filteredAccounts.first?.id }
        return summary
    }

    // MARK: Main window

    /// The main window, captured by `WindowAccessor`, so expand/collapse can
    /// animate the frame instead of letting SwiftUI snap it.
    weak var mainWindow: NSWindow?
    private var detailsAnimating = false
    /// Set only while the window animates between compact and expanded: the content
    /// keeps this width so it does not stretch with the moving frame.
    @Published private(set) var resizeLockWidth: CGFloat?

    /// Window width for the current pane state. macOS windows have no side
    /// borders, so the frame width equals the SwiftUI content width.
    private var targetWindowWidth: CGFloat { Self.windowWidth(expanded: showDetails) }

    /// Expanded: sidebar + list + details with two 1 pt dividers. Compact: the list alone.
    static func windowWidth(expanded: Bool) -> CGFloat {
        expanded ? Metrics.sidebarWidth + Metrics.listWidth + Metrics.detailsWidth + 2 : Metrics.listWidth
    }

    /// Called whenever the main window is (re)created or re-laid out. Pins the
    /// window to the content width so a frame restored from a previous run
    /// cannot disagree with the pane state.
    func attach(window: NSWindow) {
        // Runs on every SwiftUI update of the hosting view; touching the window
        // from here re-invalidates layout and spins the run loop, so only act
        // when a new window instance shows up.
        guard window !== mainWindow else { return }
        mainWindow = window
        MainWindowRequest.window = window
        if !window.styleMask.contains(.resizable) { window.styleMask.insert(.resizable) }
        guard !detailsAnimating else { return }
        // Expanded mode may be any width from its minimum up; compact is always the list width.
        var frame = window.frame
        let tooNarrow = frame.width < targetWindowWidth - 0.5
        let wrongCompact = !showDetails && abs(frame.width - targetWindowWidth) > 0.5
        if tooNarrow || wrongCompact {
            frame.size.width = targetWindowWidth
            window.setFrame(frame, display: true)
        }
    }

    /// Width the user last gave the expanded window, restored when leaving compact view.
    private static let expandedWidthKey = "VaultExpandedWindowWidth"
    private var lastExpandedWidth: CGFloat {
        get {
            let saved = CGFloat(UserDefaults.standard.double(forKey: Self.expandedWidthKey))
            return max(saved, Self.windowWidth(expanded: true))
        }
        set { UserDefaults.standard.set(Double(newValue), forKey: Self.expandedWidthKey) }
    }

    func toggleDetails() {
        // The ledger needs its details column: collapsing goes back to the account list.
        if showDetails, customersFilter { showList(.group(nil)) }
        guard let window = mainWindow, !detailsAnimating else { showDetails.toggle(); return }
        let expanding = !showDetails
        var frame = window.frame
        if !expanding { lastExpandedWidth = frame.width }
        frame.size.width = expanding ? lastExpandedWidth : Self.windowWidth(expanded: false)
        if expanding, let vis = window.screen?.visibleFrame, frame.maxX > vis.maxX {
            frame.origin.x = max(vis.minX, vis.maxX - frame.width)
        }
        var noAnimation = Transaction(); noAnimation.disablesAnimations = true
        detailsAnimating = true
        withTransaction(noAnimation) { resizeLockWidth = window.contentLayoutRect.width }
        NSAnimationContext.runAnimationGroup({ ctx in
            ctx.duration = 0.22
            ctx.timingFunction = CAMediaTimingFunction(name: .easeInEaseOut)
            window.animator().setFrame(frame, display: true)
        }, completionHandler: {
            Task { @MainActor in
                withTransaction(noAnimation) {
                    self.showDetails = expanding
                    self.resizeLockWidth = nil
                }
                self.detailsAnimating = false
            }
        })
    }

    func applyAppearance() {
        switch preferences.appearance {
        case .system: NSApplication.shared.appearance = nil
        case .light: NSApplication.shared.appearance = NSAppearance(named: .aqua)
        case .dark: NSApplication.shared.appearance = NSAppearance(named: .darkAqua)
        }
    }

    private func updateDockVisibility() {
        NSApplication.shared.setActivationPolicy(preferences.keepInDock || !desktopWindows.isEmpty ? .regular : .accessory)
    }
    func windowDidAppear(_ kind: String = "main") {
        desktopWindows.insert(kind)
        updateDockVisibility()
        NSApp.activate(ignoringOtherApps: true)
        installDebugHooks()
        // Opening the main window while locked asks for Touch ID straight away,
        // instead of waiting for a click on Unlock. The test app keeps its own flow.
        if kind == "main", !unlocked, Bundle.main.bundleIdentifier != "local.vault.testing" { unlock() }
    }
    func windowDidDisappear(_ kind: String = "main") {
        flushAllHistory()
        desktopWindows.remove(kind)
        updateDockVisibility()
    }

    private var debugHooksInstalled = false
    /// `open build/Vault.app --env VAULT_DEBUG_HOOKS=1` lets a script toggle the pane
    /// (used to check the resize animation without screen recording rights).
    private func installDebugHooks() {
        guard !debugHooksInstalled, ProcessInfo.processInfo.environment["VAULT_DEBUG_HOOKS"] == "1" else { return }
        debugHooksInstalled = true
        DistributedNotificationCenter.default().addObserver(forName: .init("local.vault.debug.toggleDetails"), object: nil, queue: .main) { [weak self] _ in
            Task { @MainActor in self?.toggleDetails() }
        }
        DistributedNotificationCenter.default().addObserver(forName: .init("local.vault.debug.closeMain"), object: nil, queue: .main) { [weak self] _ in
            Task { @MainActor in self?.mainWindow?.close() }
        }
        // `object` is "WIDTHxHEIGHT". Resizes the main window, then reports its resize limits in the status line.
        DistributedNotificationCenter.default().addObserver(forName: .init("local.vault.debug.resize"), object: nil, queue: .main) { [weak self] note in
            let parts = (note.object as? String)?.split(separator: "x").compactMap { Double($0) } ?? []
            Task { @MainActor in
                guard let self, let window = self.mainWindow else { return }
                if parts.count == 2 {
                    var frame = window.frame
                    frame.origin.y += frame.height - parts[1]
                    frame.size = NSSize(width: parts[0], height: parts[1])
                    window.setFrame(frame, display: true)
                }
                let min = window.contentMinSize, max = window.contentMaxSize
                self.statusMessage = "\(window.styleMask.contains(.resizable) ? "R" : "F") \(Int(min.width))-\(max.width > 9999 ? "inf" : String(Int(max.width)))"
            }
        }
    }

    // MARK: Import from SDA

    /// Set when an SDA store needs a passkey; the passkey sheet reads it.
    @Published var pendingSDAStore: SDAStore?

    /// Whether the SDA mac port's store is present on this Mac.
    var sdaStoreDetected: Bool { SDAStore.exists() }

    /// Opens the SDA store (default location, or a folder the user picks) and imports
    /// it. Encrypted stores are handed to the passkey sheet via `pendingSDAStore`.
    func importFromSDA() {
        var url = SDAStore.defaultDirectory
        if !SDAStore.exists(at: url) {
            let panel = NSOpenPanel()
            panel.title = "Import from SDA"
            panel.message = "Choose your SDA maFiles folder (the one containing manifest.json)"
            panel.canChooseFiles = false
            panel.canChooseDirectories = true
            panel.allowsMultipleSelection = false
            panel.prompt = "Import"
            NSApp.activate(ignoringOtherApps: true)
            guard panel.runModal() == .OK, let picked = panel.url else { return }
            url = picked
        }
        let store: SDAStore
        do { store = try SDAStore(directory: url) }
        catch { statusMessage = error.localizedDescription; return }
        if store.count == 0 { statusMessage = "No maFiles in \(store.directory.lastPathComponent)"; return }
        if store.isEncrypted { pendingSDAStore = store; return }
        statusMessage = importSDAStore(store, passkey: nil).text
    }

    /// Decrypts every entry with `passkey` and imports. Throws `.wrongPasskey` before
    /// touching the vault when the passkey is wrong.
    func importSDAStore(_ store: SDAStore, passkey: String?) -> ImportSummary {
        var summary = ImportSummary()
        var loaded: [(name: String, data: Data)] = []
        for entry in store.manifest.entries {
            do { loaded.append((entry.filename, try store.maFileData(for: entry, passkey: passkey))) }
            catch { summary.failed.append(entry.filename) }
        }
        return importMaFileData(loaded, into: summary)
    }
}

// MARK: Account history

extension VaultModel {
    private func observeHistoryLifecycle() {
        for name in [NSApplication.willTerminateNotification, NSWindow.willCloseNotification] {
            lifecycleObservers.append(NotificationCenter.default.addObserver(forName: name, object: nil, queue: .main) { [weak self] _ in
                MainActor.assumeIsolated { _ = self?.flushAllHistory() }
            })
        }
    }

    func history(for accountID: UUID) -> [HistoryEntry] {
        historyNewestFirst.filter { $0.accountID == accountID }
    }

    private var historyNewestFirst: [HistoryEntry] {
        (history?.entries ?? []).enumerated().sorted {
            $0.element.at == $1.element.at ? $0.offset > $1.offset : $0.element.at > $1.element.at
        }.map(\.element)
    }

    var deletedEntries: [HistoryEntry] {
        let liveIDs = Set(accounts.map(\.id))
        var seen: Set<UUID> = []
        return historyNewestFirst.filter {
            $0.kind == .deleted && $0.before?.id == $0.accountID && !liveIDs.contains($0.accountID) && seen.insert($0.accountID).inserted
        }
    }

    var filteredDeletedEntries: [HistoryEntry] {
        let query = searchText.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        return deletedEntries.filter { entry in
            query.isEmpty || entry.before?.displayName.lowercased().contains(query) == true || entry.before?.login.lowercased().contains(query) == true
        }
    }

    var selectedDeletedEntry: HistoryEntry? {
        deletedFilter ? deletedEntries.first { $0.accountID == selectedID } : nil
    }

    private func refreshHistorySize() {
        historyByteCount = (try? FileManager.default.attributesOfItem(atPath: store.historyURL.path)[.size] as? Int) ?? 0
    }

    @discardableResult
    func persistHistory(_ proposed: HistoryDocument) -> Bool {
        guard unlocked, let key, let history else { return false }
        guard proposed != history else { return true }
        do {
            try store.saveHistory(proposed, key: key)
            self.history = proposed
            refreshHistorySize()
            return true
        } catch {
            errorMessage = "Could not save account history: \(error.localizedDescription)"
            return false
        }
    }

    /// Save the undo snapshot before committing a destructive or imported change.
    /// Ordinary typing uses persist(_:) and writes history only after its debounce.
    @discardableResult
    func persist(_ proposed: VaultDocument, recording entries: [HistoryEntry]) -> Bool {
        guard !entries.isEmpty else { return persist(proposed) }
        guard let original = history else { return false }
        var next = original
        next.entries.append(contentsOf: entries)
        guard persistHistory(next) else { return false }
        guard persist(proposed) else {
            let saveError = errorMessage
            if persistHistory(original) { errorMessage = saveError }
            return false
        }
        return true
    }

    func changeEntry(before: Account, after: Account, kind: HistoryKind = .changed) -> HistoryEntry {
        HistoryEntry(accountID: before.id, kind: kind, summary: AccountDiff.summary(from: before, to: after),
                     before: before, changedFields: AccountDiff.changedFields(from: before, to: after))
    }

    func importEntries(from before: VaultDocument, to after: VaultDocument) -> [HistoryEntry] {
        after.accounts.compactMap { account in
            guard let old = before.accounts.first(where: { $0.id == account.id }) else {
                return HistoryEntry(accountID: account.id, kind: .imported, summary: "Account imported")
            }
            guard !AccountDiff.changedFields(from: old, to: account).isEmpty else { return nil }
            return changeEntry(before: old, after: account, kind: .imported)
        }
    }

    private func scheduleHistory(before account: Account) {
        let id = account.id
        let before = pendingHistory[id]?.before ?? account
        pendingHistory[id]?.task.cancel()
        let task = Task { @MainActor [weak self] in
            do { try await Task.sleep(for: .seconds(2)) } catch { return }
            guard !Task.isCancelled else { return }
            self?.flushHistory(for: id)
        }
        pendingHistory[id] = (before, task)
    }

    @discardableResult
    func flushHistory(for id: UUID) -> Bool {
        guard let pending = pendingHistory[id] else { return true }
        pending.task.cancel()
        if let after = accounts.first(where: { $0.id == id }), !AccountDiff.changedFields(from: pending.before, to: after).isEmpty {
            guard var next = history else { return false }
            next.entries.append(changeEntry(before: pending.before, after: after))
            guard persistHistory(next) else { return false }
        }
        pendingHistory.removeValue(forKey: id)
        return true
    }

    @discardableResult
    func flushAllHistory() -> Bool {
        var saved = true
        for id in Array(pendingHistory.keys) { if !flushHistory(for: id) { saved = false } }
        return saved
    }

    /// Authentication completion is invalidated by any intervening lock/unlock.
    func authenticate(reason: String) async -> Bool {
        guard unlocked else { return false }
        let generation = lockGeneration
        do {
            let authenticated = try await authenticateOwner(reason)
            return authenticated && unlocked && generation == lockGeneration
        } catch {
            if let error = error as? LAError, [.userCancel, .appCancel, .systemCancel].contains(error.code) { return false }
            errorMessage = error.localizedDescription
            return false
        }
    }

    func authorize(_ action: HistoryAction) async -> Bool {
        let reason: String
        switch action {
        case .delete(let id):
            guard let account = accounts.first(where: { $0.id == id }) else { return false }
            reason = "delete \(account.displayName) from Vault"
        case .deleteForever(let id):
            guard let entry = deletedEntries.first(where: { $0.id == id }), let account = entry.before else { return false }
            reason = "permanently delete \(account.displayName) and its history from Vault"
        case .clearHistory: reason = "clear account change history from Vault"
        }
        historyAuthorizations.removeValue(forKey: action)
        guard await authenticate(reason: reason) else { return false }
        historyAuthorizations[action] = Date()
        return true
    }

    func cancelAuthorization(_ action: HistoryAction) { historyAuthorizations.removeValue(forKey: action) }

    private func consumeAuthorization(_ action: HistoryAction) -> Bool {
        guard unlocked, let at = historyAuthorizations.removeValue(forKey: action), Date().timeIntervalSince(at) < 120 else {
            errorMessage = "Authenticate again before deleting accounts or clearing history."
            return false
        }
        return true
    }

    @discardableResult
    func restore(entry: HistoryEntry) -> Bool {
        guard unlocked, flushAllHistory(), var doc = document,
              let entry = history?.entries.first(where: { $0.id == entry.id }),
              entry.kind == .deleted, let account = entry.before, account.id == entry.accountID else { return false }
        guard !doc.accounts.contains(where: { $0.id == account.id }) else {
            errorMessage = "This account is already in Vault. Use its History tab to restore an earlier version."
            return false
        }
        if let conflict = loginConflict(account.login) {
            errorMessage = "An account with login \(account.login) already exists (\(conflict.displayName))"
            return false
        }
        doc.accounts.append(account)
        let restored = HistoryEntry(accountID: account.id, kind: .restored, summary: "Restored from Deleted")
        guard persist(doc, recording: [restored]) else { return false }
        deletedFilter = false
        archivedFilter = account.archived
        favoritesFilter = false; ungroupedFilter = false; customersFilter = false
        filterGroupID = nil
        searchText = ""
        selectedID = account.id
        statusMessage = "Restored \(account.displayName)"
        let inbox = folder(for: account).path + "/"
        failedFolderFiles = failedFolderFiles.filter { !$0.hasPrefix(inbox) }
        if folderWatcher != nil { scheduleFolderScan(after: 0.5) }
        return true
    }

    @discardableResult
    func restoreVersion(entry: HistoryEntry) -> Bool {
        guard unlocked, flushHistory(for: entry.accountID),
              let stored = history?.entries.first(where: { $0.id == entry.id }),
              let before = stored.before, before.id == stored.accountID,
              accounts.contains(where: { $0.id == before.id }) else { return false }
        if let conflict = loginConflict(before.login, excluding: before.id) {
            errorMessage = "An account with login \(before.login) already exists (\(conflict.displayName))"
            return false
        }
        update(before)
        guard let restored = accounts.first(where: { $0.id == before.id }),
              AccountDiff.changedFields(from: before, to: restored).isEmpty else { return false }
        guard flushHistory(for: before.id) else { return false }
        selectedID = before.id
        statusMessage = "Restored an earlier version of \(before.displayName)"
        return true
    }

    @discardableResult
    func deleteForever(entry: HistoryEntry) -> Bool {
        guard consumeAuthorization(.deleteForever(entry.id)), flushAllHistory(), var next = history,
              deletedEntries.contains(where: { $0.id == entry.id }) else { return false }
        next.entries.removeAll { $0.accountID == entry.accountID }
        guard persistHistory(next) else { return false }
        purgeOrphanBlobs()
        if selectedID == entry.accountID { selectedID = filteredDeletedEntries.first?.accountID }
        return true
    }

    @discardableResult
    func clearHistory() -> Bool {
        guard consumeAuthorization(.clearHistory), flushAllHistory(), var next = history else { return false }
        next.entries.removeAll { $0.kind == .changed }
        guard persistHistory(next) else { return false }
        purgeOrphanBlobs()
        return true
    }

    /// Only live documents, retained snapshots, and pending edits own blob IDs.
    func purgeOrphanBlobs() {
        guard unlocked, let history else { return }
        var referenced = Set(accounts.flatMap(\.attachments).map(\.id))
        referenced.formUnion(history.entries.compactMap(\.before).flatMap(\.attachments).map(\.id))
        referenced.formUnion(pendingHistory.values.flatMap { $0.before.attachments }.map(\.id))
        let fm = FileManager.default
        guard fm.fileExists(atPath: store.attachmentsDirectory.path) else { return }
        do {
            let files = try fm.contentsOfDirectory(at: store.attachmentsDirectory, includingPropertiesForKeys: [.isRegularFileKey, .isSymbolicLinkKey])
            for file in files where file.pathExtension == "bin" {
                guard let id = UUID(uuidString: file.deletingPathExtension().lastPathComponent), !referenced.contains(id) else { continue }
                let values = try file.resourceValues(forKeys: [.isRegularFileKey, .isSymbolicLinkKey])
                if values.isRegularFile == true && values.isSymbolicLink != true { try store.deleteAttachment(id: id) }
            }
        } catch { errorMessage = "Could not remove unused attachment files: \(error.localizedDescription)" }
    }

    /// Opt-in retention affects Deleted only, and runs after an authenticated unlock.
    func purgeExpiredDeleted(now: Date = Date()) {
        let days = preferences.deletedRetentionDays
        guard unlocked, days > 0, flushAllHistory(), var next = history else { return }
        let cutoff = now.addingTimeInterval(-Double(days) * 86400)
        let expired = Set(deletedEntries.filter { $0.at < cutoff }.map(\.accountID))
        guard !expired.isEmpty else { return }
        next.entries.removeAll { expired.contains($0.accountID) }
        guard persistHistory(next) else { return }
        purgeOrphanBlobs()
    }
}
