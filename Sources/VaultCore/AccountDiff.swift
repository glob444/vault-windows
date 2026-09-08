import Foundation

/// Summaries are safe to display without revealing passwords, notes, or Guard material.
public enum AccountDiff {
    public static func changedFields(from a: Account, to b: Account) -> [String] {
        differences(from: a, to: b).map(\.label)
    }

    public static func summary(from a: Account, to b: Account) -> String {
        differences(from: a, to: b).map(\.summary).joined(separator: "; ")
    }

    private static func differences(from a: Account, to b: Account) -> [(label: String, summary: String)] {
        var result: [(label: String, summary: String)] = []
        func changed(_ label: String, _ old: String, _ new: String) {
            if old != new { result.append((label, "\(label) changed from \(old.isEmpty ? "empty" : old) to \(new.isEmpty ? "empty" : new)")) }
        }
        changed("Display name", a.displayName, b.displayName)
        changed("Login", a.login, b.login)
        if a.password != b.password { result.append(("Password", "Password changed")) }
        changed("SteamID", a.steamID ?? "", b.steamID ?? "")
        if a.guardSecrets != b.guardSecrets { result.append(("Steam Guard", "Steam Guard changed")) }
        if a.steamGuardSetup != b.steamGuardSetup { result.append(("Steam Guard setup", "Steam Guard setup changed")) }
        if a.groupID != b.groupID { result.append(("Group", "Group changed")) }
        if a.archived != b.archived { result.append(("Archived", b.archived ? "Archived" : "Unarchived")) }
        if a.agentVisible != b.agentVisible { result.append(("Agent visibility", b.agentVisible ? "Agent access enabled" : "Agent access disabled")) }
        if a.cargoGrant != b.cargoGrant {
            let granted = b.cargoGrant != nil && b.cargoGrant?.revokedAt == nil
            let label = granted ? "Granted to Cargo" : "Revoked from Cargo"
            result.append((label, label))
        }
        if a.notes != b.notes { result.append(("Notes", "Notes changed")) }
        if a.steamRegistration != b.steamRegistration {
            result.append(("Steam signup", "Steam signup capture changed"))
        }
        if (a.steamDetailsOptions ?? SteamDetailsOptions()) != (b.steamDetailsOptions ?? SteamDetailsOptions()) {
            result.append(("Auto-save", "Steam detail auto-save settings changed"))
        }
        for old in a.fields {
            guard let new = b.fields.first(where: { $0.id == old.id }) else {
                result.append(("Field \(old.label)", "Field \(old.label) removed"))
                continue
            }
            guard old != new else { continue }
            let secret = old.kind == .secret || new.kind == .secret ||
                AccountImporter.kind(forLabel: old.label) == .secret || AccountImporter.kind(forLabel: new.label) == .secret
            let description: String
            if old.label != new.label { description = "Field \(old.label) renamed to \(new.label)" }
            else if old.value != new.value && !secret { description = "Field \(new.label) changed from \(old.value) to \(new.value)" }
            else { description = "Field \(new.label) changed" }
            result.append(("Field \(new.label)", description))
        }
        for new in b.fields where !a.fields.contains(where: { $0.id == new.id }) {
            result.append(("Field \(new.label)", "Field \(new.label) added"))
        }
        let added = b.attachments.filter { new in !a.attachments.contains { $0.id == new.id } }.count
        let removed = a.attachments.filter { old in !b.attachments.contains { $0.id == old.id } }.count
        let relabelled = b.attachments.filter { new in a.attachments.contains { $0.id == new.id && $0.label != new.label } }.count
        let changed = b.attachments.filter { new in a.attachments.contains {
            $0.id == new.id && ($0.filename != new.filename || $0.byteCount != new.byteCount)
        } }.count
        var attachmentChanges: [String] = []
        for (count, action) in [(added, "added"), (removed, "removed"), (relabelled, "relabelled"), (changed, "changed")] where count > 0 {
            attachmentChanges.append("\(count) attachment\(count == 1 ? "" : "s") \(action)")
        }
        if !attachmentChanges.isEmpty { result.append(("Attachments", attachmentChanges.joined(separator: "; "))) }
        return result
    }
}
