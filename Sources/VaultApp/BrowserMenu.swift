import SwiftUI
import VaultCore

struct BrowserMenu: View {
    @EnvironmentObject var model: VaultModel
    let account: Account

    var body: some View {
        Menu {
            CreateSteamAccountButton()
            if account.steamRegistration?.pending == true {
                Button("Open / reconnect signup") {
                    Task { await model.browser.resumeSteamRegistration(accountID: account.id); showErrorIfNeeded() }
                }
            }
            Divider()
            if model.proxyProtected(account.id) {
                Text("Uses this account’s saved proxy")
            }
            ForEach(BrowserAction.allCases) { action in
                Button(action.title) {
                    model.selectedID = account.id
                    Task {
                        model.errorMessage = nil
                        await model.browser.open(accountID: account.id, action: action)
                        showErrorIfNeeded()
                    }
                }
            }
            Divider()
            Button("Chrome passwords") {
                Task { await model.browser.openPasswordManager(accountID: account.id); showErrorIfNeeded() }
            }
            Button("Close account browser") { model.errorMessage = nil; model.browser.close(accountID: account.id); showErrorIfNeeded() }
            Button("Check browser status") {
                model.browser.refreshStatus(accountID: account.id)
                model.statusMessage = model.browserRunning.contains(account.id) ? "Browser running for \(account.displayName)" : "Browser closed for \(account.displayName)"
            }
            Divider()
            Button("Choose Chrome…") { model.browser.chooseChrome() }
            Button("Show Vault browser extension") { model.errorMessage = nil; model.browser.revealExtension(); showErrorIfNeeded() }
        } label: {
            Label("Open in browser", systemImage: "globe")
        }
        .disabled(!model.unlocked)
        .help("Open a new tab in \(account.displayName)’s Chrome profile")
    }
    private func showErrorIfNeeded() {
        guard let error = model.errorMessage else { return }
        let alert = NSAlert()
        alert.messageText = "Account browser"
        alert.informativeText = error
        alert.addButton(withTitle: "OK")
        alert.runModal()
        model.errorMessage = nil
    }
}
