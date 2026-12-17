using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Vault.Core;

// Port of Sources/VaultCore/SteamWebSession.swift, except `enum SteamHTTP`, which lives in
// Network/SteamHTTP.cs because it needs SteamConnection.

/// <summary>Tokens for one Steam account's web session, stored inside the encrypted vault.</summary>
public sealed record WebSession
{
    [JsonPropertyName("steamID")] public required string SteamID { get; init; }
    [JsonPropertyName("accessToken")] public required string AccessToken { get; init; }
    [JsonPropertyName("refreshToken")] public required string RefreshToken { get; init; }
    [JsonPropertyName("sessionID")] public string SessionID { get; init; } = NewSessionID();
    [JsonPropertyName("accessTokenSetAt")] public DateTimeOffset AccessTokenSetAt { get; init; } = DateTimeOffset.UtcNow;
    [JsonPropertyName("signedInAt")] public DateTimeOffset SignedInAt { get; init; } = DateTimeOffset.UtcNow;

    public static string NewSessionID() => SwiftString.Hex(RandomNumberGenerator.GetBytes(12));

    [JsonIgnore] public DateTimeOffset? RefreshTokenExpiry => JWT.Expiry(RefreshToken);
    [JsonIgnore] public bool RefreshTokenExpired => (RefreshTokenExpiry ?? SwiftDate.DistantPast) < DateTimeOffset.UtcNow;
    /// <summary>Expired, or expiring within a day.</summary>
    [JsonIgnore] public bool RefreshTokenAboutToExpire => (RefreshTokenExpiry ?? SwiftDate.DistantPast) < DateTimeOffset.UtcNow.AddSeconds(24 * 3600);
    [JsonIgnore]
    public bool AccessTokenStale
    {
        get
        {
            if (JWT.Expiry(AccessToken) is { } expiry && expiry < DateTimeOffset.UtcNow.AddSeconds(60)) return true;
            return (DateTimeOffset.UtcNow - AccessTokenSetAt).TotalSeconds > 10 * 60;
        }
    }

    /// <summary>Cookie header for steamcommunity.com, the way the mobile app sends it.</summary>
    [JsonIgnore] public string CookieHeader => CookieHeaderFor(mobile: true);

    /// <summary>
    /// Website trade endpoints require cookies without mobile-client flags.
    /// Existing authenticator callers retain the mobile variant above.
    /// (Swift overloads <c>cookieHeader</c> as a property and a method; C# cannot.)
    /// </summary>
    public string CookieHeaderFor(bool mobile)
    {
        var client = mobile ? "; mobileClient=android; mobileClientVersion=777777 3.6.4" : "";
        return $"steamLoginSecure={SteamID}%7C%7C{AccessToken}; sessionid={SessionID}{client}; Steam_Language=english";
    }
}

public static class JWT
{
    public static JsonObject? Payload(string token)
    {
        var parts = token.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return null;
        var b64 = parts[1].Replace('-', '+').Replace('_', '/');
        while (b64.Length % 4 != 0) b64 += "=";
        return SwiftBase64.Decode(b64) is { } data ? VaultJson.ParseObject(data) : null;
    }

    /// <summary>Decode claims without converting an entire credential buffer to a string.</summary>
    public static JsonObject? Payload(ReadOnlySpan<byte> token)
    {
        var first = token.IndexOf((byte)'.');
        if (first <= 0) return null;
        var rest = token[(first + 1)..];
        var second = rest.IndexOf((byte)'.');
        if (second <= 0 || second == rest.Length - 1 || rest[(second + 1)..].Contains((byte)'.')) return null;
        var middle = rest[..second];
        var encoded = new byte[(middle.Length + 3) / 4 * 4];
        try
        {
            for (var i = 0; i < middle.Length; i++) encoded[i] = middle[i] == (byte)'-' ? (byte)'+' : middle[i] == (byte)'_' ? (byte)'/' : middle[i];
            encoded.AsSpan(middle.Length).Fill((byte)'=');
            if (SwiftBase64.Decode(encoded) is not { } decoded) return null;
            try { return VaultJson.ParseObject(decoded); }
            finally { CryptographicOperations.ZeroMemory(decoded); }
        }
        finally { CryptographicOperations.ZeroMemory(encoded); }
    }

    public static DateTimeOffset? Expiry(string token)
    {
        // `exp as? NSNumber` accepts JSON numbers and booleans.
        if (Payload(token)?["exp"] is not JsonValue exp) return null;
        return exp.GetValueKind() switch
        {
            JsonValueKind.Number => SwiftDate.FromUnixSeconds(double.Parse(exp.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture)),
            JsonValueKind.True => SwiftDate.FromUnixSeconds(1),
            JsonValueKind.False => SwiftDate.FromUnixSeconds(0),
            _ => null,
        };
    }

    public static string? Subject(string token) =>
        Payload(token)?["sub"] is JsonValue sub && sub.GetValueKind() == JsonValueKind.String ? sub.GetValue<string>() : null;
}

public sealed class SteamWebError : Exception, IEquatable<SteamWebError>
{
    public enum Case
    {
        Http, Eresult, BadResponse, InvalidPassword, GuardCodeRejected, NeedsEmailCode, TimedOut, NotSignedIn, SessionExpired, Steam,
    }

    public Case Kind { get; }
    /// <summary>The number of <c>.http(code)</c> or <c>.eresult(code, _)</c>; 0 otherwise.</summary>
    public int Code { get; }
    /// <summary>The text of <c>.eresult(_, message)</c>, <c>.needsEmailCode(mail)</c> or <c>.steam(message)</c>; null otherwise.</summary>
    public string? Text { get; }

    private SteamWebError(Case kind, int code = 0, string? text = null) { Kind = kind; Code = code; Text = text; }

    public static SteamWebError Http(int code) => new(Case.Http, code);
    public static SteamWebError Eresult(int result, string? message) => new(Case.Eresult, result, message);
    public static SteamWebError BadResponse => new(Case.BadResponse);
    public static SteamWebError InvalidPassword => new(Case.InvalidPassword);
    public static SteamWebError GuardCodeRejected => new(Case.GuardCodeRejected);
    public static SteamWebError NeedsEmailCode(string? mail) => new(Case.NeedsEmailCode, text: mail);
    public static SteamWebError TimedOut => new(Case.TimedOut);
    public static SteamWebError NotSignedIn => new(Case.NotSignedIn);
    public static SteamWebError SessionExpired => new(Case.SessionExpired);
    public static SteamWebError Steam(string message) => new(Case.Steam, text: message);

    public override string Message => Kind switch
    {
        Case.Http => string.Create(CultureInfo.InvariantCulture, $"Steam returned HTTP {Code}."),
        Case.Eresult => Text is { } message
            ? string.Create(CultureInfo.InvariantCulture, $"Steam error {Code}: {message}")
            : string.Create(CultureInfo.InvariantCulture, $"Steam error {Code}."),
        Case.BadResponse => "Unexpected reply from Steam.",
        Case.InvalidPassword => "Steam rejected the password.",
        Case.GuardCodeRejected => "Steam rejected the Guard code. Check the clock or the shared secret.",
        Case.NeedsEmailCode => $"This account uses email Steam Guard ({Text ?? "hidden"}); Vault only handles mobile authenticators.",
        Case.TimedOut => "Steam did not finish the sign-in in time.",
        Case.NotSignedIn => "Not signed in to Steam for this account.",
        Case.SessionExpired => "The Steam session expired. Sign in again.",
        _ => Text ?? "",
    };

    public bool Equals(SteamWebError? other) => other is not null && other.Kind == Kind && other.Code == Code && other.Text == Text;
    public override bool Equals(object? obj) => Equals(obj as SteamWebError);
    public override int GetHashCode() => HashCode.Combine(Kind, Code, Text);
    public static bool operator ==(SteamWebError? left, SteamWebError? right) => left is null ? right is null : left.Equals(right);
    public static bool operator !=(SteamWebError? left, SteamWebError? right) => !(left == right);
}
