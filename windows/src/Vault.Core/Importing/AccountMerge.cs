namespace Vault.Core;

// Port of Sources/VaultCore/AccountMerge.swift.

/// <summary>Gap-filling imports never replace credentials or fields that are already set.</summary>
public static class AccountMerge
{
    /// <summary>
    /// Swift's <c>fill(_ account: inout Account, ...)</c>, which is <c>@discardableResult</c>: write
    /// <c>_ = AccountMerge.Fill(ref account, ...)</c> when the result is not needed. <paramref name="account"/>
    /// is replaced only when something changed, and then gets a new <c>UpdatedAt</c>.
    /// </summary>
    public static bool Fill(ref Account account, ImportedAccount imported, IEnumerable<Attachment>? attachments = null)
    {
        if (!(imported.Login.Length == 0 || AccountImporter.SameIgnoringCase(imported.Login, account.Login))) return false;
        if (account.SteamID is { } existingID && imported.SteamID is { } importedID && existingID != importedID) return false;
        var original = account;
        var updated = account;
        if (updated.Password.Length == 0 && imported.Password is { } password) updated = updated with { Password = password };
        if (updated.SteamID is null) updated = updated with { SteamID = imported.SteamID };
        if (updated.GuardSecrets is null)
        {
            updated = updated with { GuardSecrets = imported.GuardSecrets };
        }
        else if (imported.GuardSecrets is { } guardSecrets && updated.GuardSecrets.MaFileJSON is null)
        {
            // A raw maFile must describe the same Guard material, or exporting
            // it would silently replace the account's existing credentials.
            guardSecrets = guardSecrets with { MaFileJSON = null };
            if (guardSecrets == updated.GuardSecrets) updated = updated with { GuardSecrets = updated.GuardSecrets with { MaFileJSON = imported.MaFileJSON } };
        }
        // As in Swift's `for ... where !account.fields.contains(...)`, each test sees the fields appended before it.
        var fields = updated.Fields;
        foreach (var field in imported.Fields)
        {
            if (!AccountImporter.HasEquivalentField(fields, field.Label, field.Value)) fields = fields.Add(field);
        }
        var accountAttachments = updated.Attachments;
        foreach (var attachment in attachments ?? [])
        {
            if (!accountAttachments.Any(existing => existing.Filename == attachment.Filename && existing.ByteCount == attachment.ByteCount))
            {
                accountAttachments = accountAttachments.Add(attachment);
            }
        }
        updated = updated with { Fields = fields, Attachments = accountAttachments };
        if (updated == original) return false;
        account = updated with { UpdatedAt = DateTimeOffset.UtcNow };
        return true;
    }

    /// <summary>
    /// A partially useful file must stay in the inbox if any parsed values
    /// could not be retained. A successful fill alone does not guarantee this.
    /// </summary>
    public static bool ContainsValues(ImportedAccount imported, Account account)
    {
        if (imported.Password is { } password && password != account.Password) return false;
        if (imported.SteamID is { } steamID && steamID != account.SteamID) return false;
        if (imported.SharedSecret is { } sharedSecret && sharedSecret != account.GuardSecrets?.SharedSecret) return false;
        if (imported.IdentitySecret is { } identitySecret && identitySecret != account.GuardSecrets?.IdentitySecret) return false;
        if (imported.RevocationCode is { } revocationCode && revocationCode != account.GuardSecrets?.RevocationCode) return false;
        if (imported.DeviceID is { } deviceID && deviceID != account.GuardSecrets?.DeviceID) return false;
        if (imported.MaFileJSON is { } maFileJSON && maFileJSON != account.GuardSecrets?.MaFileJSON) return false;
        return imported.Fields.All(field =>
            account.Fields.Any(existing => AccountImporter.SameIgnoringCase(existing.Label, field.Label) && existing.Value == field.Value));
    }
}
