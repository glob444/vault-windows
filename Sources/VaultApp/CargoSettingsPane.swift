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
                if service.allowsTestDestination {
                    Picker("Destination", selection: Binding(get: { service.selectedDestination }, set: { service.selectDestination($0) })) {
                        ForEach(CargoDestination.allCases, id: \.self) { destination in
                            Text(destination.displayName).tag(destination)
                        }
                    }.disabled(service.hasActiveJobs)
                    Text("Confirm the selected app’s fingerprint below to change the grant destination. Existing grants stay at their recorded destination until re-granted or revoked.")
                        .font(.caption).foregroundStyle(.secondary)
                }
                if let fingerprint = service.signerFingerprint {
                    publicFingerprint("Vault’s fingerprint", fingerprint)
                    Button("Publish signing key") { service.createSigningKey() }.disabled(service.hasActiveJobs)
                } else {
                    Button("Create signing key") { service.createSigningKey() }
                }
                if let fingerprint = service.pinnedFingerprint { publicFingerprint("Pinned \(service.pinnedDestination.displayName) fingerprint", fingerprint) }
                Button(service.pinnedFingerprint == nil ? "Pin \(service.selectedDestination.displayName)’s key…" : "Re-pair with \(service.selectedDestination.displayName)…") { service.preparePin() }
                    .disabled(service.signerFingerprint == nil || service.hasActiveJobs)
                if let candidate = service.candidate {
                    Divider()
                    Text("Compare this fingerprint with the one shown in \(service.candidateDestination?.displayName ?? "Cargo")’s Access screen.")
                    Text(candidate.displayFingerprint).font(.system(.body, design: .monospaced)).textSelection(.enabled)
                    HStack {
                        Button("Cancel") { service.cancelPin() }
                        Button("Matches \(service.candidateDestination?.displayName ?? "Cargo")") { service.confirmPin() }.buttonStyle(.borderedProminent)
                    }
                }
                Divider()
                Text("Handoff folder").font(.headline)
                Text(service.selectedHandoff.directory.path).font(.caption).textSelection(.enabled)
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
        Button(ids.count > 1 ? "Grant selected accounts to \(service.pinnedDestination.displayName)" : grantTitle) { service.grant(ids) }
            .disabled(!service.isUnlocked || ids.contains(where: { service.busy.contains($0) }))
        Button(ids.count > 1 ? "Revoke selected accounts from Cargo" : "Revoke from Cargo") { service.revoke(ids) }
            .disabled(!service.isUnlocked)
    }
    private var grantTitle: String {
        model.accounts.first(where: { $0.id == ids.first })?.cargoGrant == nil ? "Grant to \(service.pinnedDestination.displayName)" : "Grant again to \(service.pinnedDestination.displayName)"
    }
}

struct CargoAccountStatus: View {
    @ObservedObject var service: CargoGrantService
    let account: Account
    var body: some View {
        VStack(alignment: .leading, spacing: 4) {
            if let grant = account.cargoGrant {
                if grant.revokedAt != nil { Text("\(grant.destination.displayName) access revoked") }
                else if grant.tokenExpiresAt.timeIntervalSinceNow < 30 * 24 * 3600 { Text("\(grant.destination.displayName) · re-grant soon").foregroundStyle(.orange) }
                else { Text("Granted to \(grant.destination.displayName)") }
            }
            if let message = service.messages[account.id] { Text(message).foregroundStyle(.secondary) }
        }.font(.caption)
    }
}
