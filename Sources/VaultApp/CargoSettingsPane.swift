import SwiftUI
import VaultCore

struct CargoSettingsPane: View {
    @ObservedObject var service: CargoGrantService
    var body: some View {
        VStack(alignment: .leading, spacing: 16) {
            if !service.isUnlocked {
                Text("Unlock Vault to pair with Cargo.").foregroundStyle(.secondary)
            } else {
                Text("Cargo uses only accounts you grant here. Revoke stops its access and keeps your accounts and history.").foregroundStyle(.secondary)
                if let fingerprint = service.signerFingerprint {
                    publicFingerprint("Vault’s fingerprint", fingerprint)
                    Button("Publish signing key") { service.createSigningKey() }.disabled(service.hasActiveJobs)
                } else {
                    Button("Create signing key") { service.createSigningKey() }
                }
                if let fingerprint = service.pinnedFingerprint { publicFingerprint("Pinned Cargo fingerprint", fingerprint) }
                Button(service.pinnedFingerprint == nil ? "Pin Cargo’s key…" : "Re-pair…") { service.preparePin() }
                    .disabled(service.signerFingerprint == nil || service.hasActiveJobs)
                if let candidate = service.candidate {
                    Divider()
                    Text("Compare this fingerprint with the one shown in Cargo’s Access screen.")
                    Text(candidate.displayFingerprint).font(.system(.body, design: .monospaced)).textSelection(.enabled)
                    HStack {
                        Button("Cancel") { service.cancelPin() }
                        Button("Matches Cargo") { service.confirmPin() }.buttonStyle(.borderedProminent)
                    }
                }
                Divider()
                Text("Handoff folder").font(.headline)
                Text(service.handoff.directory.path).font(.caption).textSelection(.enabled)
                Text("Vault writes encrypted grants here. Cargo only reads them.").font(.caption).foregroundStyle(.secondary)
                if let message = service.message { Text(message).foregroundStyle(.secondary) }
            }
        }
        .onAppear { service.reconcile() }
        .onDisappear { service.cancelPin() }
    }
    private func publicFingerprint(_ label: String, _ fingerprint: String) -> some View {
        VStack(alignment: .leading, spacing: 4) {
            Text(label).font(.headline)
            let characters = Array(fingerprint.prefix(32))
            Text(stride(from: 0, to: characters.count, by: 4).map { String(characters[$0..<min($0+4, characters.count)]) }.joined(separator: " "))
                .font(.system(.body, design: .monospaced)).textSelection(.enabled)
        }
    }
}

struct CargoAccountActions: View {
    @EnvironmentObject var model: VaultModel
    @ObservedObject var service: CargoGrantService
    let ids: [UUID]
    var body: some View {
        Button(ids.count > 1 ? "Grant selected accounts to Cargo" : grantTitle) { service.grant(ids) }
            .disabled(!service.isUnlocked || ids.contains(where: { service.busy.contains($0) }))
        Button(ids.count > 1 ? "Revoke selected accounts from Cargo" : "Revoke from Cargo") { service.revoke(ids) }
            .disabled(!service.isUnlocked)
    }
    private var grantTitle: String {
        model.accounts.first(where: { $0.id == ids.first })?.cargoGrant == nil ? "Grant to Cargo" : "Grant again"
    }
}

struct CargoAccountStatus: View {
    @ObservedObject var service: CargoGrantService
    let account: Account
    var body: some View {
        VStack(alignment: .leading, spacing: 4) {
            if let grant = account.cargoGrant {
                if grant.revokedAt != nil { Text("Cargo access revoked") }
                else if grant.tokenExpiresAt.timeIntervalSinceNow < 30 * 24 * 3600 { Text("Cargo · re-grant soon").foregroundStyle(.orange) }
                else { Text("Granted to Cargo") }
            }
            if let message = service.messages[account.id] { Text(message).foregroundStyle(.secondary) }
        }.font(.caption)
    }
}
