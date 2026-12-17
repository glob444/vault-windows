using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vault.Core;

// Port of Sources/VaultCore/MaFile.swift.

/// <summary>
/// The subset of an SDA maFile that Vault needs. Decoding is lenient about
/// number-vs-string fields because different SDA versions disagree.
/// </summary>
[JsonConverter(typeof(MaFileConverter))]
public sealed record MaFile
{
    [JsonPropertyName("account_name")] public required string AccountName { get; init; }
    [JsonPropertyName("shared_secret")] public required string SharedSecret { get; init; }
    [JsonPropertyName("identity_secret")] public required string IdentitySecret { get; init; }
    [JsonPropertyName("steamid")] public string? SteamID { get; init; }
    [JsonPropertyName("revocation_code")] public string? RevocationCode { get; init; }
    [JsonPropertyName("device_id")] public string? DeviceID { get; init; }

    public static MaFile Parse(ReadOnlySpan<byte> data) => VaultJson.Decode<MaFile>(data);

    /// <summary>Never prints the secrets (a record's generated <c>ToString</c> would).</summary>
    public override string ToString() => $"<MaFile: {AccountName}>";
}

/// <summary>Swift's hand-written <c>init(from:)</c> and <c>encode(to:)</c>, step by step.</summary>
internal sealed class MaFileConverter : JsonConverter<MaFile>
{
    public override MaFile Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var c = ModelJson.KeyedContainer(ref reader, nameof(MaFile));
        var accountName = ModelJson.Decode<string>(c, "account_name", options);
        var sharedSecret = ModelJson.Decode<string>(c, "shared_secret", options);
        var identitySecret = ModelJson.Decode<string>(c, "identity_secret", options);
        var revocationCode = ModelJson.DecodeIfPresent<string>(c, "revocation_code", options);
        var deviceID = ModelJson.DecodeIfPresent<string>(c, "device_id", options);
        var steamID = FlexibleString(c, "steamid", options);
        // `try? c.nestedContainer(keyedBy:forKey: .session)`: only a "Session" object is looked into.
        if (steamID is null && c.TryGetProperty("Session", out var session) && session.ValueKind == JsonValueKind.Object)
        {
            steamID = FlexibleString(session, "SteamID", options);
        }
        return new MaFile
        {
            AccountName = accountName, SharedSecret = sharedSecret, IdentitySecret = identitySecret,
            SteamID = steamID, RevocationCode = revocationCode, DeviceID = deviceID,
        };
    }

    public override void Write(Utf8JsonWriter writer, MaFile value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        ModelJson.Encode(writer, "account_name", value.AccountName, options);
        ModelJson.Encode(writer, "shared_secret", value.SharedSecret, options);
        ModelJson.Encode(writer, "identity_secret", value.IdentitySecret, options);
        if (value.SteamID is { } steamID) ModelJson.Encode(writer, "steamid", steamID, options);
        if (value.RevocationCode is { } revocationCode) ModelJson.Encode(writer, "revocation_code", revocationCode, options);
        if (value.DeviceID is { } deviceID) ModelJson.Encode(writer, "device_id", deviceID, options);
        writer.WriteEndObject();
    }

    /// <summary>A string, else an <c>Int64</c>, else a <c>UInt64</c>, written in decimal; nil for anything else.</summary>
    private static string? FlexibleString(JsonElement c, string key, JsonSerializerOptions options)
    {
        if (ModelJson.TryDecode<string>(c, key, options) is { } text) return text;
        if (ModelJson.TryDecodeValue<long>(c, key, options) is { } signed) return signed.ToString(CultureInfo.InvariantCulture);
        if (ModelJson.TryDecodeValue<ulong>(c, key, options) is { } unsigned) return unsigned.ToString(CultureInfo.InvariantCulture);
        return null;
    }
}
