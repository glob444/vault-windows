using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Vault.Core;

// Port of Sources/VaultCore/LoginAssistTokens.swift.

public enum AssistPurpose { Bind, Login, GuardCode }

public sealed record AssistBinding(Guid AccountID, string AccountName, string SteamID, string PageURL);

public sealed record AssistGrant
{
    internal AssistGrant(AssistBinding binding, double expiresAt) { Binding = binding; ExpiresAt = expiresAt; }

    public AssistBinding Binding { get; }
    /// <summary>On the token store's clock (seconds of system uptime unless a clock was injected).</summary>
    public double ExpiresAt { get; }
}

public sealed class AssistError : Exception, IEquatable<AssistError>
{
    public enum Case { Denied, InvalidConfiguration, Unavailable }

    public Case Kind { get; }

    private AssistError(Case kind) => Kind = kind;

    public static AssistError Denied => new(Case.Denied);
    public static AssistError InvalidConfiguration => new(Case.InvalidConfiguration);
    public static AssistError Unavailable => new(Case.Unavailable);

    /// <summary>Swift's <c>errorDescription</c>.</summary>
    public override string Message => Kind switch
    {
        Case.Denied => "Login assistance expired or was rejected. Reopen this account’s browser from Vault.",
        Case.InvalidConfiguration => "This account needs a valid Steam login name and SteamID64 for login assistance.",
        _ => "Unlock Vault and save this account’s password and Steam Guard details first.",
    };

    public bool Equals(AssistError? other) => other is not null && other.Kind == Kind;
    public override bool Equals(object? obj) => Equals(obj as AssistError);
    public override int GetHashCode() => Kind.GetHashCode();
    public static bool operator ==(AssistError? left, AssistError? right) => left is null ? right is null : left.Equals(right);
    public static bool operator !=(AssistError? left, AssistError? right) => !(left == right);
}

/// <summary>
/// The pieces the three browser token stores share, written once: the extension-ID check, the random pepper and
/// tokens, the peppered digest, and the default clock.
/// </summary>
internal static partial class AssistTokenSupport
{
    /// <summary>
    /// Swift's default clock, <c>ProcessInfo.processInfo.systemUptime</c>: monotonic seconds, so changing the
    /// system clock cannot extend a grant. (Windows' tick count keeps counting while the PC sleeps, where macOS
    /// uptime pauses; a grant therefore never outlives its lifetime in wall time either.)
    /// </summary>
    public static double SystemUptime() => Environment.TickCount64 / 1000.0;

    public static bool ValidExtensionID(string extensionID) => ExtensionID().IsMatch(extensionID);

    public static bool ValidTokenFormat(string token) => TokenFormat().IsMatch(token);

    /// <summary>
    /// 32 bytes from the system's secure generator. Swift throws <c>AssistError.unavailable</c> when
    /// <c>SecRandomCopyBytes</c> fails; <see cref="RandomNumberGenerator"/> has no failure result (it throws
    /// <see cref="CryptographicException"/> if the system generator is unusable), which is reported the same way.
    /// </summary>
    public static byte[] Random()
    {
        try { return RandomNumberGenerator.GetBytes(32); }
        catch (CryptographicException) { throw AssistError.Unavailable; }
    }

    /// <summary>32 random bytes as unpadded base64url: always 43 characters.</summary>
    public static string NewToken() => Convert.ToBase64String(Random()).Replace('+', '-').Replace('/', '_').Replace("=", "", StringComparison.Ordinal);

    /// <summary>SHA-256 of pepper + UTF-8 token, as a dictionary key. Only these digests are retained, never tokens.</summary>
    public static string Digest(byte[] pepper, string token)
    {
        var utf8 = Encoding.UTF8.GetBytes(token);
        var message = new byte[pepper.Length + utf8.Length];
        pepper.CopyTo(message, 0);
        utf8.CopyTo(message, pepper.Length);
        return Convert.ToHexString(SHA256.HashData(message));
    }

    // `\z`, not `$`: see BrowserPagePolicy for why a trailing newline is refused.
    [GeneratedRegex(@"^[a-p]{32}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ExtensionID();

    [GeneratedRegex(@"^[A-Za-z0-9_-]{43}\z", RegexOptions.CultureInvariant)]
    private static partial Regex TokenFormat();
}

/// <summary>
/// Main-actor callers serialize all reads. Only peppered hashes are retained;
/// recognized tokens are burned BEFORE checking any caller-supplied binding.
/// <para>Swift relies on its callers running on the main actor. Here a lock makes every call atomic as well,
/// so the store stays correct if a caller on another thread reaches it.</para>
/// </summary>
public sealed class LoginAssistTokens
{
    private sealed record Record(AssistBinding Binding, AssistPurpose Purpose, double ExpiresAt);

    private readonly Lock gate = new();
    private readonly Func<double> now;
    private readonly byte[] pepper;
    private Dictionary<string, Record> records = new(StringComparer.Ordinal);

    public string ExtensionOrigin { get; }
    public double Ttl { get; }

    /// <param name="now">Seconds on a monotonic clock; system uptime when null.</param>
    public LoginAssistTokens(string extensionID, double ttl = 120, Func<double>? now = null)
    {
        if (!AssistTokenSupport.ValidExtensionID(extensionID) || !(ttl >= 1 && ttl <= 300)) throw AssistError.InvalidConfiguration;
        ExtensionOrigin = "chrome-extension://" + extensionID;
        Ttl = ttl;
        this.now = now ?? AssistTokenSupport.SystemUptime;
        pepper = AssistTokenSupport.Random();
    }

    public int ActiveCount
    {
        get { lock (gate) return records.Count; }
    }

    public string Issue(AssistBinding binding, AssistPurpose purpose, double? expiresAt = null)
    {
        if (!BrowserPagePolicy.ValidAccountName(binding.AccountName) || !BrowserPagePolicy.ValidSteamID(binding.SteamID)
            || !BrowserPagePolicy.IsSteamPage(binding.PageURL)
            || !(purpose == AssistPurpose.Bind || BrowserPagePolicy.IsLoginPage(binding.PageURL)))
        {
            throw AssistError.InvalidConfiguration;
        }
        lock (gate)
        {
            var current = now();
            records = records.Where(pair => pair.Value.ExpiresAt > current).ToDictionary(StringComparer.Ordinal);
            if (records.Count >= 256) throw AssistError.Unavailable;
            var expiry = Math.Min(expiresAt ?? current + Ttl, current + Ttl);
            if (!(expiry > current)) throw AssistError.Denied;
            var token = AssistTokenSupport.NewToken();
            records[AssistTokenSupport.Digest(pepper, token)] = new Record(binding, purpose, expiry);
            return token;
        }
    }

    public AssistGrant Consume(string token, AssistBinding binding, AssistPurpose purpose, string origin, string? observedSteamID = null)
    {
        if (!AssistTokenSupport.ValidTokenFormat(token)) throw AssistError.Denied;
        lock (gate)
        {
            // Removed before anything else is checked: a recognized token is burned even when the call fails.
            if (!records.Remove(AssistTokenSupport.Digest(pepper, token), out var record)) throw AssistError.Denied;
            if (!(now() < record.ExpiresAt) || origin != ExtensionOrigin || binding != record.Binding || purpose != record.Purpose
                || !(observedSteamID is null || observedSteamID == binding.SteamID))
            {
                throw AssistError.Denied;
            }
            return new AssistGrant(record.Binding, record.ExpiresAt);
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
