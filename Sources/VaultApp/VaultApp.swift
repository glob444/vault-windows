import SwiftUI

@main
struct VaultApp: App {
    @NSApplicationDelegateAdaptor(VaultAppDelegate.self) private var appDelegate
    @StateObject private var model = VaultModel.forApplication()

    init() {
        // A second copy of Vault shows the running one's main window and quits
        // here, before it creates a vault model of its own.
        SingleInstance.handOffIfAlreadyRunning()
    }

    private var isTestApp: Bool { Bundle.main.bundleIdentifier == "local.vault.testing" }

    private var mainWindow: some Scene {
        Window(isTestApp ? (model.usesDisposableStorage ? "Vault Test · Disposable workspace" : "Vault Test · Saved workspace") : "Vault", id: "main") {
            MainWindowView().environmentObject(model)
        }
        .windowResizability(.contentSize)
        .handlesExternalEvents(matching: ["main"])
    }

    var body: some Scene {
        // First scene, so launching Vault opens the main window, not only the
        // menu bar icon. `open vault://main` also brings it up (used by scripts).
        mainWindow
        MenuBarExtra("Vault", systemImage: "lock.shield") {
            PopoverView().environmentObject(model)
        }
        .menuBarExtraStyle(.window)

        Settings {
            VaultSettingsView().environmentObject(model)
        }

        WindowGroup("Confirmations", id: "confirmations", for: UUID.self) { $accountID in
            if let accountID {
                AccountConfirmationsWindow(accountID: accountID).environmentObject(model)
            }
        }
        .windowResizability(.contentSize)
        .windowStyle(.titleBar)
    }
}
