using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vault.Core;

// Port of Sources/VaultCore/SteamAuth.swift.
//
// - Swift's `struct SteamAuth` is a service: a sealed class here. It is partial because CredentialSteamSession.cs
//   adds the byte-only refreshAccessToken, as the Swift file extends SteamAuth.
// - `enum RSA` is SteamRSA (System.Security.Cryptography.RSA owns the name). Swift hands the DER RSAPublicKey
//   it builds to SecKeyCreateWithData; here the same DER goes to RSA.ImportRSAPublicKey, and
//   SecKeyCreateEncryptedData(.rsaEncryptionPKCS1) is RSA.Encrypt with RSAEncryptionPadding.Pkcs1.
// - Swift's `Int` eresult is 64 bits; SteamWebError (Model) keeps an `int` code. A header value outside
//   Int32 is passed to onError unchanged and saturated only in the thrown SteamWebError.eresult.
// - `Task.sleep(nanoseconds: UInt64(interval * 1e9))` traps in Swift when Steam sends an interval too large for
//   UInt64 nanoseconds (or infinity); this port throws SteamWebError.badResponse there instead of crashing.

/// <summary>
/// Signs in to Steam the way the mobile app does (IAuthenticationService over
/// protobuf) using the login, password and a Guard code from the vault.
/// </summary>
public sealed partial class SteamAuth
{
    private readonly SteamConnection connection;
    private readonly Func<URLRequest, CancellationToken, Task<(byte[] Data, HTTPURLResponse Response)>> send;

    /// <summary>Swift's <c>init(connection: SteamConnection = .blocked)</c>: null is <see cref="SteamConnection.Blocked"/>.</summary>
    public SteamAuth(SteamConnection? connection = null)
    {
        var route = connection ?? SteamConnection.Blocked;
        this.connection = route;
        send = (request, cancellationToken) => SteamHTTP.SendAsync(request, route, cancellationToken);
    }

    internal SteamAuth(Func<URLRequest, CancellationToken, Task<(byte[] Data, HTTPURLResponse Response)>> send)
    {
        connection = SteamConnection.Blocked; this.send = send;
    }

    internal const string Base = "https://api.steampowered.com/IAuthenticationService/";
    internal const string MobileCookie = "mobileClient=android; mobileClientVersion=777777 3.10.3";

    public sealed record Tokens
    {
        public required string SteamID { get; init; }
        public required string AccessToken { get; init; }
        public required string RefreshToken { get; init; }
        public required string AccountName { get; init; }
    }

    /// <summary>
    /// Full credentials flow. <paramref name="code"/> is called when Steam asks for the device code
    /// and should return a fresh Guard code computed at Steam time.
    /// </summary>
    public Task<Tokens> SignInAsync(string accountName, string password, Func<CancellationToken, Task<string?>> code,
        CancellationToken cancellationToken = default) =>
        SignInAsync(accountName, password, emailCode: null, code, cancellationToken);

    /// <summary>
    /// Full credentials flow. <paramref name="code"/> is called when Steam asks for the device code
    /// and should return a fresh Guard code computed at Steam time.
    /// (Swift's <c>emailCode</c> defaults to nil before the trailing <c>code</c> closure; C# cannot put an optional
    /// parameter first, so the overload above stands for the default.)
    /// </summary>
    public async Task<Tokens> SignInAsync(string accountName, string password,
        Func<string?, CancellationToken, Task<string>>? emailCode,
        Func<CancellationToken, Task<string?>> code, CancellationToken cancellationToken = default)
    {
        var rsa = await RsaKeyAsync(accountName, cancellationToken).ConfigureAwait(false);
        var plaintext = Encoding.UTF8.GetBytes(password);
        byte[] encrypted;
        try { encrypted = SteamRSA.EncryptPKCS1(plaintext, modulusHex: rsa.Modulus, exponentHex: rsa.Exponent); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }

        var details = new ProtobufWriter();
        details.String(1, "Galaxy S25");
        details.Varint(2, 3);       // platform_type MobileApp
        details.Varint(3, unchecked((ulong)-500L));  // os_type AndroidUnknown (int32 -500)
        details.Varint(4, 528);     // gaming_device_type
        var begin = new ProtobufWriter();
        begin.String(2, accountName);
        begin.String(3, Convert.ToBase64String(encrypted));
        begin.Varint(4, rsa.Timestamp);
        begin.Bool(5, true);
        begin.Varint(7, 1);         // persistence Persistent
        begin.String(8, "Mobile");
        begin.Message(9, details);
        var started = await CallAsync("BeginAuthSessionViaCredentials", begin, r =>
        {
            switch (r)
            {
                case 5: throw SteamWebError.InvalidPassword;
                case 84 or 87: throw SteamWebError.Steam("Steam is rate limiting sign-ins for this account. Try again in a few minutes.");
                default: break;
            }
        }, cancellationToken).ConfigureAwait(false);
        if (started.UInt64(1) is not { } firstClientID || started.Data(2) is not { } requestID || started.UInt64(5) is not { } steamID)
        {
            throw SteamWebError.Steam(started.String(8) ?? "Steam did not start a sign-in session.");
        }
        var clientID = firstClientID;
        var interval = SwiftMath.Max(1.0, (double)(started.Float(3) ?? 5));
        var allowed = started.Messages(4).Select(message => message.UInt64(1)).OfType<ulong>().ToList();

        if (allowed.Contains(3UL))
        {
            if (await code(cancellationToken).ConfigureAwait(false) is not { } guardCode)
                throw SteamWebError.Steam("This account has no Guard secret in the vault.");
            var upd = new ProtobufWriter();
            upd.Varint(1, clientID);
            upd.Fixed64(2, steamID);
            upd.String(3, guardCode);
            upd.Varint(4, 3);       // code_type DeviceCode
            _ = await CallAsync("UpdateAuthSessionWithSteamGuardCode", upd, r =>
            {
                if (r == 88) throw SteamWebError.GuardCodeRejected;
            }, cancellationToken).ConfigureAwait(false);
        }
        else if (allowed.Contains(2UL))
        {
            var mail = started.Messages(4).FirstOrDefault(message => message.UInt64(1) == 2)?.String(2);
            await CompleteEmailChallengeAsync(clientID, steamID, mail, emailCode, cancellationToken).ConfigureAwait(false);
        }

        var deadline = DateTimeOffset.UtcNow.AddSeconds(90);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var poll = new ProtobufWriter();
            poll.Varint(1, clientID);
            poll.Bytes(2, requestID);
            var status = await CallAsync("PollAuthSessionStatus", poll, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (status.UInt64(1) is { } newID && newID != 0) clientID = newID;
            if (status.String(3) is { Length: > 0 } refresh)
            {
                var access = status.String(4) ?? "";
                if (access.Length == 0)
                {
                    access = await RefreshAccessTokenAsync(refreshToken: refresh, steamID: steamID.ToString(CultureInfo.InvariantCulture),
                        connection: connection, cancellationToken).ConfigureAwait(false);
                }
                return new Tokens
                {
                    SteamID = steamID.ToString(CultureInfo.InvariantCulture), AccessToken = access, RefreshToken = refresh,
                    AccountName = status.String(6) ?? accountName,
                };
            }
            await SleepAsync(interval, cancellationToken).ConfigureAwait(false);
        }
        throw SteamWebError.TimedOut;
    }

    /// <summary>
    /// <c>Task.sleep(nanoseconds: UInt64(interval * 1_000_000_000))</c>. Task.Delay waits at most about 49 days per
    /// call, so a longer wait is made of several. Where Swift's conversion traps, Steam's reply is refused.
    /// </summary>
    private static async Task SleepAsync(double interval, CancellationToken cancellationToken)
    {
        var nanoseconds = interval * 1_000_000_000;
        if (!(nanoseconds < 18_446_744_073_709_551_616.0)) throw SteamWebError.BadResponse;
        var remaining = TimeSpan.FromTicks((long)((ulong)nanoseconds / 100));
        var longest = TimeSpan.FromMilliseconds(uint.MaxValue - 1);
        do
        {
            var step = remaining < longest ? remaining : longest;
            await Task.Delay(step, cancellationToken).ConfigureAwait(false);
            remaining -= step;
        }
        while (remaining > TimeSpan.Zero);
    }

    private sealed record Envelope
    {
        [JsonPropertyName("response")] public required EnvelopeResponse Response { get; init; }
    }

    private sealed record EnvelopeResponse
    {
        [JsonPropertyName("access_token")] public string? AccessToken { get; init; }
    }

    /// <summary>Trades a refresh token for a fresh access token (form + JSON, as SDA does).</summary>
    public static async Task<string> RefreshAccessTokenAsync(string refreshToken, string steamID, SteamConnection? connection = null,
        CancellationToken cancellationToken = default)
    {
        var req = new URLRequest(Base + "GenerateAccessTokenForApp/v1/") { HttpMethod = "POST" };
        req.SetValue("application/x-www-form-urlencoded", forHTTPHeaderField: "Content-Type");
        req.SetValue(SteamHTTP.MobileUA, forHTTPHeaderField: "User-Agent");
        req.HttpBody = Encoding.UTF8.GetBytes(SteamHTTP.FormEncode([("refresh_token", refreshToken), ("steamid", steamID), ("renewal_type", "0")]));
        var (data, http) = await SteamHTTP.SendAsync(req, connection ?? SteamConnection.Blocked, cancellationToken).ConfigureAwait(false);
        if (http.StatusCode is not (>= 200 and < 300)) throw SteamWebError.Http(http.StatusCode);
        string? token;
        // `try? JSONDecoder().decode(...)`: every decoding failure reads as "no token".
        try { token = VaultJson.Decode<Envelope>(data).Response.AccessToken; }
        catch (JsonException) { token = null; }
        if (token is not { Length: > 0 }) throw SteamWebError.SessionExpired;
        return token;
    }

    // MARK: internals

    internal async Task CompleteEmailChallengeAsync(ulong clientID, ulong steamID, string? hint,
        Func<string?, CancellationToken, Task<string>>? emailCode, CancellationToken cancellationToken = default)
    {
        if (emailCode is null) throw SteamWebError.NeedsEmailCode(hint);
        var value = await emailCode(hint, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        // Swift's `value.count` counts Characters.
        if (value.Length == 0 || value.CharacterCount() > 32) throw SteamWebError.GuardCodeRejected;
        var upd = new ProtobufWriter();
        upd.Varint(1, clientID); upd.Fixed64(2, steamID); upd.String(3, value); upd.Varint(4, 2);
        _ = await CallAsync("UpdateAuthSessionWithSteamGuardCode", upd, result =>
        {
            if (result is 65 or 88) throw SteamWebError.Steam("Steam rejected the email sign-in code. Start setup again for a fresh code.");
        }, cancellationToken).ConfigureAwait(false);
    }

    internal sealed record RSAInfo(string Modulus, string Exponent, ulong Timestamp);

    internal async Task<RSAInfo> RsaKeyAsync(string accountName, CancellationToken cancellationToken = default)
    {
        var w = new ProtobufWriter();
        w.String(1, accountName);
        var b64 = Convert.ToBase64String(w.Data);
        var req = new URLRequest(RsaKeyURL(b64));
        Decorate(req);
        var r = Parse(await send(req, cancellationToken).ConfigureAwait(false), onError: _ => { });
        if (r.String(1) is not { } mod || r.String(2) is not { } exp || r.UInt64(3) is not { } ts) throw SteamWebError.BadResponse;
        return new RSAInfo(mod, exp, ts);
    }

    /// <summary>
    /// <c>URLComponents.queryItems</c> followed by <c>"+" → "%2B"</c> on the percent-encoded query. The query-item
    /// setter encodes every character outside <c>urlQueryAllowed</c> and also "&amp;" and "=" (Foundation's
    /// queryItemAllowed set); "+" and "/" are query characters it leaves alone, hence Vault's replacement of "+".
    /// The value is standard base64, so on the wire "+" is "%2B", "=" is "%3D" and "/" stays "/".
    /// </summary>
    internal static string RsaKeyURL(string base64Protobuf)
    {
        static string Item(string text) => SwiftString.AddingPercentEncoding(text, IsQueryItemAllowed);
        var query = "input_protobuf_encoded=" + Item(base64Protobuf) + "&origin=" + Item("SteamMobile");
        return Base + "GetPasswordRSAPublicKey/v1/?" + query.Replace("+", "%2B", StringComparison.Ordinal);
    }

    /// <summary><c>CharacterSet.urlQueryAllowed</c> without "&amp;" and "=": unreserved, sub-delims, ":", "@", "/", "?".</summary>
    private static bool IsQueryItemAllowed(char c) =>
        char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '~' or '!' or '$' or '\'' or '(' or ')' or '*' or '+' or ',' or ';'
            or ':' or '@' or '/' or '?';

    internal async Task<ProtobufReader> CallAsync(string method, ProtobufWriter body, Action<long>? onError = null,
        CancellationToken cancellationToken = default)
    {
        var req = new URLRequest(Base + method + "/v1/") { HttpMethod = "POST" };
        req.SetValue("application/x-www-form-urlencoded", forHTTPHeaderField: "Content-Type");
        req.HttpBody = Encoding.UTF8.GetBytes(SteamHTTP.FormEncode([("input_protobuf_encoded", Convert.ToBase64String(body.Data))]));
        Decorate(req);
        return Parse(await send(req, cancellationToken).ConfigureAwait(false), onError ?? (_ => { }));
    }

    internal static void Decorate(URLRequest req)
    {
        req.SetValue("okhttp/4.9.2", forHTTPHeaderField: "User-Agent");
        req.SetValue(MobileCookie, forHTTPHeaderField: "Cookie");
        req.SetValue("application/json, text/plain, */*", forHTTPHeaderField: "Accept");
    }

    internal static ProtobufReader Parse((byte[] Data, HTTPURLResponse Response) result, Action<long> onError)
    {
        var (data, http) = result;
        // `Int(header)`: an optional sign and decimal digits, 64 bits.
        var eresult = SwiftNumber.ParseInt64(http.Value(forHTTPHeaderField: "x-eresult")) ?? (http.StatusCode == 200 ? 1 : 2);
        if (eresult != 1)
        {
            onError(eresult);
            throw SteamWebError.Eresult((int)Math.Clamp(eresult, int.MinValue, int.MaxValue), http.Value(forHTTPHeaderField: "x-error_message"));
        }
        if (http.StatusCode is not (>= 200 and < 300)) throw SteamWebError.Http(http.StatusCode);
        return new ProtobufReader(data);
    }
}

/// <summary>RSA PKCS#1 v1.5 encryption with a key given as hex modulus and exponent.</summary>
public static class SteamRSA
{
    public static byte[] EncryptPKCS1(ReadOnlySpan<byte> plaintext, string modulusHex, string exponentHex)
    {
        if (SteamHex.Data(modulusHex) is not { } n || SteamHex.Data(exponentHex) is not { } e) throw SteamWebError.BadResponse;
        var der = DerSequence([DerInteger(n), DerInteger(e)]);
        using var key = RSA.Create();
        try { key.ImportRSAPublicKey(der, out _); }
        catch (CryptographicException error)
        {
            throw SteamWebError.Steam("Could not build Steam's RSA key: " + error.Message);
        }
        // Swift also states the key size as n.count * 8 bits; the DER already fixes it.
        try { return key.Encrypt(plaintext, RSAEncryptionPadding.Pkcs1); }
        catch (CryptographicException error)
        {
            throw SteamWebError.Steam("RSA encryption failed: " + error.Message);
        }
    }

    internal static byte[] DerInteger(ReadOnlySpan<byte> raw)
    {
        var start = 0;
        while (start < raw.Length && raw[start] == 0) start++;
        var body = raw[start..].ToArray();
        if (body.Length == 0) body = [0];
        if ((body[0] & 0x80) != 0) body = [0, .. body];
        return [0x02, .. DerLength(body.Length), .. body];
    }

    internal static byte[] DerSequence(IReadOnlyList<byte[]> items)
    {
        var body = items.SelectMany(item => item).ToArray();
        return [0x30, .. DerLength(body.Length), .. body];
    }

    internal static byte[] DerLength(int n)
    {
        if (n < 0x80) return [(byte)n];
        List<byte> bytes = [];
        var v = n;
        while (v > 0) { bytes.Insert(0, (byte)(v & 0xFF)); v >>= 8; }
        return [(byte)(0x80 | bytes.Count), .. bytes];
    }
}

/// <summary>Swift's <c>extension Data { init?(hex:) }</c> in SteamAuth.swift.</summary>
internal static class SteamHex
{
    /// <summary>
    /// Pairs of Characters (a "0" is put in front of an odd count), each read with <c>UInt8(_:radix: 16)</c>, which
    /// takes an optional "+" or "-" sign before the digits ("-0" is 0). Null when any pair does not parse.
    /// </summary>
    internal static byte[]? Data(string hex)
    {
        var characters = new List<string>();
        var elements = StringInfo.GetTextElementEnumerator(hex);
        while (elements.MoveNext()) characters.Add(elements.GetTextElement());
        if (characters.Count % 2 == 1) characters.Insert(0, "0");
        var output = new byte[characters.Count / 2];
        for (var i = 0; i < characters.Count; i += 2)
        {
            if (UInt8Radix16(characters[i] + characters[i + 1]) is not { } b) return null;
            output[i / 2] = b;
        }
        return output;
    }

    private static byte? UInt8Radix16(string text)
    {
        var negative = false;
        var index = 0;
        if (text.Length > 0 && text[0] is '+' or '-') { negative = text[0] == '-'; index = 1; }
        if (index == text.Length) return null;
        var value = 0;
        for (; index < text.Length; index++)
        {
            var c = text[index];
            if (!char.IsAsciiHexDigit(c)) return null;
            value = value * 16 + (char.IsAsciiDigit(c) ? c - '0' : (c | 0x20) - 'a' + 10);
            if (value > byte.MaxValue) return null;
        }
        if (negative && value != 0) return null;
        return (byte)value;
    }
}
