import SwiftUI
import AppKit
import VaultCore

struct SteamGuardSetupButton: View {
    @EnvironmentObject var model: VaultModel
    let account: Account
    private var canStart: Bool {
        let login = account.steamRegistration?.pending == true ? account.steamRegistration?.login ?? "" : account.login
        let password = account.steamRegistration?.pending == true ? account.steamRegistration?.password ?? "" : account.password
        return BrowserPagePolicy.validAccountName(login) && !password.isEmpty && !account.archived && account.guardSecrets == nil
    }
    var body: some View {
        Button(account.steamGuardSetup == nil ? "Add SDA / Steam Guard" : "Resume SDA setup") {
            model.guardSetup.start(accountID: account.id)
        }
        .disabled(!model.unlocked || !canStart || model.guardSetupPresentation != nil)
        .help("Use the saved login and password to set up Steam Guard here. Steam may ask for email or SMS verification.")
    }
}

struct SteamGuardSetupView: View {
    @EnvironmentObject var model: VaultModel
    @ObservedObject var service: SteamGuardSetupService
    let accountID: UUID
    @State private var code = ""
    @State private var phone = ""
    @State private var country = ""
    @State private var revealRecovery = true
    @State private var recoveryConfirmation = ""
    @State private var backupError: String?

    private var canActivate: Bool {
        !code.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty && service.recoverySaveVerified &&
        recoveryConfirmation.trimmingCharacters(in: .whitespacesAndNewlines).uppercased() == service.recoveryCode.uppercased() &&
        (!service.requiresExternalBackup || service.backupURL != nil)
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 16) {
            Label("Add SDA / Steam Guard", systemImage: "lock.shield").font(.ui(18, .semibold))
            if !service.accountName.isEmpty { Text(service.accountName).font(.ui(12)).foregroundStyle(.secondary) }
            Text(service.message).font(.ui(13)).fixedSize(horizontal: false, vertical: true)
            if !service.recoveryCode.isEmpty {
                VStack(alignment: .leading, spacing: 10) {
                    Text("Revocation / recovery code").font(.ui(12, .semibold))
                    HStack {
                        Text(revealRecovery ? service.recoveryCode : "••••••••")
                            .font(.system(.title3, design: .monospaced)).textSelection(.enabled)
                        Spacer()
                        Button(revealRecovery ? "Hide" : "Show") { revealRecovery.toggle() }
                        Button("Copy") { model.copyText(service.recoveryCode) }
                    }.buttonStyle(.link)
                    if service.recoverySaveVerified {
                        Label(service.requiresExternalBackup ? "Read back from the temporary test vault" : "Saved and read back from encrypted Vault",
                              systemImage: "checkmark.circle.fill").font(.ui(10)).foregroundStyle(.green)
                    }
                    if service.step == .activation {
                        Button(service.backupURL == nil ? "Save maFile backup…" : "Save another maFile backup…") { saveBackup() }
                        if let url = service.backupURL {
                            Text("Backup saved and verified · \(url.lastPathComponent)").font(.ui(10)).foregroundStyle(.green)
                        } else {
                            Text(service.requiresExternalBackup
                                 ? "Vault Test resets on quit. Save a maFile backup before activating."
                                 : "Keep a separate copy of this code. A maFile backup also saves your authenticator secrets.")
                                .font(.ui(11)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
                        }
                        if let backupError { Text(backupError).font(.ui(11)).foregroundStyle(.red).fixedSize(horizontal: false, vertical: true) }
                    }
                }.padding(12).background(Color.blue.opacity(0.07), in: RoundedRectangle(cornerRadius: 8))
            }
            switch service.step {
            case .working:
                ProgressView().controlSize(.small)
            case .loginCode, .phoneCode:
                TextField("Verification code", text: $code)
                    .textFieldStyle(.roundedBorder).onSubmit { if !code.isEmpty { submitCode() } }
                Button("Continue") { submitCode() }
                    .buttonStyle(.borderedProminent).disabled(code.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
                    .keyboardShortcut(.defaultAction)
            case .activation:
                VStack(alignment: .leading, spacing: 6) {
                    Text("Confirm the revocation code you saved").font(.ui(11))
                    TextField("Re-enter your revocation code", text: $recoveryConfirmation).textFieldStyle(.roundedBorder)
                    Text("Steam activation code (email or SMS)").font(.ui(11)).padding(.top, 6)
                    TextField("Activation code from Steam", text: $code).textFieldStyle(.roundedBorder)
                        .onSubmit { if canActivate { submitCode() } }
                }
                Button("Activate Steam Guard") { submitCode() }.buttonStyle(.borderedProminent)
                    .disabled(!canActivate).keyboardShortcut(.defaultAction)
            case .phone:
                TextField("Phone number, e.g. +905551234567", text: $phone).textFieldStyle(.roundedBorder)
                TextField("Country, e.g. TR", text: $country).textFieldStyle(.roundedBorder).frame(width: 150)
                Button("Add phone number") { service.submit(phone, country: country) }
                    .buttonStyle(.borderedProminent).disabled(phone.isEmpty || country.count != 2)
            case .phoneEmail:
                Button("I confirmed the email link") { service.submit() }.buttonStyle(.borderedProminent)
            case .failed:
                Button("Retry setup") { service.start(accountID: accountID) }.buttonStyle(.borderedProminent)
                Text("Any pending authenticator material stays encrypted in this account. Retrying resumes activation when those secrets have been saved.")
                    .font(.ui(11)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
            case .done:
                Label("Steam Guard active", systemImage: "checkmark.circle.fill").foregroundStyle(.green)
            }
            Divider()
            HStack {
                Text(service.step == .done ? "Your revocation code is also available in Account information." : "Steam Guard activates only when you press Activate Steam Guard.")
                    .font(.ui(10)).foregroundStyle(.secondary)
                Spacer()
                Button(service.step == .done ? "Done" : "Close") { service.close() }.keyboardShortcut(.cancelAction)
            }
        }
        .padding(24).frame(width: 430)
        .onAppear { country = service.country }
        .onChange(of: service.country) { _, value in if country.isEmpty { country = value } }
        .onChange(of: service.step) { _, next in
            code = ""; recoveryConfirmation = ""
            if next == .activation { revealRecovery = true }
        }
        .onDisappear { service.close() }
    }
    private func submitCode() {
        let value = code, confirmation = recoveryConfirmation
        code = ""; recoveryConfirmation = ""
        service.submit(value, revocationCode: confirmation)
    }
    private func saveBackup() {
        let panel = NSSavePanel()
        panel.nameFieldStringValue = "\(service.accountName).maFile"
        panel.message = "This backup contains your Steam authenticator secrets and revocation code. Keep it somewhere private."
        guard panel.runModal() == .OK, let url = panel.url else { return }
        do { try service.saveBackup(to: url); backupError = nil }
        catch { backupError = error.localizedDescription }
    }
}
