import SwiftUI
import VaultCore

/// The one browser action most people need: open Steam's login page in this
/// account's browser, where Vault fills the login.
struct BrowserLoginButton: View {
    @EnvironmentObject var model: VaultModel
    let account: Account
    var prominent = false

    var body: some View {
        let button = Button {
            model.selectedID = account.id
            Task {
                model.errorMessage = nil
                await model.browser.open(accountID: account.id, action: .login)
                BrowserMenu.showErrorIfNeeded(model)
            }
        } label: {
            Label("Log in in browser", systemImage: "person.crop.circle.badge.checkmark")
        }
        .disabled(!model.unlocked)
        .help("Open Steam login in \(account.displayName)’s Chrome profile. Vault fills the login.")
        if prominent { button.buttonStyle(.borderedProminent) } else { button }
    }
}

/// Every other browser page and browser tool, kept out of the way.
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
            ForEach(BrowserAction.allCases.filter { $0 != .login }) { action in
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
            Label("Misc", systemImage: "ellipsis.circle")
        }
        .disabled(!model.unlocked)
        .help("Other pages and browser tools for \(account.displayName)’s Chrome profile")
    }
    private func showErrorIfNeeded() { Self.showErrorIfNeeded(model) }
    @MainActor static func showErrorIfNeeded(_ model: VaultModel) {
        guard let error = model.errorMessage else { return }
        let alert = NSAlert()
        alert.messageText = "Account browser"
        alert.informativeText = error
        alert.addButton(withTitle: "OK")
        alert.runModal()
        model.errorMessage = nil
    }
}
