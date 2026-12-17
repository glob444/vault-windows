using System.Globalization;

namespace Vault.Core;

// Port of Sources/VaultCore/AccountDiff.swift.

/// <summary>Summaries are safe to display without revealing passwords, notes, or Guard material.</summary>
public static class AccountDiff
{
    public static List<string> ChangedFields(Account a, Account b) =>
        Differences(a, b).Select(difference => difference.Label).ToList();

    public static string Summary(Account a, Account b) =>
        string.Join("; ", Differences(a, b).Select(difference => difference.Summary));

    private static List<(string Label, string Summary)> Differences(Account a, Account b)
    {
        var result = new List<(string Label, string Summary)>();
        void Changed(string label, string old, string @new)
        {
            if (old != @new) result.Add((label, $"{label} changed from {(old.Length == 0 ? "empty" : old)} to {(@new.Length == 0 ? "empty" : @new)}"));
        }
        Changed("Display name", a.DisplayName, b.DisplayName);
        Changed("Login", a.Login, b.Login);
        if (a.Password != b.Password) result.Add(("Password", "Password changed"));
        Changed("SteamID", a.SteamID ?? "", b.SteamID ?? "");
        if (a.GuardSecrets != b.GuardSecrets) result.Add(("Steam Guard", "Steam Guard changed"));
        if (a.SteamGuardSetup != b.SteamGuardSetup) result.Add(("Steam Guard setup", "Steam Guard setup changed"));
        if (a.GroupID != b.GroupID) result.Add(("Group", "Group changed"));
        if (a.Archived != b.Archived) result.Add(("Archived", b.Archived ? "Archived" : "Unarchived"));
        if (a.AgentVisible != b.AgentVisible) result.Add(("Agent visibility", b.AgentVisible ? "Agent access enabled" : "Agent access disabled"));
        if (a.CargoGrant != b.CargoGrant)
        {
            var granted = b.CargoGrant is not null && b.CargoGrant.RevokedAt is null;
            var label = granted ? "Granted to Cargo" : "Revoked from Cargo";
            result.Add((label, label));
        }
        if (a.Notes != b.Notes) result.Add(("Notes", "Notes changed"));
        if (a.SteamRegistration != b.SteamRegistration)
        {
            result.Add(("Steam signup", "Steam signup capture changed"));
        }
        if ((a.SteamDetailsOptions ?? new SteamDetailsOptions()) != (b.SteamDetailsOptions ?? new SteamDetailsOptions()))
        {
            result.Add(("Auto-save", "Steam detail auto-save settings changed"));
        }
        foreach (var old in a.Fields)
        {
            var @new = b.Fields.FirstOrDefault(field => field.Id == old.Id);
            if (@new is null)
            {
                result.Add(($"Field {old.Label}", $"Field {old.Label} removed"));
                continue;
            }
            if (old == @new) continue;
            var secret = old.Kind == FieldKind.Secret || @new.Kind == FieldKind.Secret ||
                AccountImporter.Kind(old.Label) == FieldKind.Secret || AccountImporter.Kind(@new.Label) == FieldKind.Secret;
            string description;
            if (old.Label != @new.Label) description = $"Field {old.Label} renamed to {@new.Label}";
            else if (old.Value != @new.Value && !secret) description = $"Field {@new.Label} changed from {old.Value} to {@new.Value}";
            else description = $"Field {@new.Label} changed";
            result.Add(($"Field {@new.Label}", description));
        }
        foreach (var @new in b.Fields)
        {
            if (!a.Fields.Any(field => field.Id == @new.Id)) result.Add(($"Field {@new.Label}", $"Field {@new.Label} added"));
        }
        var added = b.Attachments.Count(@new => !a.Attachments.Any(old => old.Id == @new.Id));
        var removed = a.Attachments.Count(old => !b.Attachments.Any(@new => @new.Id == old.Id));
        var relabelled = b.Attachments.Count(@new => a.Attachments.Any(old => old.Id == @new.Id && old.Label != @new.Label));
        var changed = b.Attachments.Count(@new => a.Attachments.Any(old =>
            old.Id == @new.Id && (old.Filename != @new.Filename || old.ByteCount != @new.ByteCount)));
        var attachmentChanges = new List<string>();
        foreach (var (count, action) in new[] { (added, "added"), (removed, "removed"), (relabelled, "relabelled"), (changed, "changed") })
        {
            if (count > 0) attachmentChanges.Add(string.Create(CultureInfo.InvariantCulture, $"{count} attachment{(count == 1 ? "" : "s")} {action}"));
        }
        if (attachmentChanges.Count != 0) result.Add(("Attachments", string.Join("; ", attachmentChanges)));
        return result;
    }
}
