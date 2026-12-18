using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Vault.Core;

// Port of Sources/VaultCore/CargoHandoff.swift.
//
// - CryptoKit (Curve25519 signing and key agreement, HPKE) is CargoCryptoKit.cs. Errors CryptoKit throws there (a
//   signing key that is not 32 bytes, a low-order recipient key) stay outside CargoHandoffError: CryptographicException.
// - Swift's `JSONSerialization.data(withJSONObject:options: .sortedKeys)` writes the payload and the envelope. On
//   macOS 14 that is NSJSONSerialization, which orders keys with Foundation's numeric, case-insensitive comparison
//   (JsonKeyOrder.LegacyFoundation): "grantedAt" before "grantID". The shared vector
//   Tests/VaultCoreTests/Fixtures/cargo-handoff-vectors.json proves it: its sealed payload opens to exactly the bytes
//   this order writes (CargoHandoffTests.TestCargoVectorPayloadUsesLegacyFoundationKeyOrder). The signature covers
//   the header, the encapsulated key and the ciphertext, never JSON text.
// - `CargoPublicKey.encoded()` is a JSONEncoder with .sortedKeys. Its four keys ("fingerprint", "format", "publicKey",
//   "role") sort the same in both orders.
// - ~/Library/Application Support is %LOCALAPPDATA% (see PORTING.md): the handoff folders are
//   %LOCALAPPDATA%\Cargo Handoff and %LOCALAPPDATA%\Cargo Test Handoff, Cargo's public key is
//   %LOCALAPPDATA%\Cargo\pairing\cargo-recipient.pub (Cargo Test likewise).
// - POSIX calls: `lstat` is PlatformFiles.GetKind (a link is never a file or folder here, as with S_IFMT), mode 0700
//   on created folders is AtomicFileWriter.CreateDirectory (an access list naming the user alone), `unlink` is
//   DeleteFile, `open(O_DIRECTORY | O_NOFOLLOW)` plus the flush is PlatformFiles.OpenDirectory(followLinks: false).
// - A Swift Date holds any Double; DateTimeOffset ends at the years 1 and 9999. A token whose "iat" or "exp" lies
//   outside that range is refused as invalidToken instead of producing a grant with such a date.

public sealed class CargoHandoffError : Exception, IEquatable<CargoHandoffError>
{
    public enum Case { Locked, PairingRequired, InvalidPairing, InvalidAccount, InvalidToken, AccountChanged, WriteFailed }

    public Case Kind { get; }

    private CargoHandoffError(Case kind) => Kind = kind;

    public static CargoHandoffError Locked => new(Case.Locked);
    public static CargoHandoffError PairingRequired => new(Case.PairingRequired);
    public static CargoHandoffError InvalidPairing => new(Case.InvalidPairing);
    public static CargoHandoffError InvalidAccount => new(Case.InvalidAccount);
    public static CargoHandoffError InvalidToken => new(Case.InvalidToken);
    public static CargoHandoffError AccountChanged => new(Case.AccountChanged);
    public static CargoHandoffError WriteFailed => new(Case.WriteFailed);

    public override string Message => Kind switch
    {
        Case.Locked => "Unlock Vault to manage Cargo access.",
        Case.PairingRequired => "Create a signing key and pin Cargo’s key in Settings → Cargo first.",
        Case.InvalidPairing => "The pairing key is invalid. Compare and pin the key again.",
        Case.InvalidAccount => "This account needs its login, password, SteamID and mobile Steam Guard details.",
        Case.InvalidToken => "Steam did not return valid sessions for this account.",
        Case.AccountChanged => "The account or network settings changed. Grant access again.",
        _ => "Couldn’t save the Cargo grant. Try again.",
    };

    public bool Equals(CargoHandoffError? other) => other is not null && other.Kind == Kind;
    public override bool Equals(object? obj) => Equals(obj as CargoHandoffError);
    public override int GetHashCode() => Kind.GetHashCode();
    public static bool operator ==(CargoHandoffError? left, CargoHandoffError? right) => left is null ? right is null : left.Equals(right);
    public static bool operator !=(CargoHandoffError? left, CargoHandoffError? right) => !(left == right);
}

/// <summary>Swift's nested <c>CargoPublicKey.Role</c>, hoisted because the record has a <c>Role</c> property.</summary>
public enum CargoPublicKeyRole { Recipient, Signer }

/// <summary>
/// A public key exchanged between Vault and Cargo. Swift's <c>let</c> properties are set only by the two
/// validating constructors; decoding goes through <see cref="CargoPublicKeyConverter"/>, Swift's synthesized
/// <c>Codable</c>.
/// </summary>
[JsonConverter(typeof(CargoPublicKeyConverter))]
public sealed record CargoPublicKey
{
    [JsonPropertyName("format")] public string Format { get; }
    [JsonPropertyName("role")] public CargoPublicKeyRole Role { get; }
    [JsonPropertyName("publicKey")] public ValueBytes PublicKey { get; }
    [JsonPropertyName("fingerprint")] public string Fingerprint { get; }

    internal CargoPublicKey(string format, CargoPublicKeyRole role, ValueBytes publicKey, string fingerprint)
    {
        Format = format; Role = role; PublicKey = publicKey; Fingerprint = fingerprint;
    }

    /// <summary><c>init(role:publicKey:)</c>.</summary>
    public CargoPublicKey(CargoPublicKeyRole role, ReadOnlySpan<byte> publicKey)
    {
        if (publicKey.Length != 32) throw CargoHandoffError.InvalidPairing;
        Format = "cargo-pairing/1"; Role = role; PublicKey = new ValueBytes(publicKey);
        Fingerprint = FingerprintOf(publicKey);
    }

    /// <summary><c>init(data:expectedRole:)</c>.</summary>
    public CargoPublicKey(ReadOnlySpan<byte> data, CargoPublicKeyRole expectedRole)
    {
        CargoPublicKey? value = null;
        if (data.Length <= 8192)
        {
            // `try? JSONDecoder().decode(Self.self, from: data)`: every decoding failure reads as nil.
            try { value = VaultJson.Decode<CargoPublicKey>(data); }
            catch (JsonException) { value = null; }
        }
        if (value is null || value.Format != "cargo-pairing/1" || value.Role != expectedRole || value.PublicKey.Count != 32
            || value.Fingerprint != FingerprintOf(value.PublicKey.AsSpan()))
        {
            throw CargoHandoffError.InvalidPairing;
        }
        Format = value.Format; Role = value.Role; PublicKey = value.PublicKey; Fingerprint = value.Fingerprint;
    }

    /// <summary><c>encoded()</c>: <c>JSONEncoder</c> with <c>.sortedKeys</c>.</summary>
    public byte[] Encoded() => VaultJson.Encode(this, sortedKeys: true);

    /// <summary>
    /// Swift's <c>static func fingerprint(_:)</c>: lower-case hex SHA-256. (C# cannot name a static method like the
    /// <see cref="Fingerprint"/> property.)
    /// </summary>
    public static string FingerprintOf(ReadOnlySpan<byte> key) => SwiftString.Hex(SHA256.HashData(key));

    [JsonIgnore]
    public string DisplayFingerprint
    {
        get
        {
            // `Array(fingerprint.prefix(32))` and four-character groups: a decoded value always has 64 hex digits.
            var characters = Fingerprint.Length > 32 ? Fingerprint[..32] : Fingerprint;
            return string.Join(" ", Enumerable.Range(0, 8).Select(group => characters.Substring(group * 4, 4)));
        }
    }
}

/// <summary>Swift's synthesized <c>Codable</c> for <see cref="CargoPublicKey"/>: four required keys.</summary>
internal sealed class CargoPublicKeyConverter : JsonConverter<CargoPublicKey>
{
    public override CargoPublicKey Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var values = ModelJson.KeyedContainer(ref reader, nameof(CargoPublicKey));
        return new CargoPublicKey(
            ModelJson.Decode<string>(values, "format", options),
            ModelJson.Decode<CargoPublicKeyRole>(values, "role", options),
            ModelJson.Decode<ValueBytes>(values, "publicKey", options),
            ModelJson.Decode<string>(values, "fingerprint", options));
    }

    public override void Write(Utf8JsonWriter writer, CargoPublicKey value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        ModelJson.Encode(writer, "format", value.Format, options);
        ModelJson.Encode(writer, "role", value.Role, options);
        ModelJson.Encode(writer, "publicKey", value.PublicKey, options);
        ModelJson.Encode(writer, "fingerprint", value.Fingerprint, options);
        writer.WriteEndObject();
    }
}

/// <summary>The returned file bytes are ciphertext. Metadata contains no account credentials.</summary>
public sealed class SealedCargoGrant
{
    public string FileName { get; }
    public ValueBytes Bytes { get; }
    public CargoGrant Metadata { get; }

    internal SealedCargoGrant(string fileName, ValueBytes bytes, CargoGrant metadata)
    {
        FileName = fileName; Bytes = bytes; Metadata = metadata;
    }
}

/// <summary>Vault is the only writer. All credential-bearing data is sealed before reaching file APIs.</summary>
public sealed class CargoHandoff
{
    /// <summary>Key order of Swift's <c>JSONSerialization</c> with <c>.sortedKeys</c> on macOS 14; see the note at the top of the file.</summary>
    internal const JsonKeyOrder SerializationKeyOrder = JsonKeyOrder.LegacyFoundation;

    public string Directory { get; }
    internal AtomicFileWriter Writer { get; set; } = new();

    /// <summary>Swift's <c>init(directory:)</c> with its default: %LOCALAPPDATA%\Cargo Handoff.</summary>
    public CargoHandoff() : this(Path.Combine(ApplicationSupport(), "Cargo Handoff")) { }

    public CargoHandoff(string directory)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        Directory = directory;
    }

    public CargoHandoff(CargoDestination destination) : this(Path.Combine(ApplicationSupport(), destination.DisplayName() + " Handoff")) { }

    public static string CargoPublicURL => CargoPublicURLFor(CargoDestination.Cargo);

    /// <summary>Swift's <c>cargoPublicURL(for:)</c>. (C# cannot give a method the name of the property above.)</summary>
    public static string CargoPublicURLFor(CargoDestination destination) =>
        Path.Combine(ApplicationSupport(), destination.DisplayName(), "pairing", "cargo-recipient.pub");

    public string SigningPublicURL => Path.Combine(Directory, "vault-signing.pub");

    public static string FileName(string steamID) => CargoPublicKey.FingerprintOf(Encoding.UTF8.GetBytes(steamID)) + ".grant";

    private string Url(string steamID) => Path.Combine(Directory, FileName(steamID));

    /// <summary>Swift's <c>FileManager.default.urls(for: .applicationSupportDirectory, ...)[0]</c> on Windows.</summary>
    private static string ApplicationSupport()
    {
        var @base = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        // An account without a profile has no such folder; never fall back to a path relative to the current folder.
        if (@base.Length == 0) throw new DirectoryNotFoundException("This Windows account has no local application data folder.");
        return @base;
    }

    /// <summary><c>lstat(...) == 0 &amp;&amp; S_ISREG</c>: a plain file, not a link.</summary>
    public bool Exists(string steamID)
    {
        try { return PlatformFiles.GetKind(Url(steamID)) == PathKind.File; }
        catch (PlatformException) { return false; }
    }

    /// <summary>
    /// <c>Curve25519.Signing.PrivateKey().rawRepresentation</c>, which the app uses to create a pairing. The random
    /// bytes pass through a pinned buffer that is erased; the returned value is what <see cref="CargoPairing"/> stores.
    /// </summary>
    public static ValueBytes NewSigningPrivateKey()
    {
        var key = CargoCryptoKit.NewSigningPrivateKey();
        try { return new ValueBytes(key); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    public static CargoPublicKey SigningPublicKey(CargoPairing pairing)
    {
        ArgumentNullException.ThrowIfNull(pairing);
        if (pairing.SigningPrivateKey.Count != 32) throw CargoHandoffError.InvalidPairing;
        return new CargoPublicKey(CargoPublicKeyRole.Signer, CargoCryptoKit.SigningPublicKey(pairing.SigningPrivateKey.AsSpan()));
    }

    public void PublishSigner(CargoPairing pairing)
    {
        ValidateDirectory(create: true);
        Writer.Write(SigningPublicKey(pairing).Encoded(), SigningPublicURL);
    }

    public void Write(SealedCargoGrant grant)
    {
        ArgumentNullException.ThrowIfNull(grant);
        ValidateDirectory(create: true);
        Writer.Write(grant.Bytes.AsSpan(), Path.Combine(Directory, grant.FileName));
    }

    public void Revoke(string steamID)
    {
        ValidateDirectory(create: false);
        if (!Unlink(Url(steamID))) return;
        // open(directory, O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC); a failure is writeFailed.
        Microsoft.Win32.SafeHandles.SafeFileHandle descriptor;
        try { descriptor = PlatformFiles.OpenDirectory(Directory, followLinks: false); }
        catch (PlatformException) { throw CargoHandoffError.WriteFailed; }
        using (descriptor) AtomicFileWriter.Flush(descriptor);
    }

    /// <summary>
    /// <c>unlink(path)</c>: true when a name was removed, false when there was none (ENOENT); any other failure is
    /// writeFailed. Windows only: POSIX removes a name whatever the file's state, Windows refuses while another
    /// program holds the file without sharing deletion (Cargo reading its grant, a virus scanner) or while it is
    /// marked read-only. A sharing violation is tried again for up to two seconds, as AtomicFileWriter does, and a
    /// read-only mark is taken off a plain file first. DeleteFile never removes a folder, as unlink never does.
    /// </summary>
    private static bool Unlink(string path)
    {
        var waited = 0;
        var clearedReadOnly = false;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                PlatformFiles.DeleteFile(path);
                return true;
            }
            catch (PlatformException error) when (error.IsNotFound)
            {
                return false;
            }
            catch (PlatformException error) when (error.IsSharingViolation && waited < 2000)
            {
                // AtomicFileWriter's pauses: 10, 20, 40, 80, 160, then 250 milliseconds.
                var pause = Math.Min(attempt < 5 ? 10 << attempt : 250, 2000 - waited);
                Thread.Sleep(pause);
                waited += pause;
            }
            catch (PlatformException error) when (error.IsAccessDenied && !clearedReadOnly && ClearReadOnly(path))
            {
                clearedReadOnly = true;
            }
            catch (PlatformException)
            {
                throw CargoHandoffError.WriteFailed;
            }
        }
    }

    /// <summary>Takes the read-only mark off a plain file. False when there is nothing to take off.</summary>
    private static bool ClearReadOnly(string path)
    {
        try
        {
            if (PlatformFiles.GetKind(path) != PathKind.File) return false;
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReadOnly) == 0) return false;
            File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
            return true;
        }
        catch (Exception error) when (error is PlatformException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void ValidateDirectory(bool create)
    {
        PathKind kind;
        try { kind = PlatformFiles.GetKind(Directory); }
        catch (PlatformException) { throw CargoHandoffError.WriteFailed; }
        // Windows reports "not found" where lstat fails with ENOTDIR (a file on the way to the folder); Swift's
        // `errno != ENOENT` makes that writeFailed.
        if (kind == PathKind.Missing && HasFileAncestor(Directory)) throw CargoHandoffError.WriteFailed;
        if (kind != PathKind.Missing)
        {
            if (kind != PathKind.Directory) throw CargoHandoffError.WriteFailed;
        }
        else if (create)
        {
            AtomicFileWriter.CreateDirectory(Directory);
        }
    }

    /// <summary>
    /// True when the nearest existing folder above <paramref name="path"/> is a file. Links on the way are followed,
    /// as lstat follows them, so a link there counts as a folder. An error reading an ancestor is an lstat error.
    /// </summary>
    private static bool HasFileAncestor(string path)
    {
        try
        {
            for (var current = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));
                 !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            {
                var kind = PlatformFiles.GetKind(current);
                if (kind != PathKind.Missing) return kind == PathKind.File;
            }
            return false;
        }
        catch (PlatformException) { return true; }
    }

    public static SealedCargoGrant Seal(Account account, ReadOnlySpan<byte> clientToken, ReadOnlySpan<byte> webToken, CargoPairing pairing,
        ProxyEndpoint? route) => Seal(account, clientToken, webToken, pairing, route, Guid.NewGuid(), DateTimeOffset.UtcNow);

    public static SealedCargoGrant Seal(Account account, ReadOnlySpan<byte> clientToken, ReadOnlySpan<byte> webToken, CargoPairing pairing,
        ProxyEndpoint? route, Guid grantID, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(pairing);
        if (account.SteamID is not { } steamID || steamID.Utf8Count() != 17 || !steamID.All(char.IsAsciiDigit)
            || account.GuardSecrets is not { } secrets || !HasLength(secrets.SharedSecretData, 20) || !HasLength(secrets.IdentitySecretData, 20)
            || secrets.DeviceID is not { Length: > 0 } deviceID)
        {
            throw CargoHandoffError.InvalidAccount;
        }
        if (pairing.CargoPublicKey is not { } recipientBytes || pairing.CargoFingerprint is not { } fingerprint
            || recipientBytes.Count != 32 || CargoPublicKey.FingerprintOf(recipientBytes.AsSpan()) != fingerprint)
        {
            throw CargoHandoffError.PairingRequired;
        }
        var client = Claims(clientToken, steamID, ["client", "web"]);
        var web = Claims(webToken, steamID, ["mobile", "web"]);
        DateTimeOffset expires = client.Expires < web.Expires ? client.Expires : web.Expires,
            issued = client.Issued < web.Issued ? client.Issued : web.Issued;
        if (!(expires > at)) throw CargoHandoffError.InvalidToken;
        var timestamp = SwiftDate.Iso8601(at);
        var grantedAt = SwiftDate.ParseIso8601(timestamp)!.Value;
        var metadata = new CargoGrant { GrantID = grantID, GrantedAt = grantedAt, TokenExpiresAt = expires, Destination = pairing.Destination };
        var signerPublicKey = CargoCryptoKit.SigningPublicKey(pairing.SigningPrivateKey.AsSpan());
        var senderFingerprint = CargoPublicKey.FingerprintOf(signerPublicKey);
        var fileName = FileName(steamID);
        var header = string.Join("\n", "cargo-handoff/1", "grant", grantID.UuidString(), timestamp, senderFingerprint, fingerprint, fileName[..^6]);
        var payload = new JsonObject
        {
            ["steamID"] = steamID, ["vaultAccountID"] = account.Id.UuidString(), ["label"] = account.DisplayName,
            ["grantID"] = grantID.UuidString(), ["grantedAt"] = timestamp, ["tokenIssuedAt"] = SwiftDate.Iso8601(issued),
            ["tokenExpiresAt"] = SwiftDate.Iso8601(expires), ["refreshTokenClient"] = Encoding.UTF8.GetString(clientToken),
            ["refreshTokenWeb"] = Encoding.UTF8.GetString(webToken),
            ["guard"] = new JsonObject { ["sharedSecret"] = secrets.SharedSecret, ["identitySecret"] = secrets.IdentitySecret, ["deviceID"] = deviceID },
        };
        byte[]? plain = null;
        try
        {
            if (route is not null)
            {
                _ = route.ValidatedURL();
                payload["network"] = new JsonObject
                {
                    ["kind"] = route.Kind.RawValue(), ["host"] = route.Host, ["port"] = SwiftNumber.ParseInt(route.Port)!.Value,
                    ["username"] = route.Username, ["password"] = route.Password,
                };
            }
            // The serialized text is a managed string, as the Swift dictionary's strings are; the bytes that are sealed
            // live in a pinned buffer that is erased afterwards (Swift's `plain.resetBytes`).
            var text = VaultJson.SerializeToString(payload, sortedKeys: true, keyOrder: SerializationKeyOrder);
            plain = CargoCryptoKit.SecretBuffer(Encoding.UTF8.GetByteCount(text));
            _ = Encoding.UTF8.GetBytes(text, plain);
            var headerBytes = Encoding.UTF8.GetBytes(header);
            var (encapsulatedKey, ciphertext) = CargoCryptoKit.Seal(recipientBytes.AsSpan(), headerBytes, plain, headerBytes);
            var signature = CargoCryptoKit.Sign(pairing.SigningPrivateKey.AsSpan(),
                [.. Encoding.UTF8.GetBytes(header + "\n"), .. encapsulatedKey, .. ciphertext]);
            var envelope = new JsonObject
            {
                ["format"] = "cargo-handoff/1", ["kind"] = "grant", ["grantID"] = grantID.UuidString(), ["createdAt"] = timestamp,
                ["sender"] = senderFingerprint, ["recipient"] = fingerprint, ["encapsulatedKey"] = Convert.ToBase64String(encapsulatedKey),
                ["ciphertext"] = Convert.ToBase64String(ciphertext), ["signature"] = Convert.ToBase64String(signature),
            };
            return new SealedCargoGrant(fileName, new ValueBytes(VaultJson.Serialize(envelope, sortedKeys: true, keyOrder: SerializationKeyOrder)), metadata);
        }
        finally
        {
            if (plain is not null) CryptographicOperations.ZeroMemory(plain);
            payload.Clear();
        }
    }

    private static bool HasLength(byte[]? data, int length)
    {
        if (data is null) return false;
        var result = data.Length == length;
        CryptographicOperations.ZeroMemory(data);
        return result;
    }

    private static (DateTimeOffset Issued, DateTimeOffset Expires) Claims(ReadOnlySpan<byte> token, string steamID, string[] audiences)
    {
        if (token.Length > 32768 || JWT.Payload(token) is not { } claims || SteamJSONBridge.AsString(claims["sub"]) != steamID
            || SteamJSONBridge.AsStringArray(claims["aud"]) is not { } aud || !audiences.All(audience => aud.Contains(audience))
            || Number(claims["iat"]) is not { } issuedNumber || Number(claims["exp"]) is not { } expiresNumber
            || !double.IsFinite(issuedNumber) || !double.IsFinite(expiresNumber) || !(issuedNumber < expiresNumber)
            || Date(issuedNumber) is not { } issued || Date(expiresNumber) is not { } expires)
        {
            throw CargoHandoffError.InvalidToken;
        }
        return (issued, expires);
    }

    /// <summary><c>(value as? NSNumber)?.doubleValue</c> for an NSNumber that is not a CFBoolean: a JSON number only.</summary>
    private static double? Number(JsonNode? value) =>
        value is JsonValue number && number.GetValueKind() == JsonValueKind.Number
            ? double.Parse(number.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture)
            : null;

    /// <summary><c>Date(timeIntervalSince1970:)</c>, or null outside what DateTimeOffset holds (see the note at the top).</summary>
    private static DateTimeOffset? Date(double seconds)
    {
        try { return SwiftDate.FromUnixSeconds(seconds); }
        catch (Exception error) when (error is OverflowException or ArgumentOutOfRangeException) { return null; }
    }
}
