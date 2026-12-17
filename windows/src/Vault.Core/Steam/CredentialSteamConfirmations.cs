using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vault.Core;

// Port of Sources/VaultCore/CredentialSteamConfirmations.swift.
//
// - Swift's `struct CredentialConfirmation` holds its nonce in a CredentialBytes (a class), so copies share it; a
//   sealed class here behaves the same. Its hand-written init(from:) is ICredentialDecodable.FromDecoder.
// - `extension SteamGuard { static func confirmationKey(identitySecret: CredentialBytes, ...) }` is a C# 14 static
//   extension member on SteamGuard, so callers write SteamGuard.ConfirmationKey for both secret types.
// - Every `try?` below swallows what the Swift call can throw: CredentialJSONError (Swift's decoder errors) and
//   JsonException (DecodingError from a conformance).

/// <summary>Cargo needs correlation IDs and type only; display prose is intentionally ignored.</summary>
[DebuggerDisplay("<CredentialConfirmation: redacted>")]
[DebuggerTypeProxy(typeof(RedactedDebugView))]
public sealed class CredentialConfirmation : ICredentialDecodable<CredentialConfirmation>
{
    public string Id { get; }
    public CredentialBytes Nonce { get; }
    public string CreatorID { get; }
    public long Type { get; }
    public ConfirmationKind Kind => Type is >= 0 and <= 6 ? (ConfirmationKind)Type : ConfirmationKind.Invalid;

    private const string IdKey = "id", NonceKey = "nonce", CreatorIDKey = "creator_id", TypeKey = "type";

    /// <summary>Swift's <c>init(id:nonce:creatorID: = "", type:)</c> without a creator.</summary>
    public CredentialConfirmation(string id, CredentialBytes nonce, long type) : this(id, nonce, "", type) { }

    public CredentialConfirmation(string id, CredentialBytes nonce, string creatorID, long type)
    {
        Id = id; Nonce = nonce.IndependentCopy(); CreatorID = creatorID; Type = type;
    }

    /// <summary>The decoder's own nonce: no copy, as in Swift's init(from:).</summary>
    private CredentialConfirmation(string id, CredentialBytes nonce, string creatorID, long type, bool adopt)
    {
        _ = adopt;
        Id = id; Nonce = nonce; CreatorID = creatorID; Type = type;
    }

    public static CredentialConfirmation FromDecoder(CredentialDecoder decoder)
    {
        var values = decoder.Container();
        string PublicID(string key)
        {
            CredentialBytes? text;
            try { text = values.Decode<CredentialBytes>(key); }
            catch (CredentialJSONError) { text = null; }
            if (text is not null)
            {
                try
                {
                    if (!text.WithBytes(bytes => !bytes.IsEmpty && bytes.Length <= 20 && !bytes.ContainsAnyExceptInRange((byte)48, (byte)57)))
                        throw CredentialSteamError.BadResponse;
                    return text.WithBytes(bytes => Encoding.UTF8.GetString(bytes));
                }
                finally { text.Zeroize(); }
            }
            return values.Decode<ulong>(key).ToString(CultureInfo.InvariantCulture);
        }
        var id = PublicID(IdKey);
        var nonce = values.Decode<ConfirmationNonce>(NonceKey).Bytes;
        try
        {
            string creatorID;
            if (values.Contains(CreatorIDKey) && !values.DecodeNil(CreatorIDKey)) creatorID = PublicID(CreatorIDKey);
            else creatorID = "";
            long type;
            long? number;
            try { number = values.Decode<long>(TypeKey); }
            catch (CredentialJSONError) { number = null; }
            if (number is { } value) type = value;
            else
            {
                string? text;
                try { text = values.Decode<string>(TypeKey); }
                catch (CredentialJSONError) { text = null; }
                type = SwiftNumber.ParseInt64(text) is { } parsed ? parsed : 0;
            }
            return new CredentialConfirmation(id, nonce, creatorID, type, adopt: true);
        }
        catch
        {
            // Swift releases, and so erases, the nonce of an initializer that throws.
            nonce.Zeroize();
            throw;
        }
    }

    public void Zeroize() => Nonce.Zeroize();

    public override string ToString() => "<CredentialConfirmation: redacted>";
}

/// <summary>A nonce sent as a string is kept as bytes; one sent as a number is written out in decimal digits.</summary>
internal sealed class ConfirmationNonce : ICredentialDecodable<ConfirmationNonce>
{
    internal CredentialBytes Bytes { get; }

    private ConfirmationNonce(CredentialBytes bytes) => Bytes = bytes;

    public static ConfirmationNonce FromDecoder(CredentialDecoder decoder)
    {
        var container = decoder.SingleValueContainer();
        try { return new ConfirmationNonce(container.Decode<CredentialBytes>()); }
        catch (CredentialJSONError) { }
        var number = container.Decode<ulong>();
        var data = CredentialBytes.Allocate(20);
        try
        {
            data.AsSpan().Fill(48);
            var index = 20;
            do { index -= 1; data[index] = (byte)(number % 10 + 48); number /= 10; } while (number > 0);
            var bytes = new CredentialBytes(data.AsSpan(index, 20 - index));
            // A later failure in the same decode erases it, as Swift's ARC would.
            decoder.Adopt(bytes);
            return new ConfirmationNonce(bytes);
        }
        finally { CryptographicOperations.ZeroMemory(data); }
    }
}

public static class SteamGuardCredentialExtensions
{
    extension(SteamGuard)
    {
        public static CredentialBytes ConfirmationKey(CredentialBytes identitySecret, long time, string tag)
        {
            if (time < 0 || identitySecret.Count <= 0 || identitySecret.Count > 1024) throw CredentialSteamError.InvalidInput;
            var tagBytes = Encoding.UTF8.GetBytes(tag);
            var message = new byte[8 + Math.Min(tagBytes.Length, 32)];
            BinaryPrimitives.WriteUInt64BigEndian(message, (ulong)time);
            tagBytes.AsSpan(0, message.Length - 8).CopyTo(message.AsSpan(8)); // Public timestamp and protocol tag.
            var digest = CredentialBytes.Allocate(HMACSHA1.HashSizeInBytes);
            var encoded = CredentialBytes.Allocate(28);
            try
            {
                _ = identitySecret.WithBytes(key => HMACSHA1.HashData(key, message, digest));
                if (System.Buffers.Text.Base64.EncodeToUtf8(digest, encoded, out _, out var written) != System.Buffers.OperationStatus.Done || written != 28)
                    throw new CryptographicException("Base64 encoding of an HMAC-SHA1 digest failed.");
                return new CredentialBytes(encoded);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(digest);
                CryptographicOperations.ZeroMemory(encoded);
            }
        }
    }
}

[DebuggerDisplay("<CredentialSteamConfirmations: redacted>")]
[DebuggerTypeProxy(typeof(RedactedDebugView))]
public sealed class CredentialSteamConfirmations : IDisposable
{
    private readonly CredentialWebSession session;
    private readonly CredentialBytes identitySecret;
    private readonly string deviceID;
    private readonly SteamConnection connection;

    /// <summary>Swift's <c>connection: SteamConnection = .blocked</c>: null is <see cref="SteamConnection.Blocked"/>.</summary>
    public CredentialSteamConfirmations(CredentialWebSession session, CredentialBytes identitySecret, string deviceID, SteamConnection? connection = null)
    {
        this.session = session; this.identitySecret = identitySecret.IndependentCopy(); this.deviceID = deviceID;
        this.connection = connection ?? SteamConnection.Blocked;
    }

    public void Zeroize() => identitySecret.Zeroize();

    /// <summary>Swift's <c>deinit</c>, deterministically.</summary>
    public void Dispose()
    {
        Zeroize();
        GC.SuppressFinalize(this);
    }

    ~CredentialSteamConfirmations() => Zeroize();

    public override string ToString() => "<CredentialSteamConfirmations: redacted>";

    internal List<(string Name, CredentialBytes Value)> QueryItems(string tag, long time)
    {
        var key = SteamGuard.ConfirmationKey(identitySecret, time: time, tag: tag);
        return [("p", PublicBytes(deviceID)), ("a", PublicBytes(session.SteamID)), ("k", key),
                ("t", PublicBytes(time.ToString(CultureInfo.InvariantCulture))), ("m", PublicBytes("react")), ("tag", PublicBytes(tag))];
    }

    private sealed record ListEnvelope
    {
        [JsonPropertyName("needauth")] public bool? Needauth { get; init; }
        [JsonPropertyName("success")] public bool? Success { get; init; }
        [JsonPropertyName("conf")] public List<CredentialConfirmation>? Conf { get; init; }
    }

    private sealed record ResponseEnvelope
    {
        [JsonPropertyName("needauth")] public bool? Needauth { get; init; }
        [JsonPropertyName("success")] public bool? Success { get; init; }
    }

    public async Task<IReadOnlyList<CredentialConfirmation>> FetchAsync(long time, CancellationToken cancellationToken = default)
    {
        var items = QueryItems(tag: "conf", time: time);
        try
        {
            var query = CredentialForm.Encode(items);
            try
            {
                var fields = Headers();
                try
                {
                    var request = new CredentialHTTPRequest(new Uri(SteamConfirmations.Base + "getlist"), query: query, headers: fields);
                    try
                    {
                        var response = await connection.SendAsync(request, cancellationToken).ConfigureAwait(false);
                        try
                        {
                            CheckAuth(response);
                            ListEnvelope envelope;
                            try { envelope = new CredentialJSONDecoder().Decode<ListEnvelope>(response.Body); }
                            catch (Exception error) when (error is CredentialJSONError or JsonException or CredentialSteamError)
                            {
                                throw CredentialSteamError.BadResponse;
                            }
                            try
                            {
                                if (envelope.Needauth == true) throw CredentialSteamError.SessionExpired;
                                if (envelope.Success != true) throw CredentialSteamError.Rejected;
                            }
                            catch
                            {
                                // Swift releases, and so erases, the decoded list it does not return.
                                envelope.Conf?.ForEach(confirmation => confirmation.Zeroize());
                                throw;
                            }
                            return envelope.Conf ?? [];
                        }
                        finally { response.Zeroize(); }
                    }
                    finally { request.Zeroize(); }
                }
                finally { fields.ForEach(field => field.Value.Zeroize()); }
            }
            finally { query.Zeroize(); }
        }
        finally { items.ForEach(item => item.Value.Zeroize()); }
    }

    /// <summary>Preserves Vault's single-confirmation GET and multi-confirmation POST behavior.</summary>
    public async Task RespondAsync(IReadOnlyList<CredentialConfirmation> confirmations, bool accept, long time, CancellationToken cancellationToken = default)
    {
        if (confirmations.Count == 0) return;
        List<(string Name, CredentialBytes Value)> items = [("op", PublicBytes(accept ? "allow" : "cancel"))];
        try
        {
            items.AddRange(QueryItems(tag: accept ? "accept" : "reject", time: time));
            foreach (var confirmation in confirmations)
            {
                if (confirmation.Id.Length == 0 || confirmation.Nonce.Count <= 0) throw CredentialSteamError.InvalidInput;
                items.Add((confirmations.Count == 1 ? "cid" : "cid[]", PublicBytes(confirmation.Id)));
                items.Add((confirmations.Count == 1 ? "ck" : "ck[]", confirmation.Nonce.IndependentCopy()));
            }
            var form = CredentialForm.Encode(items);
            try
            {
                var fields = Headers();
                try
                {
                    if (confirmations.Count > 1)
                    {
                        fields.AddRange([new("Content-Type", PublicBytes("application/x-www-form-urlencoded; charset=UTF-8")),
                                         new("Origin", PublicBytes("https://steamcommunity.com"))]);
                    }
                    var request = new CredentialHTTPRequest(new Uri(SteamConfirmations.Base + (confirmations.Count == 1 ? "ajaxop" : "multiajaxop")),
                        query: confirmations.Count == 1 ? form : null, method: confirmations.Count == 1 ? "GET" : "POST", headers: fields,
                        body: confirmations.Count == 1 ? null : form);
                    try
                    {
                        var response = await connection.SendAsync(request, cancellationToken).ConfigureAwait(false);
                        try
                        {
                            CheckAuth(response);
                            ResponseEnvelope envelope;
                            try { envelope = new CredentialJSONDecoder().Decode<ResponseEnvelope>(response.Body); }
                            catch (Exception error) when (error is CredentialJSONError or JsonException or CredentialSteamError)
                            {
                                throw CredentialSteamError.BadResponse;
                            }
                            if (envelope.Needauth == true) throw CredentialSteamError.SessionExpired;
                            if (envelope.Success != true) throw CredentialSteamError.Rejected;
                        }
                        finally { response.Zeroize(); }
                    }
                    finally { request.Zeroize(); }
                }
                finally { fields.ForEach(field => field.Value.Zeroize()); }
            }
            finally { form.Zeroize(); }
        }
        finally { items.ForEach(item => item.Value.Zeroize()); }
    }

    private List<CredentialHTTPHeader> Headers()
    {
        List<CredentialHTTPHeader> fields = [new("User-Agent", PublicBytes(SteamHTTP.MobileUA))];
        try { fields.Add(new("Cookie", session.CookieHeader(mobile: true))); }
        catch
        {
            fields.ForEach(field => field.Value.Zeroize());
            throw;
        }
        fields.Add(new("Accept", PublicBytes("application/json, text/javascript, */*; q=0.01")));
        return fields;
    }

    private static CredentialBytes PublicBytes(string value) => new(Encoding.UTF8.GetBytes(value));

    private static void CheckAuth(CredentialHTTPResponse response)
    {
        if (response.StatusCode is 401 or 403) throw CredentialSteamError.SessionExpired;
        if (response.StatusCode is >= 300 and < 400)
        {
            var locations = response.HeaderValues(named: "Location");
            bool login;
            try { login = locations.Any(value => value.WithBytes(bytes => bytes.IndexOf("/login"u8) >= 0)); }
            finally { foreach (var value in locations) value.Zeroize(); }
            if (login) throw CredentialSteamError.SessionExpired;
        }
        if (response.StatusCode is not (>= 200 and < 300)) throw CredentialSteamError.Http(response.StatusCode);
    }
}
