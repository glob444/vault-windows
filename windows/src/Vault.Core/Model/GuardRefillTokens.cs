namespace Vault.Core;

// Port of Sources/VaultCore/GuardRefillTokens.swift.

/// <summary>
/// A separate code-only grant for user-initiated retries in the launching tab.
/// First use binds the exact login URL; it never authorizes password reads.
/// <para>Swift relies on main-actor callers; a lock makes every call atomic here as well.</para>
/// </summary>
public sealed class GuardRefillTokens
{
    public const double Lifetime = 10 * 60;

    private sealed record Record(AssistBinding Binding, double ExpiresAt, string? LoginPage);

    private readonly Lock gate = new();
    private Dictionary<string, Record> records = new(StringComparer.Ordinal);
    private readonly byte[] pepper;
    private readonly Func<double> now;

    public string ExtensionOrigin { get; }

    /// <param name="now">Seconds on a monotonic clock; system uptime when null.</param>
    public GuardRefillTokens(string extensionID, Func<double>? now = null)
    {
        if (!AssistTokenSupport.ValidExtensionID(extensionID)) throw AssistError.InvalidConfiguration;
        ExtensionOrigin = "chrome-extension://" + extensionID;
        this.now = now ?? AssistTokenSupport.SystemUptime;
        pepper = AssistTokenSupport.Random();
    }

    public string Issue(AssistBinding binding)
    {
        if (!BrowserPagePolicy.ValidAccountName(binding.AccountName) || !BrowserPagePolicy.ValidSteamID(binding.SteamID)
            || !BrowserActionExtensions.IsLaunchPage(binding.PageURL))
        {
            throw AssistError.InvalidConfiguration;
        }
        lock (gate)
        {
            // Swift's filter closure reads the clock once per record.
            records = records.Where(pair => pair.Value.ExpiresAt > now()).ToDictionary(StringComparer.Ordinal);
            if (records.Count >= 256) throw AssistError.Unavailable;
            var token = AssistTokenSupport.NewToken();
            records[AssistTokenSupport.Digest(pepper, token)] = new Record(binding, now() + Lifetime, null);
            return token;
        }
    }

    public void Validate(string token, AssistBinding binding, string origin, string page, string? observedSteamID)
    {
        if (!AssistTokenSupport.ValidTokenFormat(token)) throw AssistError.Denied;
        var key = AssistTokenSupport.Digest(pepper, token);
        lock (gate)
        {
            if (!records.TryGetValue(key, out var record) || !(record.ExpiresAt > now()) || record.Binding != binding
                || origin != ExtensionOrigin || !BrowserPagePolicy.IsLoginPage(page)
                || !(observedSteamID is null || observedSteamID == binding.SteamID)
                || !(record.LoginPage is null || record.LoginPage == page))
            {
                throw AssistError.Denied;
            }
            records[key] = record with { LoginPage = page };
        }
    }

    public void Revoke(Guid accountID)
    {
        lock (gate) records = records.Where(pair => pair.Value.Binding.AccountID != accountID).ToDictionary(StringComparer.Ordinal);
    }

    public void RevokeAll()
    {
        lock (gate) records.Clear();
    }
}
