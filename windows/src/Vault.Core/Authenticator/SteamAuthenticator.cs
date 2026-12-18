using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Vault.Core;

// Port of Sources/VaultCore/SteamAuthenticator.swift, except `struct SteamGuardSetupRecord`, which is
// Model/SteamGuardSetupRecord.cs.
//
// - Swift's `struct SteamAuthenticator` is a service: a sealed class.
// - Casts on JSONSerialization output keep Foundation's bridging (SteamJSONBridge): `as? String` takes JSON strings
//   only, `as? Bool` takes booleans and the numbers 0 and 1, `(value as? NSNumber)?.int64Value` takes numbers
//   (truncated) and booleans (1 and 0).
// - Swift's `Int` is 64 bits: SteamAuthenticatorError.Rejected keeps a long. SteamWebError keeps an int, so an
//   x-eresult outside Int32 is saturated there, as SteamAuth.cs does.
// - `JSONSerialization.data(withJSONObject:options: .sortedKeys)` on macOS 14 orders keys as
//   JsonKeyOrder.LegacyFoundation (case-insensitive: "Session" between "serial_number" and "shared_secret"); the Cargo
//   vector proves which order JSONSerialization writes (see Cargo/CargoHandoff.cs).
// - `name.caseInsensitiveCompare(login) == .orderedSame` is an ordinal, case-insensitive comparison. The login has
//   already passed BrowserPagePolicy.validAccountName (ASCII letters, digits and "_"), so the two agree for every
//   name Steam can return for it.

public sealed class SteamAuthenticatorError : Exception, IEquatable<SteamAuthenticatorError>
{
    public enum Case { PhoneRequired, AlreadyPresent, InvalidCode, Rejected }

    public Case Kind { get; }
    /// <summary>The status of <c>.rejected(code)</c>; 0 otherwise.</summary>
    public long Code { get; }

    private SteamAuthenticatorError(Case kind, long code = 0) { Kind = kind; Code = code; }

    public static SteamAuthenticatorError PhoneRequired => new(Case.PhoneRequired);
    public static SteamAuthenticatorError AlreadyPresent => new(Case.AlreadyPresent);
    public static SteamAuthenticatorError InvalidCode => new(Case.InvalidCode);
    public static SteamAuthenticatorError Rejected(long code) => new(Case.Rejected, code);

    public override string Message => Kind switch
    {
        Case.PhoneRequired => "Steam requires a verified phone number for this account.",
        Case.AlreadyPresent => "Steam reports an existing authenticator. Import its maFile; Vault will not replace it.",
        Case.InvalidCode => "Steam rejected the activation code. Check the email or SMS and try again.",
        _ => string.Create(CultureInfo.InvariantCulture, $"Steam could not complete authenticator setup (status {Code})."),
    };

    public bool Equals(SteamAuthenticatorError? other) => other is not null && other.Kind == Kind && other.Code == Code;
    public override bool Equals(object? obj) => Equals(obj as SteamAuthenticatorError);
    public override int GetHashCode() => HashCode.Combine(Kind, Code);
    public static bool operator ==(SteamAuthenticatorError? left, SteamAuthenticatorError? right) => left is null ? right is null : left.Equals(right);
    public static bool operator !=(SteamAuthenticatorError? left, SteamAuthenticatorError? right) => !(left == right);
}

/// <summary>
/// SteamAuth/SDA's enrollment protocol, using Vault's account-specific transport.
/// No access token, password, activation code or secret is placed in a URL.
/// </summary>
public sealed partial class SteamAuthenticator
{
    private const JsonKeyOrder SerializationKeyOrder = JsonKeyOrder.LegacyFoundation;

    private readonly Func<URLRequest, CancellationToken, Task<(byte[] Data, HTTPURLResponse Response)>> send;

    public SteamAuthenticator(SteamConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        send = (request, cancellationToken) => connection.SendAsync(request, cancellationToken);
    }

    internal SteamAuthenticator(Func<URLRequest, CancellationToken, Task<(byte[] Data, HTTPURLResponse Response)>> send) => this.send = send;

    public async Task<SteamGuardSetupRecord> AddAsync(WebSession session, string login, SteamGuardSetupRecord record,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(record);
        if (record.Secrets is not null || record.Stage != SteamGuardSetupRecordStage.Requesting
            || !BrowserPagePolicy.ValidAccountName(login) || !record.DeviceID.StartsWith("android:", StringComparison.Ordinal))
        {
            throw SteamWebError.BadResponse;
        }
        var response = await CallAsync("ITwoFactorService/AddAuthenticator", session,
            [("steamid", session.SteamID), ("authenticator_type", "1"), ("device_identifier", record.DeviceID), ("sms_phone_id", "1"), ("version", "2")],
            cancellationToken).ConfigureAwait(false);
        var status = Number(response["status"]);
        if (status == 2) throw SteamAuthenticatorError.PhoneRequired;
        if (status == 29) throw SteamAuthenticatorError.AlreadyPresent;
        if (status != 1) throw SteamAuthenticatorError.Rejected(status ?? 0);
        if (SteamJSONBridge.AsString(response["shared_secret"]) is not { } shared || SteamJSONBridge.AsString(response["identity_secret"]) is not { } identity
            || !DecodesTo20Bytes(shared) || !DecodesTo20Bytes(identity)
            || SteamJSONBridge.AsString(response["revocation_code"]) is not { Length: > 0 } revocation
            || SteamJSONBridge.AsString(response["account_name"]) is not { } name || !string.Equals(name, login, StringComparison.OrdinalIgnoreCase))
        {
            throw SteamWebError.BadResponse;
        }
        var raw = (JsonObject)response.DeepClone();
        raw["device_id"] = record.DeviceID; raw["fully_enrolled"] = false;
        raw["Session"] = SessionObject(session);
        var result = record with
        {
            Stage = SteamGuardSetupRecordStage.Activation,
            Secrets = new GuardSecrets
            {
                SharedSecret = shared, IdentitySecret = identity, RevocationCode = revocation,
                DeviceID = record.DeviceID, MaFileJSON = VaultJson.SerializeToString(raw, sortedKeys: true, keyOrder: SerializationKeyOrder),
            },
        };
        if (Number(response["server_time"]) is { } time && time is >= 946684800 and <= 4102444800)
        {
            result = result with { ServerTimeOffset = time - UnixNow() };
        }
        return result;
    }

    public async Task<GuardSecrets> FinalizeAsync(WebSession session, SteamGuardSetupRecord record, string activationCode,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(activationCode);
        if (record.Stage != SteamGuardSetupRecordStage.Activation || record.Secrets is not { } secrets) throw SteamWebError.BadResponse;
        var secret = secrets.SharedSecretData;
        try
        {
            if (secret is null || secret.Length != 20 || secrets.DeviceID != record.DeviceID || secrets.MaFileJSON is not { } json
                // `try JSONSerialization.jsonObject(...)`: malformed JSON throws its own error, not badResponse.
                || VaultJson.Parse(json) is not JsonObject raw
                || SteamJSONBridge.AsString((raw["Session"] as JsonObject)?["SteamID"]) != session.SteamID
                || activationCode.Length == 0 || activationCode.CharacterCount() > 32)
            {
                throw SteamWebError.BadResponse;
            }
            var time = UnixNow() + record.ServerTimeOffset;
            for (var attempt = 0; attempt < 10; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var response = await CallAsync("ITwoFactorService/FinalizeAddAuthenticator", session,
                    [("steamid", session.SteamID), ("authenticator_code", SteamGuard.Code(secret, time)),
                     ("authenticator_time", time.ToString(CultureInfo.InvariantCulture)), ("activation_code", activationCode), ("validate_sms_code", "1")],
                    cancellationToken).ConfigureAwait(false);
                var status = Number(response["status"]);
                if (status == 89) throw SteamAuthenticatorError.InvalidCode;
                if (SteamJSONBridge.AsBool(response["success"]) != true) throw SteamAuthenticatorError.Rejected(status ?? 0);
                if (SteamJSONBridge.AsBool(response["want_more"]) == true)
                {
                    var serverTime = Number(response["server_time"]) ?? time;
                    if (serverTime is not (>= 946684800 and <= 4102444800)) throw SteamWebError.BadResponse;
                    time = serverTime + 30;
                    continue;
                }
                raw["fully_enrolled"] = true;
                raw["Session"] = SessionObject(session);
                return secrets with { MaFileJSON = VaultJson.SerializeToString(raw, sortedKeys: true, keyOrder: SerializationKeyOrder) };
            }
            throw SteamWebError.Steam("Steam requested too many clock checks. Your pending authenticator is saved; try activation again.");
        }
        finally
        {
            if (secret is not null) CryptographicOperations.ZeroMemory(secret);
        }
    }

    public async Task<bool> PhoneVerifiedAsync(WebSession session, CancellationToken cancellationToken = default)
    {
        var response = await CallAsync("IPhoneService/AccountPhoneStatus", session, cancellationToken: cancellationToken).ConfigureAwait(false);
        return SteamJSONBridge.AsBool(response["verified_phone"]) is { } verified ? verified : throw SteamWebError.BadResponse;
    }

    [GeneratedRegex(@"^\+[1-9][0-9]{6,14}\z", RegexOptions.CultureInvariant)]
    private static partial Regex PhoneNumber();

    [GeneratedRegex(@"^[A-Z]{2}\z", RegexOptions.CultureInvariant)]
    private static partial Regex CountryCode();

    public async Task<string> SetPhoneAsync(WebSession session, string number, string country, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(number);
        ArgumentNullException.ThrowIfNull(country);
        if (!PhoneNumber().IsMatch(number) || !CountryCode().IsMatch(country))
        {
            throw SteamWebError.Steam("Enter a phone number with its country prefix, such as +905551234567, and a two-letter country such as TR.");
        }
        var response = await CallAsync("IPhoneService/SetAccountPhoneNumber", session,
            [("phone_number", number), ("phone_country_code", country)], cancellationToken).ConfigureAwait(false);
        return SteamJSONBridge.AsString(response["confirmation_email_address"]) is { Length: > 0 } email ? email : throw SteamWebError.BadResponse;
    }

    public async Task<bool> AwaitingPhoneEmailAsync(WebSession session, CancellationToken cancellationToken = default)
    {
        var response = await CallAsync("IPhoneService/IsAccountWaitingForEmailConfirmation", session, cancellationToken: cancellationToken).ConfigureAwait(false);
        return SteamJSONBridge.AsBool(response["awaiting_email_confirmation"]) is { } waiting ? waiting : throw SteamWebError.BadResponse;
    }

    public async Task SendPhoneSMSAsync(WebSession session, CancellationToken cancellationToken = default) =>
        _ = await CallAsync("IPhoneService/SendPhoneVerificationCode", session, cancellationToken: cancellationToken).ConfigureAwait(false);

    public async Task VerifyPhoneAsync(WebSession session, string code, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(code);
        if (code.Length == 0 || code.CharacterCount() > 32) throw SteamWebError.BadResponse;
        _ = await CallAsync("IPhoneService/VerifyAccountPhoneWithCode", session, [("code", code)], cancellationToken).ConfigureAwait(false);
        if (!await PhoneVerifiedAsync(session, cancellationToken).ConfigureAwait(false))
            throw SteamWebError.Steam("Steam has not verified this phone number. Check the SMS code and try again.");
    }

    private async Task<JsonObject> CallAsync(string method, WebSession session, (string Key, string Value)[]? fields = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!BrowserPagePolicy.ValidSteamID(session.SteamID) || session.AccessToken.Length == 0) throw SteamWebError.NotSignedIn;
        var request = new URLRequest("https://api.steampowered.com/" + method + "/v1/") { HttpMethod = "POST" };
        request.SetValue("application/x-www-form-urlencoded", forHTTPHeaderField: "Content-Type");
        request.SetValue(SteamHTTP.MobileUA, forHTTPHeaderField: "User-Agent");
        request.HttpBody = Encoding.UTF8.GetBytes(SteamHTTP.FormEncode([("access_token", session.AccessToken), .. fields ?? []]));
        var (data, http) = await send(request, cancellationToken).ConfigureAwait(false);
        if (http.StatusCode is not (>= 200 and < 300)) throw SteamWebError.Http(http.StatusCode);
        if (data.Length >= 65536) throw SteamWebError.BadResponse;
        // `Int(header)`: an optional sign and decimal digits, 64 bits.
        if (SwiftNumber.ParseInt64(http.Value(forHTTPHeaderField: "x-eresult")) is { } code && code != 1)
        {
            throw SteamWebError.Eresult((int)Math.Clamp(code, int.MinValue, int.MaxValue), null);
        }
        // `try JSONSerialization.jsonObject(with:)`: malformed JSON throws (JsonException); another shape is badResponse.
        if (VaultJson.Parse(data) is not JsonObject envelope || envelope["response"] is not JsonObject response) throw SteamWebError.BadResponse;
        return response;
    }

    /// <summary>Swift's <c>static func number(_:)</c>: a string is <c>Int64(value)</c>, anything else <c>(value as? NSNumber)?.int64Value</c>.</summary>
    private static long? Number(JsonNode? value)
    {
        if (SteamJSONBridge.AsString(value) is { } text) return SwiftNumber.ParseInt64(text);
        return SteamJSONBridge.NumberIntValue(value);
    }

    private static JsonObject SessionObject(WebSession session) => new()
    {
        ["SteamID"] = session.SteamID, ["AccessToken"] = session.AccessToken, ["RefreshToken"] = session.RefreshToken, ["SessionID"] = session.SessionID,
    };

    /// <summary><c>Data(base64Encoded: value)?.count == 20</c>; the decoded bytes are erased.</summary>
    private static bool DecodesTo20Bytes(string value)
    {
        if (SwiftBase64.Decode(value) is not { } data) return false;
        var result = data.Length == 20;
        CryptographicOperations.ZeroMemory(data);
        return result;
    }

    /// <summary><c>Int64(Date().timeIntervalSince1970)</c>: whole seconds, truncated.</summary>
    private static long UnixNow() => (long)Math.Truncate(DateTimeOffset.UtcNow.ToUnixSeconds());
}
