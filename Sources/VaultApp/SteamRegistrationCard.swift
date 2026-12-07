import SwiftUI
import VaultCore

struct CreateSteamAccountButton: View {
    @EnvironmentObject var model: VaultModel
    var body: some View {
        Button("Create Steam account") {
            Task { await model.browser.createSteamAccount() }
        }
        .disabled(!model.unlocked)
        .help("Open a fresh Chrome profile and automatically save the Steam signup details in Vault")
    }
}

struct SteamRegistrationCard: View {
    @EnvironmentObject var model: VaultModel
    let accountID: UUID
    @State private var showPassword = false

    var body: some View {
        if let account = model.accounts.first(where: { $0.id == accountID }), let draft = account.steamRegistration {
            VStack(alignment: .leading, spacing: 10) {
                Label(draft.pending ? "Create Steam account" : "Steam signup saved",
                      systemImage: draft.pending ? "person.badge.plus" : "checkmark.circle.fill")
                    .font(.ui(13, .semibold))
                if draft.pending {
                    Text("Complete signup in Chrome, including email verification. Vault saves your email, country, login and password here as you enter them.")
                        .font(.ui(11)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
                    savedRow("Email", value: draft.email)
                    savedRow("Country", value: draft.country)
                    if !draft.parentalEmail.isEmpty { savedRow("Parental email", value: draft.parentalEmail) }
                    savedRow("Login", value: draft.login)
                    HStack {
                        Text("Password").frame(width: 88, alignment: .leading).foregroundStyle(.secondary)
                        Text(draft.password.isEmpty ? (account.password.isEmpty ? "Waiting for entry" : "Using Account information password")
                             : showPassword ? draft.password : "••••••••")
                            .textSelection(.enabled).frame(maxWidth: .infinity, alignment: .leading)
                        Button(showPassword ? "Hide" : "Show") { showPassword.toggle() }.disabled(draft.password.isEmpty)
                        Button("Copy") { model.copyText(draft.password) }.disabled(draft.password.isEmpty)
                    }.font(.ui(11)).buttonStyle(.link)
                    if let date = draft.savedAt {
                        Text("Saved in encrypted Vault · \(date.formatted(date: .omitted, time: .standard))")
                            .font(.ui(10)).foregroundStyle(.green)
                    }
                    if draft.submitted {
                        Text("Signup submitted. Waiting for Steam to sign in with the matching account.")
                            .font(.ui(11)).foregroundStyle(.secondary)
                    }
                    if let notice = model.browserCaptureNotices[accountID], !notice.successful {
                        Text(notice.message).font(.ui(11)).foregroundStyle(.orange)
                            .fixedSize(horizontal: false, vertical: true)
                    }
                    HStack {
                        Button("Open / reconnect signup") { Task { await model.browser.resumeSteamRegistration(accountID: accountID) } }
                        Button("Stop capture") { model.browser.close(accountID: accountID) }
                    }.font(.ui(11))
                    SteamGuardSetupButton(account: account).buttonStyle(.borderedProminent)
                    Text("Finished creating the account? Add SDA saves these details and starts Steam Guard setup with them.")
                        .font(.ui(11)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
                    Button("Keep captured details as an account") {
                        do { try model.finishSteamRegistration(accountID: accountID) }
                        catch { model.errorMessage = error.localizedDescription }
                    }.font(.ui(11)).disabled(account.signupCredentials.login.isEmpty || account.signupCredentials.password.isEmpty)
                    Text("Keeping details ends capture without verifying Steam signup. Saved drafts remain available if you close Chrome or lock Vault.")
                        .font(.ui(10)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
                } else {
                    Text(draft.verified ? "Steam signed in with the matching account. Login, password, email, country and SteamID64 are saved below."
                         : "Captured details are saved below. Steam signup has not been verified.")
                        .font(.ui(11)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
                }
            }
            .padding(12)
            .background(Color.blue.opacity(0.06), in: RoundedRectangle(cornerRadius: 10))
            .onChange(of: model.unlocked) { _, unlocked in if !unlocked { showPassword = false } }
        }
    }

    private func savedRow(_ label: String, value: String) -> some View {
        HStack {
            Text(label).frame(width: 88, alignment: .leading).foregroundStyle(.secondary)
            Text(value.isEmpty ? "Waiting for entry" : value).textSelection(.enabled)
                .frame(maxWidth: .infinity, alignment: .leading)
            Button("Copy") { model.copyText(value) }.disabled(value.isEmpty).buttonStyle(.link)
        }.font(.ui(11))
    }
}
