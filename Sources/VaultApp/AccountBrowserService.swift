import Foundation
import CryptoKit
import AppKit
import VaultCore

@MainActor final class AccountBrowserService {
    private weak var model: VaultModel?
    let server = BrowserHTTPServer()
    let nativeServer = BrowserNativeServer()
    let credentialGrants = BrowserCredentialGrants()
    let launchGrants = BrowserCredentialGrants()
    let automaticFillGrants = BrowserCredentialGrants()
    let registrationGrants = BrowserCredentialGrants()
    private var activeRegistrations: Set<UUID> = []
    var captureTokens: BrowserCaptureTokens?
    private let support: URL
    private var executables: [UUID: URL] = [:]
    private var installedExtension: URL?
    private var installedBrand: URL?
    private var proxies: [UUID: BrowserProxy] = [:]
    private var opening: Set<UUID> = []
    let receiptOverlay = BrowserReceiptOverlay()
    private var autofillStates: [UUID: BrowserAutofillState] = [:]
    private var overlayAccountID: UUID?

    private func showAutofill(account: Account, state: BrowserAutofillState) {
        guard let executable = executables[account.id] ?? chromeExecutable,
              let front = NSWorkspace.shared.frontmostApplication else { return }
        let profile = AccountBrowser.profileDirectory(root: profileRoot, accountID: account.id)
        guard BrowserReceiptOverlay.matchesAccount(arguments: AccountBrowser.processArguments(pid: front.processIdentifier) ?? [],
                                                   profile: profile, executable: executable) else { return }
        guard overlayAccountID != account.id || receiptOverlay.panel == nil else { return }
        overlayAccountID = account.id
        receiptOverlay.present(BrowserAutofillOverlayView(state: state), accountID: account.id, profile: profile,
                               executable: executable, title: "Vault Autofill", isCurrent: { [weak state] in state?.shouldShow == true })
    }
    private(set) var extensionID = ""

    init(model: VaultModel) {
        self.model = model
        self.support = model.store.directory.appendingPathComponent("Browser", isDirectory: true)
        nativeServer.handler = { [weak self] data in
            await self?.handleNativeMessage(data) ?? Data("{\"ok\":false}".utf8)
        }
    }
    var profileRoot: URL { support.appendingPathComponent("Profiles", isDirectory: true) }
    var chromeExecutable: URL? {
        let home = FileManager.default.homeDirectoryForCurrentUser
        let paths = [
            UserDefaults.standard.string(forKey: "VaultBrowserExecutable"),
            support.appendingPathComponent("Chrome/Google Chrome for Testing.app/Contents/MacOS/Google Chrome for Testing").path,
            "/Applications/Google Chrome for Testing.app/Contents/MacOS/Google Chrome for Testing",
            home.appendingPathComponent("Applications/Google Chrome for Testing.app/Contents/MacOS/Google Chrome for Testing").path,
            "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome",
            home.appendingPathComponent("Applications/Google Chrome.app/Contents/MacOS/Google Chrome").path,
        ].compactMap { $0 }
        if let path = paths.first(where: FileManager.default.isExecutableFile(atPath:)) {
            return URL(fileURLWithPath: path)
        }
        // Launch Services also finds apps installed outside the standard folders.
        for id in ["com.google.chrome.for.testing", "com.google.Chrome"] {
            if let app = NSWorkspace.shared.urlForApplication(withBundleIdentifier: id),
               let executable = Bundle(url: app)?.executableURL,
               FileManager.default.isExecutableFile(atPath: executable.path) { return executable }
        }
        return nil
    }
    var availabilityText: String {
        guard let executable = chromeExecutable else { return "Missing: Chrome browser." }
        return "Available: \(executable.lastPathComponent)."
    }
    func chooseChrome() {
        let panel = NSOpenPanel()
        panel.title = "Choose Chrome for Vault"
        panel.message = "Chrome for Testing loads Vault’s password manager and saver automatically. Regular Chrome needs the extension installed manually in each account profile."
        panel.allowedContentTypes = [.applicationBundle]; panel.allowsMultipleSelection = false
        guard panel.runModal() == .OK, let app = panel.url,
              ["Google Chrome for Testing.app", "Google Chrome.app"].contains(app.lastPathComponent),
              let bundle = Bundle(url: app), let executable = bundle.executableURL,
              FileManager.default.isExecutableFile(atPath: executable.path) else { return }
        UserDefaults.standard.set(executable.path, forKey: "VaultBrowserExecutable")
        model?.statusMessage = "Browser selected: \(app.deletingPathExtension().lastPathComponent)"
    }
    func revoke(accountID: UUID) { autofillStates.removeValue(forKey: accountID); if overlayAccountID == accountID { overlayAccountID = nil }; registrationGrants.revoke(accountID: accountID); activeRegistrations.remove(accountID); credentialGrants.revoke(accountID: accountID); launchGrants.revoke(accountID: accountID); automaticFillGrants.revoke(accountID: accountID); captureTokens?.revoke(accountID: accountID); model?.browserCaptureNotices.removeValue(forKey: accountID); model?.browserCaptureReceipts.removeValue(forKey: accountID); receiptOverlay.dismiss(accountID: accountID) }
    func lock(stopProxies: Bool = true) {
        autofillStates.removeAll(); overlayAccountID = nil
        registrationGrants.revokeAll(); activeRegistrations.removeAll()
        credentialGrants.revokeAll(); launchGrants.revokeAll(); automaticFillGrants.revokeAll(); nativeServer.stop(); captureTokens?.revokeAll()
        model?.browserCaptureNotices.removeAll(); model?.browserCaptureReceipts.removeAll(); receiptOverlay.dismiss(); server.stop()
        if stopProxies { for proxy in proxies.values { proxy.stop() }; proxies.removeAll() }
    }

    func showReceipt(_ receipt: BrowserCaptureReceipt, account: Account) {
        if let state = autofillStates[account.id] {
            state.receipts = BrowserCaptureReceipt.merging(receipt, into: state.receipts)
            state.collapsed = false
            showAutofill(account: account, state: state)
            return
        }
        overlayAccountID = nil
        guard let executable = executables[account.id] ?? chromeExecutable else { return }
        receiptOverlay.show(receipt, account: account,
            profile: AccountBrowser.profileDirectory(root: profileRoot, accountID: account.id), executable: executable)
    }

    func checkProxyTransition(_ settings: ProxySettings) throws {
        guard let previous = model?.proxySettings else { throw ProxyError.locked }
        let prefix = "--user-data-dir=" + profileRoot.path + "/"
        for process in try AccountBrowser.processes() {
            for argument in process.arguments where argument.hasPrefix(prefix) {
                let suffix = String(argument.dropFirst(prefix.count))
                guard let id = UUID(uuidString: suffix) else { continue }
                // A route that cannot be resolved (no proxy port of its own) counts as changed.
                let before = Result { try previous.route(for: id) }, after = Result { try settings.route(for: id) }
                if case .success(let old) = before, case .success(let new) = after, old == new { continue }
                throw SteamWebError.steam("Close this account’s browser from Misc → Close account browser, then apply the network change. Reopen it to use the new route.")
            }
        }
    }

    static let passwordManagerURL = URL(string: "chrome://password-manager/passwords")!
    func createSteamAccount() async {
        guard let model, model.unlocked else { return }
        guard chromeExecutable != nil else { model.errorMessage = "Choose Chrome in Browser settings before creating a Steam account."; return }
        guard let id = model.createSteamRegistrationDraft() else { return }
        await resumeSteamRegistration(accountID: id)
    }
    func resumeSteamRegistration(accountID: UUID) async {
        await openPage(accountID: accountID, action: nil, signup: true)
    }
    /// `page` replaces the action's default URL only with another launch page,
    /// such as a different backpack expander quantity.
    func open(accountID: UUID, action: BrowserAction, page: URL? = nil) async {
        await openPage(accountID: accountID, action: action, page: page)
    }
    func openPasswordManager(accountID: UUID) async { await openPage(accountID: accountID, action: nil) }
    private func openPage(accountID: UUID, action: BrowserAction?, page: URL? = nil, signup: Bool = false) async {
        guard let model, model.unlocked, let account = model.accounts.first(where: { $0.id == accountID }) else { return }
        guard !account.archived else { model.errorMessage = "\(account.displayName) is archived. Restore it first."; return }
        if signup {
            guard account.steamRegistration?.pending == true, account.login.isEmpty, account.password.isEmpty,
                  account.steamID == nil, account.guardSecrets == nil, !account.archived else {
                model.errorMessage = "Create a new Steam signup draft from the + menu."; return
            }
        }
        guard opening.insert(accountID).inserted else { return }
        defer { opening.remove(accountID) }
        do { _ = try model.browserProxy(for: accountID) }
        catch { model.errorMessage = error.localizedDescription; return }
        guard let executable = chromeExecutable else {
            model.errorMessage = "Missing: Chrome browser. Neither Google Chrome nor Chrome for Testing was found on this Mac."
            return
        }
        do {
            let endpoint = try model.browserProxy(for: accountID)
            let ext = try prepareExtension()
            // Chrome for Testing is the only browser that takes extensions from the
            // command line, and the only one that names itself just "Chromium".
            let automaticExtension = executable.lastPathComponent == "Google Chrome for Testing"
            let brand = automaticExtension ? try prepareBrand() : nil
            // Vault may have locked or the account may have changed while the listener started.
            guard model.unlocked, let current = model.accounts.first(where: { $0.id == accountID }), current.login == account.login,
                  current.steamID == account.steamID else { throw AssistError.unavailable }
            let profile = AccountBrowser.profileDirectory(root: profileRoot, accountID: accountID)
            try AccountBrowser.createProfile(profile)
            let socketPath = try await nativeServer.start()
            guard model.unlocked, model.accounts.first(where: { $0.id == accountID }) == current, !current.archived,
                  signup || BrowserPagePolicy.validAccountName(current.login) else { throw AssistError.unavailable }
            try installNativeHost(profile: profile, socketPath: socketPath, accountID: accountID, signup: signup)
            var destination = signup ? SteamRegistrationPolicy.url : action.map { page ?? $0.url } ?? Self.passwordManagerURL
            if signup {
                let port = try await server.start()
                guard model.unlocked, model.accounts.first(where: { $0.id == accountID }) == current else { throw AssistError.unavailable }
                let payload: [String: Any] = ["protocolVersion": 2, "purpose": "signup", "extensionId": extensionID, "brand": brand != nil,
                    "accountID": accountID.uuidString, "targetUrl": SteamRegistrationPolicy.url.absoluteString,
                    "launchToken": try launchGrants.issue(accountID: accountID, lifetime: 120),
                    "expiresAt": Date().timeIntervalSince1970 * 1000 + 120_000]
                var components = URLComponents(string: "http://127.0.0.1:\(port)/browser/capture")!
                components.fragment = String(decoding: try JSONSerialization.data(withJSONObject: payload, options: [.sortedKeys]), as: UTF8.self)
                destination = components.url!
            } else if action == nil {
                let port = try await server.start()
                guard model.unlocked else { throw AssistError.unavailable }
                let payload: [String: Any] = ["protocolVersion": 2, "purpose": "passwords", "extensionId": extensionID,
                    "nonce": UUID().uuidString, "targetUrl": Self.passwordManagerURL.absoluteString,
                    "expiresAt": Date().timeIntervalSince1970 * 1000 + 120_000]
                var components = URLComponents(string: "http://127.0.0.1:\(port)/browser/capture")!
                components.fragment = String(decoding: try JSONSerialization.data(withJSONObject: payload, options: [.sortedKeys]), as: UTF8.self)
                destination = components.url!
            } else if let action {
                let target = page ?? action.url
                guard BrowserAction.isLaunchPage(target.absoluteString) else { throw AssistError.invalidConfiguration }
                let port = try await server.start()
                guard model.unlocked, model.accounts.first(where: { $0.id == accountID }) == current else { throw AssistError.unavailable }
                automaticFillGrants.revoke(accountID: accountID)
                var payload: [String: Any] = ["protocolVersion": 2, "purpose": "login", "extensionId": extensionID, "brand": brand != nil,
                    "accountID": accountID.uuidString, "accountName": current.login, "targetUrl": target.absoluteString,
                    "launchToken": try launchGrants.issue(accountID: accountID, lifetime: 120),
                    "expiresAt": Date().timeIntervalSince1970 * 1000 + 120_000]
                // Autosave is always on whenever Vault can match the browser to this account.
                if let steamID = current.steamID, BrowserPagePolicy.validSteamID(steamID) {
                    payload.removeValue(forKey: "purpose")
                    payload.merge(try captureGrant(for: current, steamID: steamID, target: target, port: port)) { _, new in new }
                }
                let data = try JSONSerialization.data(withJSONObject: payload, options: [.sortedKeys])
                var components = URLComponents(string: "http://127.0.0.1:\(port)/browser/capture")!
                components.fragment = String(decoding: data, as: UTF8.self)
                destination = components.url!
            }
            if let endpoint {
                if proxies[accountID]?.endpoint != endpoint {
                    proxies.removeValue(forKey: accountID)?.stop()
                    // A proxy is often paid by the gigabyte, and game art is most of a Steam page.
                    proxies[accountID] = try BrowserProxy(endpoint: endpoint, blockedHosts: BrowserProxy.steamMediaHosts)
                }
            } else { proxies.removeValue(forKey: accountID)?.stop() }
            // A shared proxy's location was found when it was saved; no lookup for it here.
            var locale: BrowserLocale?
            if let endpoint {
                // An account's own port gets a new exit IP every so often, so ask where it exits now.
                locale = model.proxySettings.ownPort(for: accountID) != nil
                    ? await model.proxyLocations.currentLocale(for: endpoint) : await model.proxyLocations.locale(for: endpoint)
            }
            let args = AccountBrowser.arguments(profile: profile, extensionDirectory: automaticExtension ? ext : nil,
                                                url: destination, proxyPort: proxies[accountID]?.port, bridgePort: server.port, locale: locale, brandExtension: brand)
            // An existing Chrome process ignores new flags. Reopen only this
            // profile after a lock/restart or route change; its saved tabs survive.
            let running = try AccountBrowser.processes().filter { $0.arguments.first == executable.path && $0.arguments.contains("--user-data-dir=\(profile.path)") }
            if running.contains(where: { !AccountBrowser.matchesNetwork(arguments: $0.arguments, expected: args) }) {
                for process in running where AccountBrowser.processArguments(pid: process.pid) == process.arguments {
                    guard Darwin.kill(process.pid, AccountBrowser.closeSignal) == 0 || errno == ESRCH else { throw AssistError.unavailable }
                }
                for _ in 0..<80 {
                    if !running.contains(where: { AccountBrowser.processArguments(pid: $0.pid) == $0.arguments }) { break }
                    try await Task.sleep(for: .milliseconds(100))
                }
                guard !running.contains(where: { AccountBrowser.processArguments(pid: $0.pid) == $0.arguments }) else {
                    throw SteamWebError.steam("Chrome is still closing. Close this account’s browser and open the page again.")
                }
            }
            guard model.unlocked, try model.browserProxy(for: accountID) == endpoint,
                  model.accounts.first(where: { $0.id == accountID }) == current else { throw ProxyError.changed }
            // Chrome rewrites Preferences while it runs, so only edit a closed profile.
            if running.isEmpty || !running.contains(where: { AccountBrowser.matchesNetwork(arguments: $0.arguments, expected: args) }) {
                try BrowserLocale.applyPreferences(profile: profile, locale: locale, pinExtension: automaticExtension ? extensionID : nil)
            }
            try AccountBrowser.launch(executable: executable, arguments: args, environment: locale?.environment ?? [:])
            executables[accountID] = executable
            model.browserRunning.insert(accountID)
            let opened = signup ? "Complete Steam signup in Chrome. Vault saves the email, country, login and password as you enter them." : "Opened \(action?.title ?? "Chrome passwords") for \(current.displayName)" + (endpoint == nil ? "" : " through the saved proxy")
            model.statusMessage = opened + (locale.map { " · \($0.countryName) time and language" } ?? "")
                + (endpoint != nil && locale == nil ? " · Vault is still finding where this proxy exits, so Chrome uses this Mac’s time and language this time" : "")
        } catch {
            proxies.removeValue(forKey: accountID)?.stop()
            revoke(accountID: accountID)
            model.errorMessage = error.localizedDescription
        }
    }
    /// Finds where the proxy exits, through the account's own relay. Falls back
    /// to the last country seen for this route when the lookup fails.
    func close(accountID: UUID) {
        revoke(accountID: accountID)
        proxies.removeValue(forKey: accountID)?.stop()
        guard let executable = executables[accountID] ?? chromeExecutable else { return }
        do {
            let count = try AccountBrowser.close(profile: AccountBrowser.profileDirectory(root: profileRoot, accountID: accountID), executable: executable)
            model?.browserRunning.remove(accountID)
            model?.statusMessage = count == 0 ? "This account’s browser is already closed" : "Closed this account’s browser"
        } catch { model?.errorMessage = error.localizedDescription }
    }
    func requireBrowserRoute(accountID: UUID) throws {
        guard let model else { throw ProxyError.locked }
        if let endpoint = try model.browserProxy(for: accountID) {
            guard proxies[accountID]?.endpoint == endpoint else { throw ProxyError.browserRelay }
        }
    }
    func refreshStatus(accountID: UUID) {
        guard let executable = executables[accountID] ?? chromeExecutable, let processes = try? AccountBrowser.processes() else { return }
        let running = !AccountBrowser.profileProcesses(processes, profile: AccountBrowser.profileDirectory(root: profileRoot, accountID: accountID), executable: executable).isEmpty
        if running { model?.browserRunning.insert(accountID) } else { model?.browserRunning.remove(accountID) }
    }
    func revealExtension() {
        do { NSWorkspace.shared.open(try prepareExtension()) }
        catch { model?.errorMessage = error.localizedDescription }
    }
    private func prepareExtension() throws -> URL {
        if let installedExtension { return installedExtension }
        guard let source = Bundle.main.resourceURL?.appendingPathComponent("LoginAssist"),
              let manifest = try JSONSerialization.jsonObject(with: Data(contentsOf: source.appendingPathComponent("manifest.json"))) as? [String: Any],
              let key = manifest["key"] as? String, let keyBytes = Data(base64Encoded: key),
              let background = manifest["background"] as? [String: Any],
              let worker = background["service_worker"] as? String,
              worker.range(of: "^background(?:-[a-f0-9]+)?\\.js$", options: .regularExpression) != nil else { throw AssistError.unavailable }
        extensionID = SHA256.hash(data: keyBytes).prefix(16).flatMap { byte in [byte >> 4, byte & 15] }.map { String(UnicodeScalar(97 + Int($0))!) }.joined()
        captureTokens = try BrowserCaptureTokens(extensionID: extensionID)
        let destination = support.appendingPathComponent("LoginAssist", isDirectory: true)
        try FileManager.default.createDirectory(at: destination, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
        // The worker filename changes with its contents. Chrome otherwise keeps
        // running a cached worker across restarts of an existing account profile.
        for file in [worker, "identity.js", "capture.js", "backpack.js", "signup.js", "launch.js", "fill.js", "popup.html", "popup.js", "popup.css", "manifest.json"] {
            try Data(contentsOf: source.appendingPathComponent(file)).write(to: destination.appendingPathComponent(file), options: .atomic)
        }
        try? FileManager.default.removeItem(at: destination.appendingPathComponent("launcher.js"))
        installedExtension = destination
        server.handler = { [weak self] request in self?.handle(request) ?? .json(["error": "Vault unavailable"], status: 403) }
        return destination
    }
    /// Copies the extension that makes Chrome for Testing report the Google
    /// Chrome brand. It has no access to Vault and holds no account data.
    private func prepareBrand() throws -> URL {
        if let installedBrand { return installedBrand }
        guard let source = Bundle.main.resourceURL?.appendingPathComponent("BrowserBrand"),
              let manifest = try JSONSerialization.jsonObject(with: Data(contentsOf: source.appendingPathComponent("manifest.json"))) as? [String: Any],
              let worker = (manifest["background"] as? [String: Any])?["service_worker"] as? String,
              worker.range(of: "^background(?:-[a-f0-9]+)?\\.js$", options: .regularExpression) != nil else { throw AssistError.unavailable }
        let destination = support.appendingPathComponent("BrowserBrand", isDirectory: true)
        try FileManager.default.createDirectory(at: destination, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
        for file in [worker, "brand.js", "manifest.json"] {
            try Data(contentsOf: source.appendingPathComponent(file)).write(to: destination.appendingPathComponent(file), options: .atomic)
        }
        installedBrand = destination
        return destination
    }
    /// The write-only grant that lets this account's browser save the details it shows.
    private func captureGrant(for account: Account, steamID: String, target: URL, port: UInt16) throws -> [String: Any] {
        let binding = AssistBinding(accountID: account.id, accountName: account.login, steamID: steamID, pageURL: target.absoluteString)
        guard let token = try captureTokens?.issue(binding) else { throw AssistError.unavailable }
        return ["steamid64": steamID, "endpoint": "http://127.0.0.1:\(port)/api/browser/capture", "token": token,
                "expiresAt": Date().timeIntervalSince1970 * 1000 + BrowserCaptureTokens.lifetime * 1000,
                "selected": SteamDetail.allCases.map(\.rawValue)]
    }
    private func installNativeHost(profile: URL, socketPath: String, accountID: UUID, signup: Bool = false) throws {
        guard let source = Bundle.main.executableURL?.deletingLastPathComponent().appendingPathComponent("VaultBrowserBridge"),
              FileManager.default.isExecutableFile(atPath: source.path) else { throw AssistError.unavailable }
        if signup { revoke(accountID: accountID) }
        else { registrationGrants.revoke(accountID: accountID); activeRegistrations.remove(accountID) }
        let token = try (signup ? registrationGrants : credentialGrants).issue(accountID: accountID)
        let configuration = BrowserNativeConfiguration(socketPath: socketPath, token: token, extensionOrigin: "chrome-extension://" + extensionID)
        try BrowserNativeInstallation.install(profile: profile, helperSource: source, configuration: configuration)
    }
    /// Called only by the private Unix socket, never the HTTP capture listener.
    func handleNativeMessage(_ data: Data) async -> Data {
        struct Request: Decodable {
            let action: String
            let pageURL: String?
            let accountID: UUID?
            let accountName: String?
            let observedAccountName: String?
            let observedSteamID: String?
            let launchToken: String?
            let registration: SteamRegistrationInput?
            let overlayPage: BrowserAutofillState.Page?
            let commandID: UUID?
            let success: Bool?
        }
        struct Envelope: Decodable { let token: String; let request: Request }
        do {
            let input = try JSONDecoder().decode(Envelope.self, from: data)
            if let id = try? registrationGrants.accountID(for: input.token) {
                let request = input.request
                do {
                    return try handleRegistrationMessage(accountID: id, action: request.action, requestedID: request.accountID,
                        page: request.pageURL, launchToken: request.launchToken, values: request.registration,
                        observedName: request.observedAccountName, steamID: request.observedSteamID)
                } catch {
                    if error is SteamWebError {
                        model?.browserCaptureNotices[id] = BrowserCaptureNotice(message: error.localizedDescription, successful: false)
                    }
                    throw error
                }
            }
            let id = try credentialGrants.accountID(for: input.token)
            guard let model, model.unlocked, let account = model.accounts.first(where: { $0.id == id }),
                  !account.archived, BrowserPagePolicy.validAccountName(account.login) else { throw AssistError.denied }
            try requireBrowserRoute(accountID: id)
            let request = input.request
            var result: [String: Any] = ["ok": true, "accountID": id.uuidString, "accountName": account.login,
                "displayName": account.displayName, "steamid64": account.steamID ?? "",
                "hasPassword": !account.password.isEmpty, "hasGuard": account.guardSecrets?.sharedSecretData != nil]
            if request.action == "overlayPoll" {
                guard request.accountID == id, request.accountName == account.login,
                      let page = request.overlayPage,
                      (page.pageURL?.count ?? 0) <= 4096, (page.documentID?.count ?? 0) <= 128,
                      page.screen == nil || ["login", "guard", "guardChoice", "otherAccount", "unavailable"].contains(page.screen!) else { throw AssistError.denied }
                if ["login", "guard"].contains(page.screen ?? "") {
                    guard let url = page.pageURL, BrowserPagePolicy.isLoginPage(url),
                          page.tabID != nil, page.documentID?.isEmpty == false else { throw AssistError.denied }
                }
                let state = autofillStates[id] ?? BrowserAutofillState()
                autofillStates[id] = state
                state.update(account: account, page: page)
                showAutofill(account: account, state: state)
                // A click is valid only while this exact account browser stays in front.
                if overlayAccountID == id, receiptOverlay.panel?.isVisible == true,
                   let executable = executables[id] ?? chromeExecutable,
                   let front = NSWorkspace.shared.frontmostApplication,
                   BrowserReceiptOverlay.matchesAccount(arguments: AccountBrowser.processArguments(pid: front.processIdentifier) ?? [],
                       profile: AccountBrowser.profileDirectory(root: profileRoot, accountID: id), executable: executable) {
                    result["command"] = state.takeCommand()
                }
            } else if request.action == "overlayResult" {
                guard request.accountID == id, request.accountName == account.login,
                      let commandID = request.commandID, let success = request.success else { throw AssistError.denied }
                autofillStates[id]?.complete(id: commandID, success: success)
            } else if request.action == "captureReceipts" {
                guard request.accountID == id, request.accountName == account.login else { throw AssistError.denied }
                var receipts: [[String: Any]] = []
                for receipt in model.browserCaptureReceipts[id] ?? [] {
                    let proposed = receipts + [receipt.json]
                    guard (try JSONSerialization.data(withJSONObject: proposed)).count < 48_000 else { break }
                    receipts = proposed
                }
                result["receipts"] = receipts
                if let notice = model.browserCaptureNotices[id] {
                    result["notice"] = ["message": notice.message, "successful": notice.successful]
                }
            } else if request.action == "prepareLogin" {
                guard request.accountID == id, request.accountName == account.login,
                      let token = request.launchToken else { throw AssistError.denied }
                try launchGrants.consume(token, accountID: id)
                result["fillToken"] = try automaticFillGrants.issue(accountID: id, lifetime: 120)
                result["expiresAt"] = Date().timeIntervalSince1970 * 1000 + 120_000
            } else if request.action != "context" {
                guard let page = request.pageURL, BrowserPagePolicy.isLoginPage(page),
                      request.accountID == id, request.accountName == account.login,
                      request.observedSteamID == nil || request.observedSteamID == "" || request.observedSteamID == account.steamID,
                      request.observedAccountName == nil || request.observedAccountName == "" ||
                        request.observedAccountName?.caseInsensitiveCompare(account.login) == .orderedSame else { throw AssistError.denied }
                if request.action == "login" || request.action == "autoLogin" {
                    guard !account.password.isEmpty else { throw AssistError.unavailable }
                    if request.action == "autoLogin" {
                        guard let token = request.launchToken else { throw AssistError.denied }
                        try automaticFillGrants.consume(token, accountID: id)
                    }
                    result["password"] = account.password
                } else if request.action == "guardCode" {
                    guard request.observedAccountName?.caseInsensitiveCompare(account.login) == .orderedSame,
                          let secret = account.guardSecrets?.sharedSecretData else { throw AssistError.denied }
                    let time = await SteamTime.shared.now()
                    guard model.unlocked, (try? credentialGrants.accountID(for: input.token)) == id,
                          model.accounts.first(where: { $0.id == id }) == account else { throw AssistError.denied }
                    let remaining = SteamGuard.secondsRemaining(at: time)
                    guard remaining > 3 else {
                        return BrowserHTTPResponse.json(["ok": false, "error": "The Guard code is about to change. Wait a few seconds, then click Autofill code again."]).body
                    }
                    result["code"] = SteamGuard.code(sharedSecret: secret, time: time)
                    result["expiresAt"] = Date().timeIntervalSince1970 * 1000 + Double(remaining) * 1000
                } else { throw AssistError.denied }
            }
            return BrowserHTTPResponse.json(result).body
        } catch {
            return BrowserHTTPResponse.json(["ok": false, "error": "Unlock Vault and reopen this account’s browser from Vault. Check that the Steam login belongs to this account."]).body
        }
    }
    private func handleRegistrationMessage(accountID id: UUID, action: String, requestedID: UUID?, page: String?,
        launchToken: String?, values: SteamRegistrationInput?, observedName: String?, steamID: String?) throws -> Data {
        guard let model, model.unlocked, let account = model.accounts.first(where: { $0.id == id }),
              !account.archived, let draft = account.steamRegistration, draft.pending,
              account.login.isEmpty, account.password.isEmpty, account.steamID == nil else { throw AssistError.denied }
        try requireBrowserRoute(accountID: id)
        if action == "prepareSignup" {
            guard requestedID == id, let launchToken else { throw AssistError.denied }
            try launchGrants.consume(launchToken, accountID: id)
            activeRegistrations.insert(id)
        } else {
            guard activeRegistrations.contains(id) else { throw AssistError.denied }
            if action == "captureReceipts" {
                guard requestedID == id else { throw AssistError.denied }
                return BrowserHTTPResponse.json(["ok": true, "accountID": id.uuidString, "accountName": "",
                    "displayName": account.displayName, "receipts": [], "notice": ["successful": false,
                    "message": model.browserCaptureNotices[id]?.message ?? "Signup capture is active. Review the encrypted draft in Vault."]]).body
            } else if action != "context" {
                guard requestedID == id, let page, BrowserPagePolicy.isSteamPage(page) else { throw AssistError.denied }
                if action == "signupCapture" {
                    guard SteamRegistrationPolicy.isSignupPage(page), let values else { throw AssistError.denied }
                    try model.captureSteamRegistration(accountID: id, input: values)
                    model.browserCaptureNotices.removeValue(forKey: id)
                } else if action == "signupComplete" {
                    guard let steamID else { throw AssistError.denied }
                    try model.finishSteamRegistration(accountID: id, observedName: observedName, steamID: steamID)
                    var reply: [String: Any] = ["ok": true, "complete": true]
                    // Saving the new login revoked every grant of this browser. Give it the
                    // capture grant a reopen from Vault would, so a details page opened right
                    // after signup is saved too. The signup itself is saved either way.
                    let target = BrowserAction.steam.url
                    if let created = model.accounts.first(where: { $0.id == id }), let steamID = created.steamID, let port = server.port,
                       var capture = try? captureGrant(for: created, steamID: steamID, target: target, port: port) {
                        capture["accountID"] = id.uuidString; capture["accountName"] = created.login
                        capture["targetUrl"] = target.absoluteString
                        reply["capture"] = capture
                    }
                    return BrowserHTTPResponse.json(reply).body
                } else if action != "signupContext" { throw AssistError.denied }
            }
        }
        // Never send draft credentials back to a content script or popup.
        return BrowserHTTPResponse.json(["ok": true, "accountID": id.uuidString, "accountName": "",
            "displayName": account.displayName, "signup": true, "hasPassword": false, "hasGuard": false,
            "expiresAt": Date().timeIntervalSince1970 * 1000 + BrowserCredentialGrants.lifetime * 1000]).body
    }
    // Legacy credential endpoints intentionally no longer exist.
    private func handle(_ request: BrowserHTTPRequest) -> BrowserHTTPResponse {
        if request.path == "/api/browser/capture" || request.path == "/api/browser/capture/status" { return handleCapture(request) }
        if request.method == "GET", request.path == "/browser/capture" {
            return BrowserHTTPResponse(headers: ["Content-Type": "text/html; charset=utf-8",
                "Content-Security-Policy": "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; frame-ancestors 'none'; base-uri 'none'"], body: Data(Self.bootstrapHTML.utf8))
        }
        return .json(["error": "Rejected"], status: 403)
    }
    private struct CaptureRequest: Decodable {
        let token: String
        let accountID: UUID
        let accountName: String
        let steamid64: String
        let observedSteamid64: String
        let targetUrl: String
        let pageUrl: String
        let detail: SteamDetail
        let value: String?
        let status: BrowserCaptureStatus?
        let redemptionConfirmed: Bool?
    }
    func handleCapture(_ request: BrowserHTTPRequest) -> BrowserHTTPResponse {
        guard let captureTokens, request.headers["origin"] == captureTokens.extensionOrigin else {
            return .json(["error": "Rejected"], status: 403)
        }
        let cors = ["Access-Control-Allow-Origin": captureTokens.extensionOrigin, "Vary": "Origin"]
        if request.method == "OPTIONS" {
            return BrowserHTTPResponse(status: 204, headers: cors.merging(["Access-Control-Allow-Methods": "POST", "Access-Control-Allow-Headers": "content-type", "Access-Control-Allow-Private-Network": "true"], uniquingKeysWith: { _, new in new }))
        }
        var response: BrowserHTTPResponse
        do {
            guard request.method == "POST", request.headers["content-type"]?.lowercased() == "application/json" else { throw AssistError.denied }
            let input = try JSONDecoder().decode(CaptureRequest.self, from: request.body)
            let binding = AssistBinding(accountID: input.accountID, accountName: input.accountName, steamID: input.steamid64, pageURL: input.targetUrl)
            let statusOnly = request.path.hasSuffix("/status")
            try captureTokens.validate(input.token, binding: binding, origin: request.headers["origin"] ?? "",
                                       observedSteamID: statusOnly ? input.steamid64 : input.observedSteamid64, page: input.pageUrl)
            guard let model, model.unlocked, let account = model.accounts.first(where: { $0.id == input.accountID }),
                  account.login == input.accountName, account.steamID == input.steamid64, !account.archived,
                  SteamCapturePolicy.allows(input.detail, on: input.pageUrl) else { throw AssistError.denied }
            try requireBrowserRoute(accountID: account.id)
            if statusOnly {
                guard let status = input.status else { throw AssistError.denied }
                try model.reportBrowserCaptureStatus(status, accountID: account.id, detail: input.detail, observedSteamID: input.observedSteamid64)
                response = .json(["ok": true])
            } else {
                guard let value = input.value else { throw AssistError.denied }
                let result = try model.captureSteamDetail(accountID: input.accountID, steamID: input.steamid64,
                                                          page: input.pageUrl, detail: input.detail, value: value,
                                                          redemptionConfirmed: input.redemptionConfirmed == true)
                response = .json(["ok": true, "outcome": result.outcome.rawValue])
            }
        } catch {
            let message = error is SteamWebError ? error.localizedDescription : "Auto-save is unavailable. Unlock Vault and reopen this account’s page from Vault."
            response = .json(["error": message], status: error is SteamWebError ? 503 : 403)
        }
        response.headers.merge(cors, uniquingKeysWith: { _, new in new })
        return response
    }
    private static let bootstrapHTML = #"""
    <!doctype html><html><head><meta charset="utf-8"><meta name="referrer" content="no-referrer"><title>Vault · Steam browser</title>
    <style>body{background:#191b1f;color:#eee;font:15px system-ui;max-width:520px;margin:12vh auto;padding:24px}h1{font-size:24px}p{color:#aeb6c1;line-height:1.6}button{background:#1678ee;color:white;border:0;border-radius:8px;padding:12px 18px;cursor:pointer}</style></head>
    <body><h1>Opening your Steam account…</h1><p id="status">Connecting your account’s autofill and autosave.</p><button id="continue" hidden>Continue without autofill or autosave</button>
    <script>(()=>{const status=document.getElementById('status');const button=document.getElementById('continue');try{const payload=JSON.parse(decodeURIComponent(location.hash.slice(1)));history.replaceState(null,'',location.pathname);
    const target=new URL(payload.targetUrl);const passwords=payload.purpose==='passwords'&&target.href==='chrome://password-manager/passwords';const backpack=['https://backpack.tf','https://next.backpack.tf'].includes(target.origin)&&/^\/account\/api-access\/?$/.test(target.pathname)&&!target.search&&!target.hash;if((!passwords&&!backpack&&!['https://steamcommunity.com','https://store.steampowered.com'].includes(target.origin))||target.username||target.password)throw Error('Invalid destination');if(passwords){status.textContent='Opening Chrome Password Manager…';button.textContent='Open Chrome and enter chrome://password-manager/passwords';}
    const fail=()=>{if(passwords){status.textContent='The Vault extension is not ready. Enter chrome://password-manager/passwords in this tab’s address bar to open Chrome’s password manager. Restart the account browser after updating the extension.';button.hidden=true;return;}status.textContent='The Vault extension is not ready. Close the account browser and reopen it from Vault after updating. Use Chrome for Testing for automatic setup, or load Vault’s extension from chrome://extensions in this account profile, then reopen the browser from Vault.';button.hidden=payload.purpose==='signup';button.onclick=()=>location.replace(target.href)};
    const deadline=Math.min(payload.expiresAt,Date.now()+12000);
    const branded=()=>!payload.brand||!navigator.userAgentData||navigator.userAgentData.brands.some(entry=>entry.brand==='Google Chrome');
    const go=()=>{const until=Date.now()+3000;const wait=()=>{if(branded()||Date.now()>=until)location.replace(target.href);else setTimeout(wait,25)};wait()};
    let loginReady=false;
    const attempt=()=>{if(Date.now()>=deadline){fail();return;}if(!globalThis.chrome?.runtime?.sendMessage){setTimeout(attempt,250);return;}
    if(payload.purpose==='signup'){chrome.runtime.sendMessage(payload.extensionId,{type:'VAULT_PREPARE_SIGNUP',...payload},response=>{if(!chrome.runtime.lastError&&response?.ok){go();return;}setTimeout(attempt,250)});return;}
    if(payload.launchToken&&!loginReady){chrome.runtime.sendMessage(payload.extensionId,{type:'VAULT_PREPARE_LOGIN',...payload},response=>{if(!chrome.runtime.lastError&&response?.ok)loginReady=true;setTimeout(attempt,loginReady?0:250)});return;}
    if(payload.purpose==='login'){if(loginReady)go();else fail();return;}
    chrome.runtime.sendMessage(payload.extensionId,{type:passwords?'VAULT_OPEN_PASSWORDS':'VAULT_PREPARE',...payload},response=>{if(chrome.runtime.lastError||!response?.ok||(!passwords&&!response.captureReady)||response.protocolVersion!==2){setTimeout(attempt,250);return;}if(!passwords)go()});};attempt();
    }catch{status.textContent='This launch has expired. Reopen the account browser from Vault.'}})();</script></body></html>
    """#
}
