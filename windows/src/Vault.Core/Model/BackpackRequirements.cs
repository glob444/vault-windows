namespace Vault.Core;

// Port of Sources/VaultCore/BackpackRequirements.swift.

/// <summary>Local readiness only: saved credentials have not yet been verified by Steam.</summary>
public sealed record BackpackRequirements
{
    public ValueList<string> Available { get; private set; } = ValueList<string>.Empty;
    public ValueList<string> Missing { get; private set; } = ValueList<string>.Empty;
    public ValueList<string> Invalid { get; private set; } = ValueList<string>.Empty;

    public bool Ready => Missing.IsEmpty && Invalid.IsEmpty;

    public string IssueSummary => string.Join(" ", new[]
    {
        Missing.IsEmpty ? null : $"Missing: {string.Join(", ", Missing)}.",
        Invalid.IsEmpty ? null : $"Invalid: {string.Join(", ", Invalid)}.",
    }.OfType<string>());

    public string AvailableSummary => Available.IsEmpty ? "No required account details saved." : $"Available: {string.Join(", ", Available)}.";

    public BackpackRequirements(Account account, bool helperAvailable = true)
    {
        Check("Login", missing: account.Login.TrimmingWhitespaceAndNewlines().Length == 0,
              valid: BrowserPagePolicy.ValidAccountName(account.Login));
        Check("Password", missing: account.Password.Length == 0, valid: true);
        var steamID = account.SteamID ?? "";
        Check("SteamID64", missing: steamID.TrimmingWhitespaceAndNewlines().Length == 0,
              valid: BrowserPagePolicy.ValidSteamID(steamID));
        var secret = account.GuardSecrets?.SharedSecret ?? "";
        Check("Steam Guard", missing: secret.TrimmingWhitespaceAndNewlines().Length == 0,
              valid: account.GuardSecrets?.SharedSecretData is { Length: > 0 });
        if (!helperAvailable) Missing = Missing.Add("TF2 connection helper");
    }

    private void Check(string name, bool missing, bool valid)
    {
        if (missing) Missing = Missing.Add(name);
        else if (!valid) Invalid = Invalid.Add(name);
        else Available = Available.Add(name);
    }
}
