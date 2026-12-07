import Foundation
import CryptoKit
import VaultCore

extension VaultModel {
    /// The production app has no passwordless launch option. Only the separately
    /// identified debug app uses its own persistent store and login-Keychain key.
    static func forApplication() -> VaultModel {
        guard Bundle.main.bundleIdentifier == "local.vault.testing" else { return VaultModel() }
        #if DEBUG
        let arguments = ProcessInfo.processInfo.arguments
        if arguments.contains("--disposable") || arguments.contains("--test-seed") || arguments.contains("--demo-sections") {
            return disposableTestVault()
        }
        return persistentTestVault()
        #else
        fatalError("The test app requires a debug build.")
        #endif
    }

    #if DEBUG
    private static func persistentTestVault() -> VaultModel {
        let storage = TestVaultStorage(root: TestVaultStorage.defaultRoot)
        var preferences = VaultPreferences.load()
        preferences.keepInDock = true
        let profiles = storage.store.directory.appendingPathComponent("Browser/Profiles").path + "/"
        let preflight: () throws -> Void = {
            if try AccountBrowser.processes().contains(where: { process in
                process.arguments.contains { $0.hasPrefix("--user-data-dir=" + profiles) }
            }) { throw VaultRecoveryError.busy }
        }
        let model: VaultModel
        do {
            let opened = try storage.open()
            model = VaultModel(store: storage.store, key: opened.key, document: opened.document,
                               accountsDirectory: storage.accountsDirectory, history: opened.history, preferences: preferences,
                               authenticate: VaultSecurity.authenticate, recoveryKeys: TestVaultKeychain.recoveryKeys, recoveryPreflight: preflight)
            model.selectedID = model.filteredAccounts.first?.id
            model.statusMessage = "Saved test workspace · Accounts stay here across restarts."
        } catch {
            // Stay locked, using only test paths. An error must never fall back
            // to the real Vault or a fresh disposable workspace.
            model = VaultModel(store: storage.store, key: nil, document: nil,
                               accountsDirectory: storage.accountsDirectory, preferences: preferences,
                               authenticate: VaultSecurity.authenticate, recoveryKeys: TestVaultKeychain.recoveryKeys, recoveryPreflight: preflight)
            model.errorMessage = "Could not open Vault Test. \(error.localizedDescription) Choose Recover or reset to continue."
        }
        model.showDetails = true
        model.startTestSession()
        return model
    }

    private struct TestSeed: Decodable {
        var login: String
        var password: String
        var steamID: String
        var sharedSecret: String
        var fields: [Field]?
    }

    private static func disposableTestVault() -> VaultModel {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("vault-test-" + UUID().uuidString, isDirectory: true)
        let store = VaultStore(directory: root.appendingPathComponent("Store", isDirectory: true))
        let key = SymmetricKey(size: .bits256)
        var document = VaultDocument()
        var seedFailed = false
        let arguments = ProcessInfo.processInfo.arguments
        if let index = arguments.firstIndex(of: "--test-seed"), index + 1 < arguments.count {
            let url = URL(fileURLWithPath: arguments[index + 1])
            do {
                let attributes = try FileManager.default.attributesOfItem(atPath: url.path)
                guard attributes[.type] as? FileAttributeType == .typeRegular,
                      (attributes[.posixPermissions] as? NSNumber)?.intValue == 0o600,
                      (attributes[.size] as? NSNumber)?.intValue ?? Int.max < 65536,
                      url.resolvingSymlinksInPath().path.hasPrefix(FileManager.default.temporaryDirectory.resolvingSymlinksInPath().path + "/") else {
                    throw CocoaError(.fileReadNoPermission)
                }
                defer { try? FileManager.default.removeItem(at: url) }
                let seed = try JSONDecoder().decode(TestSeed.self, from: Data(contentsOf: url))
                guard BrowserPagePolicy.validAccountName(seed.login), BrowserPagePolicy.validSteamID(seed.steamID),
                      Data(base64Encoded: seed.sharedSecret)?.isEmpty == false else { throw CocoaError(.fileReadCorruptFile) }
                var account = Account(displayName: "Browser test", login: seed.login, password: seed.password, steamID: seed.steamID,
                                      guardSecrets: GuardSecrets(sharedSecret: seed.sharedSecret, identitySecret: ""))
                if let fields = seed.fields {
                    guard fields.count <= 100, fields.allSatisfy({ $0.label.count <= 200 && $0.value.count <= 1000 }) else { throw CocoaError(.fileReadCorruptFile) }
                    account.fields = fields
                }
                var options = SteamDetailsOptions()
                options.enabled = true
                account.steamDetailsOptions = options
                document.accounts = [account]
            } catch { seedFailed = true }
        }
        if arguments.contains("--demo-sections") { document.accounts += demoSectionAccounts(groups: document.groups) }
        var preferences = VaultPreferences()
        preferences.keepInDock = true
        preferences.copyCodeOnClick = false
        let model = VaultModel(store: store, key: key, document: document,
                               accountsDirectory: root.appendingPathComponent("Accounts", isDirectory: true), preferences: preferences)
        do {
            try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
            try store.save(document, key: key)
        } catch { model.errorMessage = "Could not create the disposable test workspace." }
        model.selectedID = document.accounts.first?.id
        model.showDetails = true
        model.statusMessage = seedFailed ? "Test seed could not be loaded. The test vault is empty." : "Disposable passwordless test vault. Your real Vault is not connected."
        model.startTestSession(disposable: true)
        return model
    }
    /// Generated placeholder accounts spread over the default groups, for checking the grouped sidebar.
    private static func demoSectionAccounts(groups: [VaultCore.Group]) -> [Account] {
        let layout: [(group: Int?, count: Int)] = [(0, 5), (1, 3), (2, 2), (nil, 2)]
        var accounts: [Account] = []
        for (group, count) in layout {
            for _ in 0..<count {
                let n = accounts.count + 1
                let secret = Data((0..<20).map { _ in UInt8.random(in: .min ... .max) }).base64EncodedString()
                accounts.append(Account(displayName: String(format: "Account %02d", n), login: String(format: "demo%02d", n),
                                        steamID: String(76561198000000100 + n),
                                        guardSecrets: GuardSecrets(sharedSecret: secret, identitySecret: ""),
                                        groupID: group.flatMap { $0 < groups.count ? groups[$0].id : nil },
                                        createdAt: Date().addingTimeInterval(Double(-n) * 86_400)))
            }
        }
        return accounts
    }
    #endif
}
