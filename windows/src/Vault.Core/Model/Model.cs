using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vault.Core;

// Port of Sources/VaultCore/Model.swift.

/// <summary>Everything Vault stores, as one document. Encrypted as a whole on disk.</summary>
public sealed record VaultDocument
{
    [JsonPropertyName("version")] public int Version { get; init; } = 1;
    [JsonPropertyName("groups")] public ValueList<Group> Groups { get; init; } = Group.Defaults;
    [JsonPropertyName("accounts")] public ValueList<Account> Accounts { get; init; } = ValueList<Account>.Empty;
    [JsonPropertyName("proxySettings")] public ProxySettings? ProxySettings { get; init; }
    [JsonPropertyName("cargoPairing")] public CargoPairing? CargoPairing { get; init; }
}

/// <summary>Kept separately from VaultDocument so editing an account never rewrites its history.</summary>
public sealed record HistoryDocument
{
    [JsonPropertyName("version")] public int Version { get; init; } = 1;
    [JsonPropertyName("entries")] public ValueList<HistoryEntry> Entries { get; init; } = ValueList<HistoryEntry>.Empty;
}

public enum HistoryKind { Changed, Deleted, Restored, Created, Imported }

public sealed record HistoryEntry
{
    [JsonPropertyName("id")] public Guid Id { get; init; } = Guid.NewGuid();
    [JsonPropertyName("accountID")] public required Guid AccountID { get; init; }
    [JsonPropertyName("kind")] public required HistoryKind Kind { get; init; }
    [JsonPropertyName("at")] public DateTimeOffset At { get; init; } = DateTimeOffset.UtcNow;
    [JsonPropertyName("summary")] public required string Summary { get; init; }
    /// <summary>Full state before the change. Attachment bytes stay in the encrypted blob store.</summary>
    [JsonPropertyName("before")] public Account? Before { get; init; }
    [JsonPropertyName("changedFields")] public ValueList<string> ChangedFields { get; init; } = ValueList<string>.Empty;
}

/// <summary>
/// An account group. Note for callers: <c>System.Text.RegularExpressions.Group</c> has the same simple
/// name, so a file that imports that namespace must write <c>Vault.Core.Group</c>.
/// </summary>
public sealed record Group
{
    [JsonPropertyName("id")] public Guid Id { get; init; } = Guid.NewGuid();
    [JsonPropertyName("name")] public required string Name { get; init; }
    [JsonPropertyName("colorHex")] public required string ColorHex { get; init; }
    /// <summary>Accounts in a granting group may be read by the engine through the door API.</summary>
    [JsonPropertyName("grantsEngineAccess")] public bool GrantsEngineAccess { get; init; }
    /// <summary>SVG markup shown in place of the color dot in the sidebar. Null shows the dot. See GroupLogo.</summary>
    [JsonPropertyName("logoSVG")] public string? LogoSVG { get; init; }

    /// <summary>Swift's <c>static let defaults</c>: created once per process, so every new document shares these IDs, as on the Mac.</summary>
    public static readonly ValueList<Group> Defaults =
    [
        new Group { Name = "Runners", ColorHex = "#1F3A5F", GrantsEngineAccess = true },
        new Group { Name = "Main", ColorHex = "#5E5CE6" },
        new Group { Name = "Holding", ColorHex = "#34C759" },
    ];
}

/// <summary>Steam Guard material lifted from a maFile. Kept verbatim so export can round-trip.</summary>
public sealed record GuardSecrets
{
    [JsonPropertyName("sharedSecret")] public required string SharedSecret { get; init; }
    [JsonPropertyName("identitySecret")] public required string IdentitySecret { get; init; }
    [JsonPropertyName("revocationCode")] public string? RevocationCode { get; init; }
    [JsonPropertyName("deviceID")] public string? DeviceID { get; init; }
    /// <summary>The original maFile JSON, untouched, for export and for session data Vault does not model.</summary>
    [JsonPropertyName("maFileJSON")] public string? MaFileJSON { get; init; }

    /// <summary>A new array on every call; the caller owns it.</summary>
    [JsonIgnore] public byte[]? SharedSecretData => SwiftBase64.Decode(SharedSecret);
    /// <summary>A new array on every call; the caller owns it.</summary>
    [JsonIgnore] public byte[]? IdentitySecretData => SwiftBase64.Decode(IdentitySecret);

    /// <summary>Never prints the secrets (a record's generated <c>ToString</c> would).</summary>
    public override string ToString() => "<GuardSecrets: redacted>";
}

public enum FieldKind { Text, Secret }

/// <summary>A labeled detail on an account: phone number, e-mail, CD key, wallet code...</summary>
public sealed record Field
{
    [JsonPropertyName("id")] public Guid Id { get; init; } = Guid.NewGuid();
    [JsonPropertyName("label")] public required string Label { get; init; }
    [JsonPropertyName("value")] public required string Value { get; init; }
    [JsonPropertyName("kind")] public FieldKind Kind { get; init; } = FieldKind.Text;

    public static readonly ValueList<string> PresetLabels =
        ["Phone number", "Email", "Recovery email", "CD key", "Wallet code", "Trade URL", "Steam API key", "Profile URL", "Proxy", "Birthday", "Custom"];

    public static FieldKind PresetKind(string label) =>
        label is "CD key" or "Wallet code" or "Steam API key" or "Proxy" ? FieldKind.Secret : FieldKind.Text;

    /// <summary>Never prints the value, which may be secret.</summary>
    public override string ToString() => $"<Field: {Label}>";
}

/// <summary>A file attached to an account. The bytes live in a separate encrypted blob.</summary>
public sealed record Attachment
{
    [JsonPropertyName("id")] public Guid Id { get; init; } = Guid.NewGuid();
    [JsonPropertyName("filename")] public required string Filename { get; init; }
    [JsonPropertyName("label")] public required string Label { get; init; }
    /// <summary>Swift <c>Int</c> (64-bit).</summary>
    [JsonPropertyName("byteCount")] public required long ByteCount { get; init; }
    [JsonPropertyName("addedAt")] public DateTimeOffset AddedAt { get; init; } = DateTimeOffset.UtcNow;
}

public sealed partial record Account
{
    [JsonPropertyName("id")] public Guid Id { get; init; } = Guid.NewGuid();
    [JsonPropertyName("displayName")] public required string DisplayName { get; init; }
    [JsonPropertyName("login")] public required string Login { get; init; }
    [JsonPropertyName("password")] public string Password { get; init; } = "";
    [JsonPropertyName("steamID")] public string? SteamID { get; init; }
    [JsonPropertyName("guardSecrets")] public GuardSecrets? GuardSecrets { get; init; }
    [JsonPropertyName("groupID")] public Guid? GroupID { get; init; }
    [JsonPropertyName("archived")] public bool Archived { get; init; }
    [JsonPropertyName("agentVisible")] public bool AgentVisible { get; init; }
    [JsonPropertyName("fields")] public ValueList<Field> Fields { get; init; } = ValueList<Field>.Empty;
    [JsonPropertyName("notes")] public string Notes { get; init; } = "";
    [JsonPropertyName("attachments")] public ValueList<Attachment> Attachments { get; init; } = ValueList<Attachment>.Empty;
    /// <summary>Steam web session (tokens) used for trade confirmations. Null until the user signs in.</summary>
    [JsonPropertyName("webSession")] public WebSession? WebSession { get; init; }
    /// <summary>Opt-in collection settings and non-secret status, inside the encrypted document.</summary>
    [JsonPropertyName("steamDetailsOptions")] public SteamDetailsOptions? SteamDetailsOptions { get; init; }
    [JsonPropertyName("steamDetailsLastSavedAt")] public DateTimeOffset? SteamDetailsLastSavedAt { get; init; }
    [JsonPropertyName("steamDetailsSummary")] public string? SteamDetailsSummary { get; init; }
    [JsonPropertyName("steamRegistration")] public SteamRegistration? SteamRegistration { get; init; }
    [JsonPropertyName("steamGuardSetup")] public SteamGuardSetupRecord? SteamGuardSetup { get; init; }
    /// <summary>Grant metadata only. Cargo refresh tokens remain in the sealed handoff file.</summary>
    [JsonPropertyName("cargoGrant")] public CargoGrant? CargoGrant { get; init; }
    /// <summary>
    /// When Vault itself activated this account's authenticator. Imported maFiles
    /// carry their own link time instead; see <see cref="TradeHold"/>.
    /// </summary>
    [JsonPropertyName("guardAddedAt")] public DateTimeOffset? GuardAddedAt { get; init; }
    /// <summary>Starred in the sidebar's Favorites list. Optional so vaults saved before it still decode.</summary>
    [JsonPropertyName("favorite")] public bool? Favorite { get; init; }
    [JsonPropertyName("createdAt")] public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    [JsonPropertyName("updatedAt")] public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;

    public Account() { }

    /// <summary>Builds an account from a parsed maFile plus its raw JSON (Swift's <c>init(maFile:rawJSON:groupID:)</c>).</summary>
    [SetsRequiredMembers]
    public Account(MaFile maFile, string? rawJSON, Guid? groupID = null)
    {
        DisplayName = maFile.AccountName;
        Login = maFile.AccountName;
        SteamID = maFile.SteamID;
        GuardSecrets = new GuardSecrets
        {
            SharedSecret = maFile.SharedSecret, IdentitySecret = maFile.IdentitySecret,
            RevocationCode = maFile.RevocationCode, DeviceID = maFile.DeviceID, MaFileJSON = rawJSON,
        };
        GroupID = groupID;
    }

    [JsonIgnore] public bool HasGuard => GuardSecrets?.SharedSecretData is not null;

    [JsonIgnore] public bool IsFavorite => Favorite == true;

    /// <summary>Two-letter avatar text: "Harbor 01" -> "H1", "Main" -> "MA", "quietmain" -> "QU".</summary>
    [JsonIgnore]
    public string Initials
    {
        get
        {
            // Swift splits on the Character " " and works on Characters (grapheme clusters) throughout.
            var parts = ModelText.Split(DisplayName, " ");
            if (parts.Count >= 2)
            {
                var a = ModelText.Elements(parts[0])[0];
                var b = ModelText.Elements(parts[^1]);
                var second = b.All(ModelText.IsNumber) ? b[^1] : b[0];
                return ModelText.Uppercased(a + second);
            }
            var prefix = ModelText.Elements(DisplayName);
            return ModelText.Uppercased(string.Concat(prefix.Take(2)));
        }
    }

    /// <summary>Never prints the password or secrets (a record's generated <c>ToString</c> would).</summary>
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"<Account: {Id.UuidString()}>");
}

/// <summary>Fixed application destinations; never accept arbitrary handoff paths from documents.</summary>
public enum CargoDestination { Cargo, CargoTest }

public static class CargoDestinationExtensions
{
    public static string DisplayName(this CargoDestination destination) => destination == CargoDestination.Cargo ? "Cargo" : "Cargo Test";
}

/// <summary>Standing grant metadata; revocation preserves the account and its history.</summary>
[JsonConverter(typeof(CargoGrantConverter))]
public sealed record CargoGrant
{
    [JsonPropertyName("grantID")] public required Guid GrantID { get; init; }
    [JsonPropertyName("grantedAt")] public required DateTimeOffset GrantedAt { get; init; }
    [JsonPropertyName("tokenExpiresAt")] public required DateTimeOffset TokenExpiresAt { get; init; }
    [JsonPropertyName("revokedAt")] public DateTimeOffset? RevokedAt { get; init; }
    [JsonPropertyName("destination")] public CargoDestination Destination { get; init; } = CargoDestination.Cargo;
}

/// <summary>
/// Swift's hand-written <c>init(from:)</c>: <c>destination</c> is read with <c>decodeIfPresent ?? .cargo</c>, so a
/// missing key and a JSON null both mean <c>.cargo</c> (grants saved before destinations existed). Encoding is
/// the synthesized one: every key, a nil <c>revokedAt</c> left out.
/// </summary>
internal sealed class CargoGrantConverter : JsonConverter<CargoGrant>
{
    public override CargoGrant Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var values = ModelJson.KeyedContainer(ref reader, nameof(CargoGrant));
        return new CargoGrant
        {
            GrantID = ModelJson.Decode<Guid>(values, "grantID", options),
            GrantedAt = ModelJson.Decode<DateTimeOffset>(values, "grantedAt", options),
            TokenExpiresAt = ModelJson.Decode<DateTimeOffset>(values, "tokenExpiresAt", options),
            RevokedAt = ModelJson.DecodeIfPresentValue<DateTimeOffset>(values, "revokedAt", options),
            Destination = ModelJson.DecodeIfPresentValue<CargoDestination>(values, "destination", options) ?? CargoDestination.Cargo,
        };
    }

    public override void Write(Utf8JsonWriter writer, CargoGrant value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        ModelJson.Encode(writer, "grantID", value.GrantID, options);
        ModelJson.Encode(writer, "grantedAt", value.GrantedAt, options);
        ModelJson.Encode(writer, "tokenExpiresAt", value.TokenExpiresAt, options);
        if (value.RevokedAt is { } revokedAt) ModelJson.Encode(writer, "revokedAt", revokedAt, options);
        ModelJson.Encode(writer, "destination", value.Destination, options);
        writer.WriteEndObject();
    }
}

/// <summary>
/// Private material is encoded only as part of the encrypted VaultDocument.
/// Public-key exports use a separate, explicitly public representation in V-3.
/// </summary>
[JsonConverter(typeof(CargoPairingConverter))]
public sealed record CargoPairing
{
    [JsonPropertyName("signingPrivateKey")] public required ValueBytes SigningPrivateKey { get; init; }
    [JsonPropertyName("cargoPublicKey")] public ValueBytes? CargoPublicKey { get; init; }
    [JsonPropertyName("cargoFingerprint")] public string? CargoFingerprint { get; init; }
    [JsonPropertyName("destination")] public CargoDestination Destination { get; init; } = CargoDestination.Cargo;

    /// <summary>Swift's <c>description</c> and <c>debugDescription</c>; the record's generated member dump is replaced too.</summary>
    public override string ToString() => "<CargoPairing: redacted>";
}

/// <summary>Swift's hand-written <c>init(from:)</c> (see <see cref="CargoGrantConverter"/>) and synthesized <c>encode(to:)</c>.</summary>
internal sealed class CargoPairingConverter : JsonConverter<CargoPairing>
{
    public override CargoPairing Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var values = ModelJson.KeyedContainer(ref reader, nameof(CargoPairing));
        return new CargoPairing
        {
            SigningPrivateKey = ModelJson.Decode<ValueBytes>(values, "signingPrivateKey", options),
            CargoPublicKey = ModelJson.DecodeIfPresent<ValueBytes>(values, "cargoPublicKey", options),
            CargoFingerprint = ModelJson.DecodeIfPresent<string>(values, "cargoFingerprint", options),
            Destination = ModelJson.DecodeIfPresentValue<CargoDestination>(values, "destination", options) ?? CargoDestination.Cargo,
        };
    }

    public override void Write(Utf8JsonWriter writer, CargoPairing value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        ModelJson.Encode(writer, "signingPrivateKey", value.SigningPrivateKey, options);
        if (value.CargoPublicKey is { } publicKey) ModelJson.Encode(writer, "cargoPublicKey", publicKey, options);
        if (value.CargoFingerprint is { } fingerprint) ModelJson.Encode(writer, "cargoFingerprint", fingerprint, options);
        ModelJson.Encode(writer, "destination", value.Destination, options);
        writer.WriteEndObject();
    }
}
