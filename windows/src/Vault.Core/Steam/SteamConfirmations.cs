using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vault.Core;

// Port of Sources/VaultCore/SteamConfirmations.swift.
//
// - `Confirmation.Kind` is hoisted to ConfirmationKind (the struct also has a `kind` property). Swift's `Int` fields
//   are `long`.
// - The Swift parser reads JSONSerialization output with Foundation's bridging casts; SteamJSONBridge below spells
//   each cast out: `as? String` takes JSON strings only, `as? NSNumber` takes numbers and booleans, `as? Bool` takes
//   booleans and the numbers 0 and 1.
// - Swift's `struct SteamConfirmations` is a service: a sealed class whose properties are fixed at construction
//   (a Swift copy could be changed without touching the original; a shared C# object could not).

public enum ConfirmationKind { Invalid = 0, Test = 1, Trade = 2, MarketListing = 3, FeatureOptOut = 4, PhoneNumberChange = 5, AccountRecovery = 6 }

public sealed record Confirmation
{
    public required string Id { get; init; }
    public required string Nonce { get; init; }
    public string CreatorID { get; init; } = "";
    public required long Type { get; init; }
    public string TypeName { get; init; } = "";
    public string Headline { get; init; } = "";
    public ValueList<string> Summary { get; init; } = ValueList<string>.Empty;
    public string AcceptLabel { get; init; } = "Accept";
    public string CancelLabel { get; init; } = "Cancel";
    public string? Icon { get; init; }
    public DateTimeOffset? CreationTime { get; init; }

    public ConfirmationKind Kind => Type is >= 0 and <= 6 ? (ConfirmationKind)Type : ConfirmationKind.Invalid;

    /// <summary>Steam sends ids as numbers or strings depending on the day; accept both.</summary>
    internal static Confirmation? Parse(JsonObject raw)
    {
        string? Str(string k) => SteamJSONBridge.AsString(raw[k]) ?? SteamJSONBridge.NumberStringValue(raw[k]);
        if (Str("id") is not { } id || Str("nonce") is not { } nonce) return null;
        var type = SteamJSONBridge.NumberIntValue(raw["type"]) ?? SwiftNumber.ParseInt64(Str("type") ?? "") ?? 0;
        var created = SteamJSONBridge.NumberDoubleValue(raw["creation_time"]) is { } seconds ? SteamJSONBridge.DateSince1970(seconds) : (DateTimeOffset?)null;
        return new Confirmation
        {
            Id = id, Nonce = nonce, CreatorID = Str("creator_id") ?? "", Type = type,
            TypeName = SteamJSONBridge.AsString(raw["type_name"]) ?? "Confirm", Headline = SteamJSONBridge.AsString(raw["headline"]) ?? "",
            Summary = SteamJSONBridge.AsStringArray(raw["summary"]) ?? ValueList<string>.Empty,
            AcceptLabel = SteamJSONBridge.AsString(raw["accept"]) ?? "Accept",
            CancelLabel = SteamJSONBridge.AsString(raw["cancel"]) ?? "Cancel", Icon = SteamJSONBridge.AsString(raw["icon"]), CreationTime = created,
        };
    }

    /// <summary>Throws <see cref="JsonException"/> for text that is not JSON (Swift's <c>try JSONSerialization...</c>).</summary>
    public static ValueList<Confirmation> ParseList(ReadOnlySpan<byte> data)
    {
        if (VaultJson.Parse(data) is not JsonObject obj) throw SteamWebError.BadResponse;
        if (SteamJSONBridge.AsBool(obj["needauth"]) == true) throw SteamWebError.SessionExpired;
        if (SteamJSONBridge.AsBool(obj["success"]) != true)
        {
            throw SteamWebError.Steam(SteamJSONBridge.AsString(obj["message"]) ?? SteamJSONBridge.AsString(obj["detail"]) ?? "Could not load confirmations.");
        }
        var list = SteamJSONBridge.AsObjectArray(obj["conf"]) ?? [];
        return list.Select(Parse).OfType<Confirmation>().ToValueList();
    }
}

/// <summary>
/// mobileconf client: list, accept, deny. Needs the identity secret, device id
/// and a web session.
/// </summary>
public sealed partial class SteamConfirmations
{
    private readonly byte[] identitySecret;

    public WebSession Session { get; }
    /// <summary>A copy of the secret given to the constructor.</summary>
    public byte[] IdentitySecret => [.. identitySecret];
    public string DeviceID { get; }
    public SteamConnection Connection { get; }

    /// <summary>Swift's <c>connection: SteamConnection = .blocked</c>: null is <see cref="SteamConnection.Blocked"/>.</summary>
    public SteamConfirmations(WebSession session, ReadOnlySpan<byte> identitySecret, string deviceID, SteamConnection? connection = null)
    {
        Connection = connection ?? SteamConnection.Blocked;
        Session = session; this.identitySecret = identitySecret.ToArray(); DeviceID = deviceID;
    }

    internal const string Base = "https://steamcommunity.com/mobileconf/";

    /// <summary>Query items shared by every mobileconf call.</summary>
    public IReadOnlyList<(string Key, string Value)> QueryItems(string tag, long time) =>
    [
        ("p", DeviceID), ("a", Session.SteamID),
        ("k", SteamGuard.ConfirmationKey(identitySecret, time: time, tag: tag)),
        ("t", time.ToString(CultureInfo.InvariantCulture)), ("m", "react"), ("tag", tag),
    ];

    public async Task<ValueList<Confirmation>> FetchAsync(long time, CancellationToken cancellationToken = default)
    {
        var url = Base + "getlist?" + SteamHTTP.FormEncode(QueryItems(tag: "conf", time: time));
        var req = new URLRequest(url);
        Decorate(req);
        var (data, http) = await SteamHTTP.SendAsync(req, Connection, cancellationToken).ConfigureAwait(false);
        CheckAuth(http);
        return Confirmation.ParseList(data);
    }

    /// <summary>Accepts (or denies) one or more confirmations. <paramref name="time"/> must be fresh and unique per action.</summary>
    public async Task RespondAsync(IReadOnlyList<Confirmation> confs, bool accept, long time, CancellationToken cancellationToken = default)
    {
        if (confs.Count == 0) return;
        var op = accept ? "allow" : "cancel";
        var tag = accept ? "accept" : "reject";
        URLRequest req;
        if (confs.Count == 1)
        {
            List<(string, string)> items = [("op", op), .. QueryItems(tag: tag, time: time), ("cid", confs[0].Id), ("ck", confs[0].Nonce)];
            req = new URLRequest(Base + "ajaxop?" + SteamHTTP.FormEncode(items));
        }
        else
        {
            List<(string, string)> items = [("op", op), .. QueryItems(tag: tag, time: time)];
            foreach (var c in confs) { items.Add(("cid[]", c.Id)); items.Add(("ck[]", c.Nonce)); }
            req = new URLRequest(Base + "multiajaxop") { HttpMethod = "POST" };
            req.SetValue("application/x-www-form-urlencoded; charset=UTF-8", forHTTPHeaderField: "Content-Type");
            req.SetValue("https://steamcommunity.com", forHTTPHeaderField: "Origin");
            req.HttpBody = Encoding.UTF8.GetBytes(SteamHTTP.FormEncode(items));
        }
        Decorate(req);
        var (data, http) = await SteamHTTP.SendAsync(req, Connection, cancellationToken).ConfigureAwait(false);
        CheckAuth(http);
        // `try? JSONSerialization.jsonObject(with: data) as? [String: Any]`.
        if (VaultJson.ParseObject(data) is not { } obj) throw SteamWebError.BadResponse;
        if (SteamJSONBridge.AsBool(obj["needauth"]) == true) throw SteamWebError.SessionExpired;
        if (SteamJSONBridge.AsBool(obj["success"]) != true)
        {
            throw SteamWebError.Steam(SteamJSONBridge.AsString(obj["message"]) ?? "Steam refused the confirmation. It may already be gone; refresh the list.");
        }
    }

    private void Decorate(URLRequest req)
    {
        req.SetValue(SteamHTTP.MobileUA, forHTTPHeaderField: "User-Agent");
        req.SetValue(Session.CookieHeader, forHTTPHeaderField: "Cookie");
        req.SetValue("application/json, text/javascript, */*; q=0.01", forHTTPHeaderField: "Accept");
    }

    internal static void CheckAuth(HTTPURLResponse http)
    {
        if (http.StatusCode is >= 300 and < 400 && (http.Value(forHTTPHeaderField: "Location") ?? "").Contains("/login", StringComparison.Ordinal))
        {
            throw SteamWebError.SessionExpired;
        }
        if (http.StatusCode is 401 or 403) throw SteamWebError.SessionExpired;
        if (http.StatusCode is not (>= 200 and < 300)) throw SteamWebError.Http(http.StatusCode);
    }
}

/// <summary>
/// Foundation's bridging casts on <c>JSONSerialization</c> output, for the values Steam's confirmation replies hold.
/// JSONSerialization makes every JSON number and boolean an <c>NSNumber</c>.
/// </summary>
internal static class SteamJSONBridge
{
    /// <summary><c>value as? String</c>: a JSON string only.</summary>
    internal static string? AsString(JsonNode? value) =>
        value is JsonValue text && text.GetValueKind() == JsonValueKind.String ? text.GetValue<string>() : null;

    /// <summary>
    /// <c>value as? Bool</c>: a JSON boolean, or a number equal to 1 (true) or 0 (false). Any other NSNumber does not
    /// bridge to Bool (SE-0170).
    /// </summary>
    internal static bool? AsBool(JsonNode? value)
    {
        if (value is not JsonValue item) return null;
        switch (item.GetValueKind())
        {
            case JsonValueKind.True: return true;
            case JsonValueKind.False: return false;
            case JsonValueKind.Number:
                var number = Double(item);
                return number == 1 ? true : number == 0 ? false : null;
            default: return null;
        }
    }

    /// <summary><c>value as? [String]</c>: an array whose every element is a string.</summary>
    internal static ValueList<string>? AsStringArray(JsonNode? value)
    {
        if (value is not JsonArray array) return null;
        var result = new List<string>(array.Count);
        foreach (var element in array)
        {
            if (AsString(element) is not { } text) return null;
            result.Add(text);
        }
        return result.ToValueList();
    }

    /// <summary><c>value as? [[String: Any]]</c>: an array whose every element is an object.</summary>
    internal static List<JsonObject>? AsObjectArray(JsonNode? value)
    {
        if (value is not JsonArray array) return null;
        var result = new List<JsonObject>(array.Count);
        foreach (var element in array)
        {
            if (element is not JsonObject item) return null;
            result.Add(item);
        }
        return result;
    }

    /// <summary>
    /// <c>(value as? NSNumber)?.stringValue</c>. A boolean is "1" or "0"; an integer that fits 64 bits is its digits;
    /// a larger integer keeps its digits (JSONSerialization makes it a decimal number); any other number is the
    /// shortest text that reads back as the same Double, written as <c>%g</c> writes an exponent ("1e+20").
    /// </summary>
    internal static string? NumberStringValue(JsonNode? value)
    {
        if (value is not JsonValue item) return null;
        switch (item.GetValueKind())
        {
            case JsonValueKind.True: return "1";
            case JsonValueKind.False: return "0";
            case JsonValueKind.Number:
                if (item.TryGetValue<long>(out var whole)) return whole.ToString(CultureInfo.InvariantCulture);
                if (item.TryGetValue<ulong>(out var large)) return large.ToString(CultureInfo.InvariantCulture);
                var token = item.ToJsonString();
                if (IsIntegerToken(token)) return token;
                return Double(item).ToString("R", CultureInfo.InvariantCulture)
                    .Replace("E+", "e+", StringComparison.Ordinal).Replace("E-", "e-", StringComparison.Ordinal);
            default: return null;
        }
    }

    /// <summary>
    /// <c>(value as? NSNumber)?.intValue</c>: a boolean is 1 or 0, an unsigned 64-bit integer wraps as in C, a fraction
    /// is truncated toward zero. A value no 64-bit integer can hold has no defined result in Foundation; it is
    /// <see cref="long.MinValue"/> here (what an x64 conversion gives).
    /// </summary>
    internal static long? NumberIntValue(JsonNode? value)
    {
        if (value is not JsonValue item) return null;
        switch (item.GetValueKind())
        {
            case JsonValueKind.True: return 1;
            case JsonValueKind.False: return 0;
            case JsonValueKind.Number:
                if (item.TryGetValue<long>(out var whole)) return whole;
                if (item.TryGetValue<ulong>(out var large)) return unchecked((long)large);
                var real = Double(item);
                return double.IsFinite(real) && real > -9_223_372_036_854_775_809.0 && real < 9_223_372_036_854_775_808.0
                    ? (long)Math.Truncate(real) : long.MinValue;
            default: return null;
        }
    }

    /// <summary><c>(value as? NSNumber)?.doubleValue</c>.</summary>
    internal static double? NumberDoubleValue(JsonNode? value) => value is JsonValue item ? item.GetValueKind() switch
    {
        JsonValueKind.True => 1,
        JsonValueKind.False => 0,
        JsonValueKind.Number => Double(item),
        _ => null,
    } : null;

    /// <summary>
    /// <c>Date(timeIntervalSince1970:)</c>. A Swift Date reaches far beyond the years 1 to 9999 that DateTimeOffset
    /// holds; such a value is pinned to the nearest end of that range instead of failing the whole list.
    /// </summary>
    internal static DateTimeOffset DateSince1970(double seconds)
    {
        if (double.IsNaN(seconds)) return DateTimeOffset.MinValue;
        try { return SwiftDate.FromUnixSeconds(seconds); }
        catch (Exception error) when (error is OverflowException or ArgumentOutOfRangeException)
        {
            return seconds < 0 ? DateTimeOffset.MinValue : DateTimeOffset.MaxValue;
        }
    }

    private static double Double(JsonValue number) =>
        double.Parse(number.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture);

    private static bool IsIntegerToken(string token) =>
        token.Length > 0 && token.AsSpan(token[0] == '-' ? 1 : 0).IndexOfAnyExceptInRange('0', '9') < 0;
}
