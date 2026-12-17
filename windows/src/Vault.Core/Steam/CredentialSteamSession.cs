using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vault.Core;

// Port of Sources/VaultCore/CredentialSteamSession.swift.
//
// As in CredentialBytes.cs: description becomes ToString(), the empty Mirror becomes a debugger view without
// members, deinit becomes a finalizer plus Dispose(). Temporary CredentialBytes that Swift leaves to ARC (and so
// erases at once when they go out of scope) are erased explicitly here, because a finalizer runs later.

public sealed class CredentialSteamError : Exception, IEquatable<CredentialSteamError>
{
    public enum Case { InvalidInput, BadResponse, SessionExpired, Rejected, Http }

    public Case Kind { get; }
    /// <summary>The number of <c>.http(code)</c>; 0 otherwise.</summary>
    public int Code { get; }

    private CredentialSteamError(Case kind, int code = 0) { Kind = kind; Code = code; }

    public static CredentialSteamError InvalidInput => new(Case.InvalidInput);
    public static CredentialSteamError BadResponse => new(Case.BadResponse);
    public static CredentialSteamError SessionExpired => new(Case.SessionExpired);
    public static CredentialSteamError Rejected => new(Case.Rejected);
    public static CredentialSteamError Http(int code) => new(Case.Http, code);

    public override string Message => Kind switch
    {
        Case.InvalidInput => "Invalid Steam session input.",
        Case.BadResponse => "Unexpected reply from Steam.",
        Case.SessionExpired => "The Steam session expired. Grant the account again in Vault.",
        Case.Rejected => "Steam refused the confirmation.",
        _ => string.Create(CultureInfo.InvariantCulture, $"Steam returned HTTP {Code}."),
    };

    public bool Equals(CredentialSteamError? other) => other is not null && other.Kind == Kind && other.Code == Code;
    public override bool Equals(object? obj) => Equals(obj as CredentialSteamError);
    public override int GetHashCode() => HashCode.Combine(Kind, Code);
    public static bool operator ==(CredentialSteamError? left, CredentialSteamError? right) => left is null ? right is null : left.Equals(right);
    public static bool operator !=(CredentialSteamError? left, CredentialSteamError? right) => !(left == right);
}

public static class CredentialJSONDecoderExtensions
{
    /// <summary>Swift's <c>decode(_:from: CredentialBytes)</c>: decodes an owned copy, which is erased afterwards.</summary>
    public static T Decode<T>(this CredentialJSONDecoder decoder, CredentialBytes from)
    {
        var owned = from.PinnedCopy();
        try { return decoder.Decode<T>(owned); }
        finally { CryptographicOperations.ZeroMemory(owned); }
    }
}

/// <summary>Percent encoding directly into an erasable buffer, including opaque binary values.</summary>
public static class CredentialForm
{
    public static CredentialBytes Encode(IReadOnlyList<(string Name, CredentialBytes Value)> items)
    {
        if (items.Count > 1024) throw CredentialSteamError.InvalidInput;
        var owned = items.Select(item => (item.Name, Value: item.Value.IndependentCopy())).ToList();
        try
        {
            var count = Math.Max(0, owned.Count - 1);
            foreach (var (name, value) in owned)
            {
                var nameBytes = Encoding.UTF8.GetBytes(name);
                if (name.Length == 0 || !nameBytes.All(b => Unreserved(b) || b == 91 || b == 93)
                    || nameBytes.Length > 256 || value.Count > 8 * 1024 * 1024)
                {
                    throw CredentialSteamError.InvalidInput;
                }
                count += nameBytes.Length + 1 + value.WithBytes(bytes =>
                {
                    var total = 0;
                    foreach (var b in bytes) total += Unreserved(b) ? 1 : 3;
                    return total;
                });
                if (count > 8 * 1024 * 1024) throw CredentialSteamError.InvalidInput;
            }
            var result = CredentialBytes.Allocate(count);
            try
            {
                var offset = 0;
                for (var index = 0; index < owned.Count; index++)
                {
                    var (name, value) = owned[index];
                    if (index > 0) { result[offset] = 38; offset += 1; }
                    foreach (var b in Encoding.UTF8.GetBytes(name)) { result[offset] = b; offset += 1; }
                    result[offset] = 61; offset += 1;
                    value.WithBytes(bytes =>
                    {
                        foreach (var b in bytes)
                        {
                            if (Unreserved(b)) { result[offset] = b; offset += 1; }
                            else { result[offset] = 37; result[offset + 1] = Hex[b >> 4]; result[offset + 2] = Hex[b & 15]; offset += 3; }
                        }
                    });
                }
                return new CredentialBytes(result);
            }
            finally { CryptographicOperations.ZeroMemory(result); }
        }
        finally { owned.ForEach(item => item.Value.Zeroize()); }
    }

    private static readonly byte[] Hex = [.. "0123456789ABCDEF"u8];

    private static bool Unreserved(byte b) => b is >= 65 and <= 90 or >= 97 and <= 122 or >= 48 and <= 57 or 45 or 46 or 95 or 126;
}

/// <summary>Cargo owns refresh tokens separately. This object holds only its current web cookies.</summary>
[DebuggerDisplay("<CredentialWebSession: redacted>")]
[DebuggerTypeProxy(typeof(RedactedDebugView))]
public sealed class CredentialWebSession : IDisposable
{
    public string SteamID { get; }
    private readonly Lock mutex = new();
    private bool erased;
    private CredentialBytes accessToken;
    private CredentialBytes csrf;

    public CredentialWebSession(string steamID, CredentialBytes accessToken, CredentialBytes? sessionID = null)
    {
        if (steamID.CharacterCount() != 17 || !Encoding.UTF8.GetBytes(steamID).All(b => b is >= 48 and <= 57) || SwiftNumber.ParseUInt64(steamID) is null)
        {
            GC.SuppressFinalize(this);
            throw CredentialSteamError.InvalidInput;
        }
        SteamID = steamID; this.accessToken = accessToken.IndependentCopy();
        csrf = sessionID?.IndependentCopy() ?? NewSessionID();
        if (!ValidCookie(this.accessToken) || !ValidCookie(csrf))
        {
            // Swift releases, and so erases, the copies of an initializer that throws.
            Zeroize();
            GC.SuppressFinalize(this);
            throw CredentialSteamError.InvalidInput;
        }
    }

    public static CredentialBytes NewSessionID()
    {
        ReadOnlySpan<byte> hex = "0123456789abcdef"u8;
        var random = CredentialBytes.Allocate(12);
        var encoded = CredentialBytes.Allocate(24);
        try
        {
            RandomNumberGenerator.Fill(random);
            for (var index = 0; index < random.Length; index++)
            {
                encoded[index * 2] = hex[random[index] >> 4]; encoded[index * 2 + 1] = hex[random[index] & 15];
            }
            return new CredentialBytes(encoded);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(random);
            CryptographicOperations.ZeroMemory(encoded);
        }
    }

    public CredentialBytes SessionID()
    {
        lock (mutex)
        {
            if (erased) throw CredentialHTTPError.Erased;
            return csrf.IndependentCopy();
        }
    }

    public void ReplaceAccessToken(CredentialBytes token)
    {
        var owned = token.IndependentCopy();
        lock (mutex)
        {
            if (erased || !ValidCookie(owned)) { owned.Zeroize(); throw CredentialSteamError.InvalidInput; }
            accessToken.Zeroize(); accessToken = owned;
        }
    }

    public void ReplaceSessionID(CredentialBytes value)
    {
        var owned = value.IndependentCopy();
        lock (mutex)
        {
            if (erased || !ValidCookie(owned)) { owned.Zeroize(); throw CredentialSteamError.InvalidInput; }
            csrf.Zeroize(); csrf = owned;
        }
    }

    public CredentialBytes CookieHeader(bool mobile)
    {
        lock (mutex)
        {
            if (erased) throw CredentialHTTPError.Erased;
            var suffix = (mobile ? "; mobileClient=android; mobileClientVersion=777777 3.6.4" : "") + "; Steam_Language=english";
            List<CredentialBytes> literals =
            [
                new(Encoding.UTF8.GetBytes("steamLoginSecure=" + SteamID + "%7C%7C")), new("; sessionid="u8), new(Encoding.UTF8.GetBytes(suffix)),
            ];
            try { return CredentialBytesExtensions.Joined([literals[0], accessToken, literals[1], csrf, literals[2]]); }
            finally { literals.ForEach(literal => literal.Zeroize()); }
        }
    }

    internal static bool ValidCookie(CredentialBytes bytes) => bytes.WithBytes(span =>
        !span.IsEmpty && span.Length <= 32768
        && !span.ContainsAnyExcept(CookieBytes));

    private static readonly System.Buffers.SearchValues<byte> CookieBytes =
        System.Buffers.SearchValues.Create("0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz-._"u8);

    public void Zeroize()
    {
        lock (mutex)
        {
            erased = true;
            // Null only when the constructor threw before assigning them (the finalizer still runs).
            accessToken?.Zeroize(); csrf?.Zeroize();
        }
    }

    /// <summary>Swift's <c>deinit</c>, deterministically.</summary>
    public void Dispose()
    {
        Zeroize();
        GC.SuppressFinalize(this);
    }

    ~CredentialWebSession() => Zeroize();

    public override string ToString() => "<CredentialWebSession: redacted>";
}

public sealed partial class SteamAuth
{
    private sealed record CredentialEnvelope
    {
        [JsonPropertyName("response")] public required CredentialEnvelopeResponse Response { get; init; }
    }

    private sealed record CredentialEnvelopeResponse
    {
        [JsonPropertyName("access_token")] public CredentialBytes? AccessToken { get; init; }
    }

    /// <summary>Same mobile-token minting endpoint and renewal_type=0 as Vault's existing API.</summary>
    public static async Task<CredentialBytes> RefreshAccessTokenAsync(CredentialBytes refreshToken, string steamID,
        SteamConnection? connection = null, CancellationToken cancellationToken = default)
    {
        if (refreshToken.Count <= 0 || refreshToken.Count > 32768 || steamID.CharacterCount() != 17
            || !Encoding.UTF8.GetBytes(steamID).All(b => b is >= 48 and <= 57))
        {
            throw CredentialSteamError.InvalidInput;
        }
        var route = connection ?? SteamConnection.Blocked;
        var steamIDBytes = new CredentialBytes(Encoding.UTF8.GetBytes(steamID));
        var renewal = new CredentialBytes([48]);
        CredentialBytes body;
        try { body = CredentialForm.Encode([("refresh_token", refreshToken), ("steamid", steamIDBytes), ("renewal_type", renewal)]); }
        finally { steamIDBytes.Zeroize(); renewal.Zeroize(); }
        try
        {
            var contentType = new CredentialBytes("application/x-www-form-urlencoded"u8);
            var userAgent = new CredentialBytes(Encoding.UTF8.GetBytes(SteamHTTP.MobileUA));
            CredentialHTTPRequest request;
            try
            {
                request = new CredentialHTTPRequest(new Uri(Base + "GenerateAccessTokenForApp/v1/"), method: "POST",
                    headers: [new("Content-Type", contentType), new("User-Agent", userAgent)], body: body);
            }
            finally { contentType.Zeroize(); userAgent.Zeroize(); }
            try
            {
                var response = await route.SendAsync(request, cancellationToken).ConfigureAwait(false);
                try
                {
                    if (response.StatusCode is not (>= 200 and < 300)) throw CredentialSteamError.Http(response.StatusCode);
                    CredentialBytes? token;
                    // `try?`: every decoding failure reads as "no token".
                    try { token = new CredentialJSONDecoder(maximumBytes: 128 * 1024).Decode<CredentialEnvelope>(response.Body).Response.AccessToken; }
                    catch (Exception error) when (error is CredentialJSONError or JsonException) { token = null; }
                    if (token is null || !CredentialWebSession.ValidCookie(token))
                    {
                        token?.Zeroize();
                        throw CredentialSteamError.SessionExpired;
                    }
                    return token;
                }
                finally { response.Zeroize(); }
            }
            finally { request.Zeroize(); }
        }
        finally { body.Zeroize(); }
    }
}
