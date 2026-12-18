using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vault.Core.Tests;

// Tests added on Windows (no Swift original): the shared vector byte for byte, the JSON key order of the sealed
// payload, every malformed input of the Cargo writer, and the CryptoKit stand-in (CargoCryptoKit).

public class CargoHandoffVectorTests
{
    private static JsonObject Vector() =>
        Assert.IsType<JsonObject>(VaultJson.Parse(File.ReadAllBytes(Path.Combine(RepoPaths.CoreFixtures, "cargo-handoff-vectors.json"))));

    private static byte[] Base64(JsonNode? node) => Assert.IsType<byte[]>(SwiftBase64.Decode(Assert.IsType<string>(CargoJson.Text(node))));

    private static string Header(JsonObject envelope, string fileName) =>
        string.Join("\n", new[] { "format", "kind", "grantID", "createdAt", "sender", "recipient" }
            .Select(key => Assert.IsType<string>(CargoJson.Text(envelope[key]))).Append(fileName[..^6]));

    /// <summary>The payload CryptoKit sealed in the shared vector, as bytes.</summary>
    private static byte[] VectorPlaintext()
    {
        var vector = Vector();
        var envelope = Assert.IsType<JsonObject>(vector["envelope"]);
        var header = Encoding.UTF8.GetBytes(Header(envelope, CargoJson.Text(vector["fileName"])!));
        return CargoCryptoKit.Open(Base64(vector["recipientPrivateKey"]), header, Base64(envelope["encapsulatedKey"]), Base64(envelope["ciphertext"]), header);
    }

    [Fact]
    public void TestCargoVectorPayloadUsesLegacyFoundationKeyOrder()
    {
        var plaintext = VectorPlaintext();
        var parsed = VaultJson.Parse(plaintext);
        // NSJSONSerialization (.sortedKeys) on macOS 14: "grantedAt" sorts before "grantID".
        Assert.Equal(plaintext, VaultJson.Serialize(parsed, sortedKeys: true, keyOrder: JsonKeyOrder.LegacyFoundation));
        Assert.NotEqual(plaintext, VaultJson.Serialize(parsed, sortedKeys: true, keyOrder: JsonKeyOrder.Utf8));
        var text = Encoding.UTF8.GetString(plaintext);
        Assert.True(text.IndexOf("\"grantedAt\"", StringComparison.Ordinal) < text.IndexOf("\"grantID\"", StringComparison.Ordinal));
        Assert.Equal(JsonKeyOrder.LegacyFoundation, CargoHandoff.SerializationKeyOrder);
    }

    [Fact]
    public void TestCargoSealReproducesVectorPayloadAndPublicFieldsExactly()
    {
        var vector = Vector();
        var envelope = Assert.IsType<JsonObject>(vector["envelope"]);
        var fixture = new CargoWriterFixture();
        Assert.Equal(Base64(vector["recipientPrivateKey"]), fixture.Recipient);
        var grant = fixture.Seal();
        Assert.Equal(CargoJson.Text(vector["fileName"]), grant.FileName);
        Assert.Equal(Base64(vector["signerPublicKey"]), CargoHandoff.SigningPublicKey(fixture.Pairing).PublicKey.ToArray());
        var mine = Assert.IsType<JsonObject>(VaultJson.Parse(grant.Bytes.AsSpan()));
        foreach (var key in new[] { "format", "kind", "grantID", "createdAt", "sender", "recipient" })
            Assert.Equal(CargoJson.Text(envelope[key]), CargoJson.Text(mine[key]));
        Assert.Equal(envelope.Select(pair => pair.Key).Order(StringComparer.Ordinal), mine.Select(pair => pair.Key).Order(StringComparer.Ordinal));
        // Everything but the random ephemeral key and the (randomised in CryptoKit) signature is reproducible.
        Assert.Equal(VectorPlaintext(), CargoWriterFixture.OpenBytes(grant, fixture.Pairing, fixture.Recipient));
        Assert.Equal(Base64(envelope["ciphertext"]).Length, Base64(mine["ciphertext"]).Length);
        // The envelope as Swift's JSONSerialization writes it: sorted keys, "\/" for slashes, no spaces.
        var bytes = Encoding.UTF8.GetString(grant.Bytes.AsSpan());
        Assert.StartsWith("{\"ciphertext\":\"", bytes, StringComparison.Ordinal);
        Assert.Contains("\"createdAt\":\"1970-01-01T00:16:40Z\",\"encapsulatedKey\":\"", bytes, StringComparison.Ordinal);
        Assert.Contains("\"format\":\"cargo-handoff\\/1\",\"grantID\":\"11111111-2222-3333-4444-555555555555\",\"kind\":\"grant\",\"recipient\":\"19bd195f8fa9ecb95fdaa8ddd5c96f9101c547d53d8a889f0e105e473b0aff36\",\"sender\":\"b4c1ece898ece24e24e601232f95c6a18971689a0dd669e6d78218537c21c389\",\"signature\":\"",
            bytes, StringComparison.Ordinal);
        Assert.Equal(VaultJson.Serialize(VaultJson.Parse(grant.Bytes.AsSpan()), sortedKeys: true, keyOrder: JsonKeyOrder.LegacyFoundation), grant.Bytes.ToArray());
    }

    [Fact]
    public void TestCargoVectorRejectsEveryAlteredPart()
    {
        var vector = Vector();
        var envelope = Assert.IsType<JsonObject>(vector["envelope"]);
        var header = Encoding.UTF8.GetBytes(Header(envelope, CargoJson.Text(vector["fileName"])!));
        byte[] recipient = Base64(vector["recipientPrivateKey"]), encapsulated = Base64(envelope["encapsulatedKey"]),
            ciphertext = Base64(envelope["ciphertext"]), signature = Base64(envelope["signature"]), signer = Base64(vector["signerPublicKey"]);
        byte[] signed = [.. header, (byte)'\n', .. encapsulated, .. ciphertext];
        Assert.True(CargoCryptoKit.IsValidSignature(signer, signature, signed));
        for (var bit = 0; bit < signed.Length * 8; bit += 97)
        {
            var changed = signed.ToArray(); changed[bit / 8] ^= (byte)(1 << (bit % 8));
            Assert.False(CargoCryptoKit.IsValidSignature(signer, signature, changed));
        }
        for (var bit = 0; bit < 512; bit += 7)
        {
            var changed = signature.ToArray(); changed[bit / 8] ^= (byte)(1 << (bit % 8));
            Assert.False(CargoCryptoKit.IsValidSignature(signer, changed, signed));
        }
        Assert.False(CargoCryptoKit.IsValidSignature(signer, signature[..63], signed));
        Assert.False(CargoCryptoKit.IsValidSignature(signer, [.. signature, 0], signed));
        Assert.ThrowsAny<CryptographicException>(() => CargoCryptoKit.IsValidSignature(signer[..31], signature, signed));
        // S + L (the group order) is the same scalar but not canonical: CryptoKit refuses it, and so must this.
        var nonCanonical = signature.ToArray();
        AddGroupOrder(nonCanonical.AsSpan(32));
        Assert.False(CargoCryptoKit.IsValidSignature(signer, nonCanonical, signed));

        for (var index = 0; index < ciphertext.Length; index += 13)
        {
            var changed = ciphertext.ToArray(); changed[index] ^= 0x01;
            Assert.ThrowsAny<CryptographicException>(() => CargoCryptoKit.Open(recipient, header, encapsulated, changed, header));
        }
        var altered = header.ToArray(); altered[^1] ^= 1;
        Assert.ThrowsAny<CryptographicException>(() => CargoCryptoKit.Open(recipient, altered, encapsulated, ciphertext, header));
        Assert.ThrowsAny<CryptographicException>(() => CargoCryptoKit.Open(recipient, header, encapsulated, ciphertext, altered));
        var otherKey = encapsulated.ToArray(); otherKey[0] ^= 1;
        Assert.ThrowsAny<CryptographicException>(() => CargoCryptoKit.Open(recipient, header, otherKey, ciphertext, header));
        var otherRecipient = recipient.ToArray(); otherRecipient[5] ^= 1;
        Assert.ThrowsAny<CryptographicException>(() => CargoCryptoKit.Open(otherRecipient, header, encapsulated, ciphertext, header));
        Assert.ThrowsAny<CryptographicException>(() => CargoCryptoKit.Open(recipient, header, encapsulated, ciphertext[..^1], header));
        Assert.ThrowsAny<CryptographicException>(() => CargoCryptoKit.Open(recipient, header, encapsulated, ciphertext[..15], header));
        Assert.ThrowsAny<CryptographicException>(() => CargoCryptoKit.Open(recipient, header, encapsulated[..31], ciphertext, header));
        Assert.ThrowsAny<CryptographicException>(() => CargoCryptoKit.Open(recipient[..31], header, encapsulated, ciphertext, header));
    }

    /// <summary>Adds L = 2^252 + 27742317777372353535851937790883648493 to a little-endian 32-byte scalar.</summary>
    private static void AddGroupOrder(Span<byte> scalar)
    {
        ReadOnlySpan<byte> order =
        [
            0xED, 0xD3, 0xF5, 0x5C, 0x1A, 0x63, 0x12, 0x58, 0xD6, 0x9C, 0xF7, 0xA2, 0xDE, 0xF9, 0xDE, 0x14,
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x10,
        ];
        var carry = 0;
        for (var i = 0; i < 32; i++)
        {
            var sum = scalar[i] + order[i] + carry;
            scalar[i] = (byte)sum;
            carry = sum >> 8;
        }
    }
}

public class CargoHandoffValidationTests
{
    private static readonly Guid GrantID = SwiftUuid.Parse("11111111-2222-3333-4444-555555555555")!.Value;

    private static SealedCargoGrant Seal(CargoWriterFixture fixture, Account? account = null, byte[]? client = null, byte[]? web = null,
        CargoPairing? pairing = null, ProxyEndpoint? route = null, DateTimeOffset? at = null) =>
        CargoHandoff.Seal(account ?? fixture.Account, client ?? fixture.Client, web ?? fixture.Web, pairing ?? fixture.Pairing, route, GrantID, at ?? fixture.Now);

    private static CargoHandoffError SealError(CargoWriterFixture fixture, Account? account = null, byte[]? client = null, byte[]? web = null,
        CargoPairing? pairing = null, DateTimeOffset? at = null) =>
        Assert.Throws<CargoHandoffError>(() => Seal(fixture, account, client, web, pairing, at: at));

    [Fact]
    public void TestCargoRoundTripBetweenTwoFreshKeyPairs()
    {
        var fixture = new CargoWriterFixture();
        var recipient = RandomNumberGenerator.GetBytes(32);
        var recipientPublic = CargoCryptoKit.AgreementPublicKey(recipient);
        var pairing = new CargoPairing
        {
            SigningPrivateKey = CargoHandoff.NewSigningPrivateKey(), CargoPublicKey = new ValueBytes(recipientPublic),
            CargoFingerprint = CargoPublicKey.FingerprintOf(recipientPublic), Destination = CargoDestination.CargoTest,
        };
        Assert.Equal(32, pairing.SigningPrivateKey.Count);
        Assert.NotEqual(pairing.SigningPrivateKey, CargoHandoff.NewSigningPrivateKey());
        // The overload without a grant ID and a time uses a new UUID and the current time.
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var client = CargoWriterFixture.Token(["client", "web"], iat: now - 60, exp: now + 3600);
        var web = CargoWriterFixture.Token(["mobile", "web"], iat: now - 60, exp: now + 3600);
        var first = CargoHandoff.Seal(fixture.Account, client, web, pairing, route: null);
        var second = CargoHandoff.Seal(fixture.Account, client, web, pairing, route: null);
        Assert.InRange((first.Metadata.GrantedAt - DateTimeOffset.UtcNow).TotalSeconds, -60, 1);
        Assert.NotEqual(first.Metadata.GrantID, second.Metadata.GrantID);
        Assert.Equal(CargoDestination.CargoTest, first.Metadata.Destination);
        var opened = Assert.IsType<JsonObject>(VaultJson.Parse(CargoWriterFixture.OpenBytes(first, pairing, recipient)));
        Assert.Equal(first.Metadata.GrantID.UuidString(), CargoJson.Text(opened["grantID"]));
        Assert.Equal(fixture.Account.Id.UuidString(), CargoJson.Text(opened["vaultAccountID"]));
        // A second grant to the same recipient uses a new ephemeral key.
        var a = Assert.IsType<JsonObject>(VaultJson.Parse(first.Bytes.AsSpan()));
        var b = Assert.IsType<JsonObject>(VaultJson.Parse(second.Bytes.AsSpan()));
        Assert.NotEqual(CargoJson.Text(a["encapsulatedKey"]), CargoJson.Text(b["encapsulatedKey"]));
        // Only the pinned recipient opens it; another signer's key does not verify it.
        Assert.ThrowsAny<CryptographicException>(() => CargoWriterFixture.OpenBytes(first, pairing, RandomNumberGenerator.GetBytes(32)));
        var otherSigner = CargoHandoff.SigningPublicKey(pairing with { SigningPrivateKey = CargoHandoff.NewSigningPrivateKey() }).PublicKey.ToArray();
        var header = string.Join("\n", new[] { "format", "kind", "grantID", "createdAt", "sender", "recipient" }.Select(key => CargoJson.Text(a[key])).Append(first.FileName[..^6]));
        byte[] signed = [.. Encoding.UTF8.GetBytes(header + "\n"), .. SwiftBase64.Decode(CargoJson.Text(a["encapsulatedKey"])!)!, .. SwiftBase64.Decode(CargoJson.Text(a["ciphertext"])!)!];
        var signature = SwiftBase64.Decode(CargoJson.Text(a["signature"])!)!;
        Assert.True(CargoCryptoKit.IsValidSignature(CargoHandoff.SigningPublicKey(pairing).PublicKey.AsSpan(), signature, signed));
        Assert.False(CargoCryptoKit.IsValidSignature(otherSigner, signature, signed));
    }

    [Fact]
    public void TestCargoGrantMetadataAndPayloadDatesAndNetwork()
    {
        var fixture = new CargoWriterFixture();
        var client = CargoWriterFixture.Token(["web", "client", "extra"], iat: 950, exp: 3000);
        var web = CargoWriterFixture.Token(["mobile", "web"], iat: 900.5, exp: 2500.25);
        var route = new ProxyEndpoint { Kind = ProxyEndpointKind.Socks5, Host = "proxy.example", Port = "1080", Username = "user", Password = "pass/word" };
        var grant = Seal(fixture, client: client, web: web, route: route, at: SwiftDate.FromUnixSeconds(1000.75));
        Assert.Equal(GrantID, grant.Metadata.GrantID);
        Assert.Equal(SwiftDate.FromUnixSeconds(1000), grant.Metadata.GrantedAt);
        Assert.Equal(SwiftDate.FromUnixSeconds(2500.25), grant.Metadata.TokenExpiresAt);
        Assert.Null(grant.Metadata.RevokedAt);
        Assert.Equal(CargoDestination.Cargo, grant.Metadata.Destination);
        Assert.Equal(CargoHandoff.FileName("76561198000000000"), grant.FileName);
        var plain = Encoding.UTF8.GetString(CargoWriterFixture.OpenBytes(grant, fixture.Pairing, fixture.Recipient));
        Assert.Equal(
            "{\"grantedAt\":\"1970-01-01T00:16:40Z\",\"grantID\":\"11111111-2222-3333-4444-555555555555\"," +
            "\"guard\":{\"deviceID\":\"android:fixture\",\"identitySecret\":\"AgICAgICAgICAgICAgICAgICAgI=\",\"sharedSecret\":\"AQEBAQEBAQEBAQEBAQEBAQEBAQE=\"}," +
            "\"label\":\"Synthetic writer fixture\"," +
            "\"network\":{\"host\":\"proxy.example\",\"kind\":\"socks5\",\"password\":\"pass\\/word\",\"port\":1080,\"username\":\"user\"}," +
            $"\"refreshTokenClient\":\"{Encoding.UTF8.GetString(client)}\",\"refreshTokenWeb\":\"{Encoding.UTF8.GetString(web)}\"," +
            "\"steamID\":\"76561198000000000\",\"tokenExpiresAt\":\"1970-01-01T00:41:40Z\",\"tokenIssuedAt\":\"1970-01-01T00:15:00Z\"," +
            "\"vaultAccountID\":\"AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE\"}", plain);
        var envelope = Assert.IsType<JsonObject>(VaultJson.Parse(grant.Bytes.AsSpan()));
        Assert.Equal("1970-01-01T00:16:40Z", CargoJson.Text(envelope["createdAt"]));
        // An invalid route is refused with the proxy's own error before anything is sealed.
        Assert.Equal(ProxyError.InvalidEndpoint, Assert.Throws<ProxyError>(() => Seal(fixture, route: route with { Port = "0" })));
    }

    [Fact]
    public void TestCargoInvalidAccountsAreRefused()
    {
        var fixture = new CargoWriterFixture();
        var secrets = fixture.Account.GuardSecrets!;
        foreach (var account in new[]
        {
            fixture.Account with { SteamID = null },
            fixture.Account with { SteamID = "7656119800000000" },
            fixture.Account with { SteamID = "765611980000000000" },
            fixture.Account with { SteamID = "7656119800000000a" },
            fixture.Account with { SteamID = "７6561198000000000" },
            fixture.Account with { GuardSecrets = null },
            fixture.Account with { GuardSecrets = secrets with { SharedSecret = Convert.ToBase64String(new byte[19]) } },
            fixture.Account with { GuardSecrets = secrets with { SharedSecret = "not base64" } },
            fixture.Account with { GuardSecrets = secrets with { IdentitySecret = Convert.ToBase64String(new byte[21]) } },
            fixture.Account with { GuardSecrets = secrets with { DeviceID = null } },
            fixture.Account with { GuardSecrets = secrets with { DeviceID = "" } },
        })
        {
            Assert.Equal(CargoHandoffError.InvalidAccount, SealError(fixture, account: account));
        }
    }

    [Fact]
    public void TestCargoMissingOrMismatchedPinsAreRefused()
    {
        var fixture = new CargoWriterFixture();
        var key = fixture.Pairing.CargoPublicKey!.ToArray();
        foreach (var pairing in new[]
        {
            fixture.Pairing with { CargoPublicKey = null },
            fixture.Pairing with { CargoFingerprint = null },
            fixture.Pairing with { CargoPublicKey = new ValueBytes(key[..31]), CargoFingerprint = CargoPublicKey.FingerprintOf(key[..31]) },
            fixture.Pairing with { CargoPublicKey = new ValueBytes([.. key, 0]), CargoFingerprint = CargoPublicKey.FingerprintOf([.. key, 0]) },
            fixture.Pairing with { CargoFingerprint = fixture.Pairing.CargoFingerprint!.ToUpperInvariant() },
        })
        {
            Assert.Equal(CargoHandoffError.PairingRequired, SealError(fixture, pairing: pairing));
        }
        // A signing key of the wrong size is CryptoKit's error in Swift (thrown after the token checks), not a CargoHandoffError.
        Assert.ThrowsAny<CryptographicException>(() => Seal(fixture, pairing: fixture.Pairing with { SigningPrivateKey = new ValueBytes(new byte[31]) }));
        Assert.Equal(CargoHandoffError.InvalidToken, SealError(fixture, client: fixture.Web,
            pairing: fixture.Pairing with { SigningPrivateKey = new ValueBytes(new byte[31]) }));
        Assert.Equal(CargoHandoffError.InvalidPairing,
            Assert.Throws<CargoHandoffError>(() => CargoHandoff.SigningPublicKey(fixture.Pairing with { SigningPrivateKey = new ValueBytes(new byte[33]) })));
    }

    /// <summary>X25519 public keys of small order, and encodings of them that are not reduced or have the top bit set.</summary>
    public static TheoryData<string> LowOrderPoints => new()
    {
        "0000000000000000000000000000000000000000000000000000000000000000",
        "0100000000000000000000000000000000000000000000000000000000000000",
        "e0eb7a7c3b41b8ae1656e3faf19fc46ada098deb9c32b1fd866205165f49b800",
        "5f9c95bca3508c24b1d0b1559c83ef5b04445cc4581c8e86d8224eddd09f1157",
        "ecffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff7f",
        "edffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff7f",
        "eeffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff7f",
        "0000000000000000000000000000000000000000000000000000000000000080",
        "0100000000000000000000000000000000000000000000000000000000000080",
        "e0eb7a7c3b41b8ae1656e3faf19fc46ada098deb9c32b1fd866205165f49b880",
        "5f9c95bca3508c24b1d0b1559c83ef5b04445cc4581c8e86d8224eddd09f11d7",
        "ecffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff",
        "edffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff",
        "eeffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff",
    };

    [Theory]
    [MemberData(nameof(LowOrderPoints))]
    public void TestCargoLowOrderRecipientKeyIsRefused(string hex)
    {
        var fixture = new CargoWriterFixture();
        var point = Convert.FromHexString(hex);
        var pairing = fixture.Pairing with { CargoPublicKey = new ValueBytes(point), CargoFingerprint = CargoPublicKey.FingerprintOf(point) };
        Assert.ThrowsAny<CryptographicException>(() => Seal(fixture, pairing: pairing));
        // The recipient side refuses the same points as an encapsulated key.
        Assert.ThrowsAny<CryptographicException>(() => CargoCryptoKit.Open(fixture.Recipient, "h"u8, point, new byte[32], "h"u8));
    }

    [Fact]
    public void TestCargoTokenClaimsAreCheckedExactly()
    {
        var fixture = new CargoWriterFixture();
        byte[] Client(JsonObject claims) => CargoWriterFixture.TokenWithClaims(claims);
        JsonObject Claims(JsonNode? aud = null, JsonNode? sub = null, JsonNode? iat = null, JsonNode? exp = null) => new()
        {
            ["sub"] = sub ?? "76561198000000000", ["aud"] = aud ?? new JsonArray("client", "web"), ["iat"] = iat ?? 900, ["exp"] = exp ?? 2000,
        };
        var refused = new List<byte[]>
        {
            CargoWriterFixture.Token(["client"]),                                   // missing audience "web"
            CargoWriterFixture.Token(["web"]),
            CargoWriterFixture.Token(["Client", "web"]),                            // audiences are case-sensitive
            CargoWriterFixture.Token(["client", "web"], sub: "76561198000000001"),
            Client(Claims(aud: "client web")),
            Client(Claims(aud: new JsonArray("client", "web", 1))),
            Client(Claims(sub: 76561198000000000)),
            Client(Claims(iat: "900")),
            Client(Claims(exp: true)),
            Client(new JsonObject { ["sub"] = "76561198000000000", ["aud"] = new JsonArray("client", "web"), ["iat"] = 900, ["exp"] = null }),
            Client(Claims(iat: 2000, exp: 2000)),                                    // issued must be before expiry
            Client(Claims(iat: 2001, exp: 2000)),
            Client(Claims(exp: 1000)),                                               // expired at `at`
            Client(Claims(exp: 999.999)),
            CargoWriterFixture.TokenWithJson("{\"aud\":[\"client\",\"web\"],\"exp\":1e400,\"iat\":900,\"sub\":\"76561198000000000\"}"), // not finite
            Client(Claims(exp: 1e300)),                                              // beyond DateTimeOffset (Windows only)
            Client(Claims(iat: -1e300)),
            Client(new JsonObject { ["sub"] = "76561198000000000", ["aud"] = new JsonArray("client", "web"), ["exp"] = 2000 }),
            Client(new JsonObject { ["sub"] = "76561198000000000", ["aud"] = new JsonArray("client", "web"), ["iat"] = 900 }),
            Encoding.UTF8.GetBytes("e30." + Convert.ToBase64String("{\"sub\":\"x\"}"u8.ToArray())),          // two parts
            Encoding.UTF8.GetBytes("e30.e30.SYNTHETIC.extra"),                                               // four parts
            Encoding.UTF8.GetBytes(".e30.SYNTHETIC"),
            Encoding.UTF8.GetBytes("e30..SYNTHETIC"),
            Encoding.UTF8.GetBytes("e30.e30."),
            Encoding.UTF8.GetBytes("e30.!!!!.SYNTHETIC"),                                                    // not base64
            Encoding.UTF8.GetBytes("e30.WzFd.SYNTHETIC"),                                                    // "[1]": not an object
            Array.Empty<byte>(),
        };
        var huge = new List<byte>(CargoWriterFixture.Token(["client", "web"]));
        huge.AddRange(Enumerable.Repeat((byte)'A', 32769 - huge.Count));
        refused.Add([.. huge]);
        foreach (var token in refused)
        {
            Assert.Equal(CargoHandoffError.InvalidToken, SealError(fixture, client: token));
            Assert.Equal(CargoHandoffError.InvalidToken, SealError(fixture, web: token));
        }
        // Accepted: a fractional expiry just after `at`, extra audiences, an issue time in the future (Swift checks
        // only issued < expires, never issued against now), and a token of exactly 32768 bytes.
        _ = Seal(fixture, client: Client(Claims(exp: 1000.001)));
        _ = Seal(fixture, client: CargoWriterFixture.Token(["x", "web", "client"]));
        _ = Seal(fixture, client: Client(Claims(iat: 1500)));
        var padded = new JsonObject { ["sub"] = "76561198000000000", ["aud"] = new JsonArray("client", "web"), ["iat"] = 900, ["exp"] = 2000 };
        var token32768 = CargoWriterFixture.TokenWithClaims(padded);
        var exact = new List<byte>(token32768);
        exact.AddRange(Enumerable.Repeat((byte)'A', 32768 - exact.Count));
        _ = Seal(fixture, client: [.. exact]);
        Assert.Equal(CargoHandoffError.InvalidToken, SealError(fixture, web: CargoWriterFixture.Token(["mobile", "web"], exp: 1000)));
    }

    [Fact]
    public void TestCargoPublicKeyEncodingAndValidation()
    {
        var publicKey = Enumerable.Range(0, 32).Select(i => (byte)(i * 8 + 3)).ToArray();
        var key = new CargoPublicKey(CargoPublicKeyRole.Signer, publicKey);
        Assert.Equal("cargo-pairing/1", key.Format);
        Assert.Equal(SwiftString.Hex(SHA256.HashData(publicKey)), key.Fingerprint);
        var encoded = Encoding.UTF8.GetString(key.Encoded());
        Assert.Equal($"{{\"fingerprint\":\"{key.Fingerprint}\",\"format\":\"cargo-pairing\\/1\",\"publicKey\":\"{Convert.ToBase64String(publicKey).Replace("/", "\\/", StringComparison.Ordinal)}\",\"role\":\"signer\"}}",
            encoded);
        Assert.Equal(key, new CargoPublicKey(key.Encoded(), CargoPublicKeyRole.Signer));
        Assert.Equal(string.Join(" ", Enumerable.Range(0, 8).Select(i => key.Fingerprint.Substring(i * 4, 4))), key.DisplayFingerprint);
        Assert.Equal(39, key.DisplayFingerprint.Length);

        CargoHandoffError Refused(string json, CargoPublicKeyRole role = CargoPublicKeyRole.Signer) =>
            Assert.Throws<CargoHandoffError>(() => new CargoPublicKey(Encoding.UTF8.GetBytes(json), role));
        string With(string key, JsonNode? value)
        {
            var node = Assert.IsType<JsonObject>(VaultJson.Parse(encoded));
            if (value is null) _ = node.Remove(key); else node[key] = value;
            return VaultJson.SerializeToString(node);
        }
        Assert.Equal(CargoHandoffError.InvalidPairing, Refused(encoded, CargoPublicKeyRole.Recipient));
        Assert.Equal(CargoHandoffError.InvalidPairing, Refused(With("format", "cargo-pairing/2")));
        Assert.Equal(CargoHandoffError.InvalidPairing, Refused(With("role", "owner")));
        Assert.Equal(CargoHandoffError.InvalidPairing, Refused(With("role", null)));
        Assert.Equal(CargoHandoffError.InvalidPairing, Refused(With("fingerprint", key.Fingerprint.ToUpperInvariant())));
        Assert.Equal(CargoHandoffError.InvalidPairing, Refused(With("fingerprint", 1)));
        Assert.Equal(CargoHandoffError.InvalidPairing, Refused(With("publicKey", Convert.ToBase64String(publicKey[..31]))));
        Assert.Equal(CargoHandoffError.InvalidPairing, Refused(With("publicKey", "not base64!")));
        Assert.Equal(CargoHandoffError.InvalidPairing, Refused(With("publicKey", Convert.ToBase64String(publicKey).Insert(4, " "))));
        Assert.Equal(CargoHandoffError.InvalidPairing, Refused("[]"));
        Assert.Equal(CargoHandoffError.InvalidPairing, Refused("{"));
        Assert.Equal(CargoHandoffError.InvalidPairing, Refused(""));
        Assert.Equal(CargoHandoffError.InvalidPairing, Refused(encoded[..^1]));
        // Unknown keys are ignored, as by JSONDecoder; the size limit counts bytes.
        var extra = With("comment", "x");
        Assert.Equal(key, new CargoPublicKey(Encoding.UTF8.GetBytes(extra), CargoPublicKeyRole.Signer));
        var padded = extra.Insert(extra.Length - 1, new string(' ', 8192 - Encoding.UTF8.GetByteCount(extra)));
        Assert.Equal(8192, Encoding.UTF8.GetByteCount(padded));
        Assert.Equal(key, new CargoPublicKey(Encoding.UTF8.GetBytes(padded), CargoPublicKeyRole.Signer));
        Assert.Equal(CargoHandoffError.InvalidPairing, Refused(padded.Insert(1, " ")));
        Assert.Equal(CargoHandoffError.InvalidPairing,
            Assert.Throws<CargoHandoffError>(() => new CargoPublicKey(CargoPublicKeyRole.Recipient, publicKey[..31])));
        Assert.Equal(CargoHandoffError.InvalidPairing,
            Assert.Throws<CargoHandoffError>(() => new CargoPublicKey(CargoPublicKeyRole.Recipient, new byte[33])));
        var recipient = new CargoPublicKey(CargoPublicKeyRole.Recipient, publicKey);
        Assert.EndsWith("\"role\":\"recipient\"}", Encoding.UTF8.GetString(recipient.Encoded()), StringComparison.Ordinal);
        Assert.NotEqual(key, recipient);
    }

    [Fact]
    public void TestCargoPublishedSignerIsThePairingsPublicKey()
    {
        var fixture = new CargoWriterFixture();
        using var temp = new TempDirectory();
        var handoff = new CargoHandoff(Path.Combine(temp.Path, "nested", "Cargo Handoff"));
        handoff.PublishSigner(fixture.Pairing);
        var published = new CargoPublicKey(File.ReadAllBytes(handoff.SigningPublicURL), CargoPublicKeyRole.Signer);
        Assert.Equal(CargoHandoff.SigningPublicKey(fixture.Pairing), published);
        Assert.Equal(CargoCryptoKit.SigningPublicKey(Enumerable.Repeat((byte)0x55, 32).ToArray()), published.PublicKey.ToArray());
        Assert.Equal(Path.Combine(handoff.Directory, "vault-signing.pub"), handoff.SigningPublicURL);
        Assert.True(PlatformFiles.IsRestrictedToCurrentUser(handoff.SigningPublicURL));
        Assert.True(PlatformFiles.IsRestrictedToCurrentUser(handoff.Directory));
        Assert.Equal(CargoHandoffError.InvalidPairing, Assert.Throws<CargoHandoffError>(() =>
            handoff.PublishSigner(fixture.Pairing with { SigningPrivateKey = new ValueBytes(new byte[16]) })));
    }

    [Fact]
    public void TestCargoDirectoryChecksAndRevokeEdgeCases()
    {
        var fixture = new CargoWriterFixture();
        var steamID = fixture.Account.SteamID!;
        using var temp = new TempDirectory();
        // Revoking from a folder that does not exist is a no-op and creates nothing.
        var missing = new CargoHandoff(Path.Combine(temp.Path, "missing"));
        missing.Revoke(steamID);
        Assert.False(Directory.Exists(missing.Directory));
        Assert.False(missing.Exists(steamID));
        // A file where the folder should be refuses every write.
        var blocked = new CargoHandoff(temp.File("blocked"));
        File.WriteAllBytes(blocked.Directory, [1]);
        Assert.Equal(CargoHandoffError.WriteFailed, Assert.Throws<CargoHandoffError>(() => blocked.PublishSigner(fixture.Pairing)));
        Assert.Equal(CargoHandoffError.WriteFailed, Assert.Throws<CargoHandoffError>(() => blocked.Write(fixture.Seal())));
        Assert.Equal(CargoHandoffError.WriteFailed, Assert.Throws<CargoHandoffError>(() => blocked.Revoke(steamID)));
        // A file on the way to the folder is lstat's ENOTDIR: writeFailed, never "missing".
        var underFile = new CargoHandoff(Path.Combine(blocked.Directory, "inner"));
        Assert.Equal(CargoHandoffError.WriteFailed, Assert.Throws<CargoHandoffError>(() => underFile.Revoke(steamID)));
        Assert.Equal(CargoHandoffError.WriteFailed, Assert.Throws<CargoHandoffError>(() => underFile.PublishSigner(fixture.Pairing)));
        Assert.False(underFile.Exists(steamID));
        // A folder with the grant's name is not a grant, and unlink cannot remove it.
        var handoff = new CargoHandoff(Path.Combine(temp.Path, "handoff"));
        _ = Directory.CreateDirectory(Path.Combine(handoff.Directory, CargoHandoff.FileName(steamID)));
        Assert.False(handoff.Exists(steamID));
        Assert.Equal(CargoHandoffError.WriteFailed, Assert.Throws<CargoHandoffError>(() => handoff.Revoke(steamID)));
        Assert.True(Directory.Exists(Path.Combine(handoff.Directory, CargoHandoff.FileName(steamID))));
        // A read-only grant is removed, as unlink removes it on the Mac.
        var other = new CargoHandoff(Path.Combine(temp.Path, "read-only"));
        var grant = fixture.Seal();
        other.Write(grant);
        var path = Path.Combine(other.Directory, grant.FileName);
        File.SetAttributes(path, FileAttributes.ReadOnly);
        other.Revoke(steamID);
        Assert.False(File.Exists(path));
        // Overwriting a grant replaces it.
        other.Write(grant);
        other.Write(fixture.Seal());
        Assert.True(other.Exists(steamID));
        Assert.Single(Directory.GetFileSystemEntries(other.Directory));
    }

    [Fact]
    public void TestCargoRevokeFailsWhileAnotherProgramHoldsTheGrant()
    {
        var fixture = new CargoWriterFixture();
        using var temp = new TempDirectory();
        var handoff = new CargoHandoff(Path.Combine(temp.Path, "held"));
        var grant = fixture.Seal();
        handoff.Write(grant);
        var path = Path.Combine(handoff.Directory, grant.FileName);
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.Equal(CargoHandoffError.WriteFailed, Assert.Throws<CargoHandoffError>(() => handoff.Revoke(fixture.Account.SteamID!)));
            Assert.True(handoff.Exists(fixture.Account.SteamID!));
        }
        // A reader that allows deletion does not block it.
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            handoff.Revoke(fixture.Account.SteamID!);
        Assert.False(handoff.Exists(fixture.Account.SteamID!));
    }

    [Fact]
    public void TestCargoLocationsFollowTheWindowsDataFolder()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        Assert.Equal(Path.Combine(local, "Cargo Handoff"), new CargoHandoff().Directory);
        Assert.Equal(Path.Combine(local, "Cargo Handoff"), new CargoHandoff(CargoDestination.Cargo).Directory);
        Assert.Equal(Path.Combine(local, "Cargo Test Handoff"), new CargoHandoff(CargoDestination.CargoTest).Directory);
        Assert.Equal(Path.Combine(local, "Cargo", "pairing", "cargo-recipient.pub"), CargoHandoff.CargoPublicURL);
        Assert.Equal(Path.Combine(local, "Cargo Test", "pairing", "cargo-recipient.pub"), CargoHandoff.CargoPublicURLFor(CargoDestination.CargoTest));
        Assert.Equal("985fd683729bdfa8da3634d67fd07f89043302cab21c45eca6940e5445c10561.grant", CargoHandoff.FileName("76561198000000000"));
    }

    [Fact]
    public void TestCargoErrorsHaveSwiftDescriptionsAndValueEquality()
    {
        Assert.Equal("Unlock Vault to manage Cargo access.", CargoHandoffError.Locked.Message);
        Assert.Equal("Create a signing key and pin Cargo’s key in Settings → Cargo first.", CargoHandoffError.PairingRequired.Message);
        Assert.Equal("The pairing key is invalid. Compare and pin the key again.", CargoHandoffError.InvalidPairing.Message);
        Assert.Equal("This account needs its login, password, SteamID and mobile Steam Guard details.", CargoHandoffError.InvalidAccount.Message);
        Assert.Equal("Steam did not return valid sessions for this account.", CargoHandoffError.InvalidToken.Message);
        Assert.Equal("The account or network settings changed. Grant access again.", CargoHandoffError.AccountChanged.Message);
        Assert.Equal("Couldn’t save the Cargo grant. Try again.", CargoHandoffError.WriteFailed.Message);
        Assert.Equal(CargoHandoffError.Locked, CargoHandoffError.Locked);
        Assert.NotEqual(CargoHandoffError.Locked, CargoHandoffError.WriteFailed);
    }

    [Fact]
    public void TestCargoSecretsNeverReachTheEnvelope()
    {
        var fixture = new CargoWriterFixture();
        var route = new ProxyEndpoint { Kind = ProxyEndpointKind.Http, Host = "proxy.example", Port = "8080", Username = "SYNTHETIC-USER", Password = "SYNTHETIC-PROXY-PASSWORD" };
        var grant = Seal(fixture, route: route);
        var bytes = grant.Bytes.ToArray();
        foreach (var secret in new[] { "SYNTHETIC-PROXY-PASSWORD", "SYNTHETIC-USER", "android:fixture", fixture.Account.GuardSecrets!.IdentitySecret, "Synthetic writer fixture", "76561198000000000" })
            Assert.Equal(-1, bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(secret)));
        Assert.Equal("<CargoPairing: redacted>", fixture.Pairing.ToString());
        Assert.DoesNotContain("SYNTHETIC", grant.Metadata.ToString(), StringComparison.Ordinal);
    }
}
