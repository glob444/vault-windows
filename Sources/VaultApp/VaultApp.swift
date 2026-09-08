import SwiftUI

@main
struct VaultApp: App {
    @StateObject private var model = VaultModel.forApplication()
    private var isTestApp: Bool { Bundle.main.bundleIdentifier == "local.vault.testing" }

    private var mainWindow: some Scene {
        Window(isTestApp ? (model.usesDisposableStorage ? "Vault Test · Disposable workspace" : "Vault Test · Saved workspace") : "Vault", id: "main") {
            MainWindowView().environmentObject(model)
        }
        .windowResizability(.contentSize)
        .handlesExternalEvents(matching: ["main"])
    }

    var body: some Scene {
        #if DEBUG
        // Debug builds open a visible window for UI testing.
        mainWindow
        #endif
        MenuBarExtra("Vault", systemImage: "lock.shield") {
            PopoverView().environmentObject(model)
        }
        .menuBarExtraStyle(.window)

        Settings {
            VaultSettingsView().environmentObject(model)
        }

        // `open vault://main` brings up the window (used by scripts and, later, the Manager).
        #if !DEBUG
        mainWindow
        #endif

        WindowGroup("Confirmations", id: "confirmations", for: UUID.self) { $accountID in
            if let accountID {
                AccountConfirmationsWindow(accountID: accountID).environmentObject(model)
            }
        }
        .windowResizability(.contentSize)
        .windowStyle(.titleBar)

    }
}
