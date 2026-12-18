using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Vault.Core.Tests;

// Port of Tests/VaultCoreTests/CargoHandoffTests.swift: the class CargoHandoffTests and its CargoWriterFixture.
// CryptoKit's verifier and HPKE recipient, which the Swift tests use to read a grant, are CargoCryptoKit here.
// File modes 0700/0600 are checked as "access list names the current user alone" (PlatformFiles.IsRestrictedToCurrentUser).

public class CargoHandoffTests
{
    [Fact]
    public void TestWriterRoundTripAndSharedVector()
    {
        var fixture = new CargoWriterFixture();
        var grant = fixture.Seal();
        var opened = fixture.Open(grant);
        Assert.Equal(fixture.Account.SteamID, CargoJson.Text(opened["steamID"]));
        Assert.Equal(grant.Metadata.GrantID.UuidString(), CargoJson.Text(opened["grantID"]));
        Assert.Equal(Encoding.UTF8.GetString(fixture.Client), CargoJson.Text(opened["refreshTokenClient"]));
        Assert.Equal(Encoding.UTF8.GetString(fixture.Web), CargoJson.Text(opened["refreshTokenWeb"]));
        foreach (var forbidden in new[] { "login", "password", "webSession", "notes", "fields", "attachments", "revocationCode" })
            Assert.False(opened.ContainsKey(forbidden), forbidden);
        var guardFields = Assert.IsType<JsonObject>(opened["guard"]);
        Assert.False(guardFields.ContainsKey("revocationCode"));
        var vector = new JsonObject
        {
            ["producer"] = "VaultCore.CargoHandoff", ["synthetic"] = true, ["now"] = 1000,
            ["recipientPrivateKey"] = Convert.ToBase64String(fixture.Recipient),
            ["signerPublicKey"] = CargoHandoff.SigningPublicKey(fixture.Pairing).PublicKey.ToBase64(),
            ["fileName"] = grant.FileName, ["envelope"] = VaultJson.Parse(grant.Bytes.AsSpan()),
            ["expectedSteamID"] = fixture.Account.SteamID!, ["expectedLabel"] = fixture.Account.DisplayName,
        };
        if (Environment.GetEnvironmentVariable("CARGO_VECTOR_OUTPUT") is { Length: > 0 } destination)
        {
            // `.write(to:options: .atomic)`: a sibling file, then a replacing move.
            var staged = destination + ".tmp";
            File.WriteAllBytes(staged, VaultJson.Serialize(vector, sortedKeys: true, prettyPrinted: true, keyOrder: JsonKeyOrder.LegacyFoundation));
            File.Move(staged, destination, overwrite: true);
        }
    }

    [Fact]
    public void TestSharedVectorSignatureAndDecryption()
    {
        var vector = Assert.IsType<JsonObject>(VaultJson.Parse(File.ReadAllBytes(Path.Combine(RepoPaths.CoreFixtures, "cargo-handoff-vectors.json"))));
        Assert.True(SteamJSONBridge.AsBool(vector["synthetic"]));
        Assert.Equal("VaultCore.CargoHandoff", CargoJson.Text(vector["producer"]));
        var envelope = Assert.IsType<JsonObject>(vector["envelope"]);
        var fileName = Assert.IsType<string>(CargoJson.Text(vector["fileName"]));
        var fields = new[] { "format", "kind", "grantID", "createdAt", "sender", "recipient" }.Select(key => Assert.IsType<string>(CargoJson.Text(envelope[key])));
        var header = string.Join("\n", fields.Append(fileName[..^6]));
        static byte[] Data(JsonObject node, string key) => Assert.IsType<byte[]>(SwiftBase64.Decode(Assert.IsType<string>(CargoJson.Text(node[key]))));
        byte[] encapsulated = Data(envelope, "encapsulatedKey"), ciphertext = Data(envelope, "ciphertext");
        var publicKey = Data(vector, "signerPublicKey");
        byte[] signed = [.. Encoding.UTF8.GetBytes(header + "\n"), .. encapsulated, .. ciphertext];
        Assert.True(CargoCryptoKit.IsValidSignature(publicKey, Data(envelope, "signature"), signed));
        var changed = signed.ToArray(); changed[^1] ^= 1;
        Assert.False(CargoCryptoKit.IsValidSignature(publicKey, Data(envelope, "signature"), changed));
        var recipientKey = Data(vector, "recipientPrivateKey");
        var plaintext = CargoCryptoKit.Open(recipientKey, Encoding.UTF8.GetBytes(header), encapsulated, ciphertext, Encoding.UTF8.GetBytes(header));
        var payload = Assert.IsType<JsonObject>(VaultJson.Parse(plaintext));
        Assert.Equal(CargoJson.Text(vector["expectedSteamID"]), CargoJson.Text(payload["steamID"]));
        Assert.Equal(CargoJson.Text(vector["expectedLabel"]), CargoJson.Text(payload["label"]));
    }

    [Fact]
    public void TestFilesContainOnlyEncryptedGrantAndPublicSignerAndRevokeKeepsOtherFiles()
    {
        var fixture = new CargoWriterFixture();
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Path, "vault-handoff-" + Guid.NewGuid().UuidString());
        var handoff = new CargoHandoff(root);
        handoff.PublishSigner(fixture.Pairing);
        var grant = fixture.Seal();
        handoff.Write(grant);
        Assert.True(handoff.Exists(fixture.Account.SteamID!));
        var bytes = File.ReadAllBytes(Path.Combine(root, grant.FileName));
        foreach (var secret in new[] { fixture.Client, fixture.Web, Encoding.UTF8.GetBytes(fixture.Account.Password), Encoding.UTF8.GetBytes(fixture.Account.GuardSecrets!.SharedSecret) })
            Assert.Equal(-1, bytes.AsSpan().IndexOf(secret));
        Assert.True(PlatformFiles.IsRestrictedToCurrentUser(root));
        Assert.True(PlatformFiles.IsRestrictedToCurrentUser(Path.Combine(root, grant.FileName)));
        var publicBefore = File.ReadAllBytes(handoff.SigningPublicURL);
        handoff.Revoke(fixture.Account.SteamID!);
        handoff.Revoke(fixture.Account.SteamID!);
        Assert.False(handoff.Exists(fixture.Account.SteamID!));
        Assert.Equal(publicBefore, File.ReadAllBytes(handoff.SigningPublicURL));
        Assert.Equal(["vault-signing.pub"], Directory.GetFileSystemEntries(root).Select(Path.GetFileName));
    }

    [Fact]
    public void TestInvalidTokensAndPinsCannotProduceGrant()
    {
        var fixture = new CargoWriterFixture();
        Assert.Equal(CargoHandoffError.InvalidToken, Assert.Throws<CargoHandoffError>(() =>
            CargoHandoff.Seal(fixture.Account, fixture.Web, fixture.Client, fixture.Pairing, route: null, Guid.NewGuid(), fixture.Now)));
        var malformedBody = Convert.ToBase64String(VaultJson.Serialize(new JsonObject
        {
            ["sub"] = fixture.Account.SteamID!, ["aud"] = new JsonArray("client", "web"), ["iat"] = true, ["exp"] = 2000,
        })).Replace("=", "", StringComparison.Ordinal);
        Assert.Equal(CargoHandoffError.InvalidToken, Assert.Throws<CargoHandoffError>(() =>
            CargoHandoff.Seal(fixture.Account, Encoding.UTF8.GetBytes($"e30.{malformedBody}.SYNTHETIC"), fixture.Web, fixture.Pairing, route: null, Guid.NewGuid(), fixture.Now)));
        var pairing = fixture.Pairing with { CargoFingerprint = "wrong" };
        Assert.Equal(CargoHandoffError.PairingRequired, Assert.Throws<CargoHandoffError>(() =>
            CargoHandoff.Seal(fixture.Account, fixture.Client, fixture.Web, pairing, route: null, Guid.NewGuid(), fixture.Now)));
        var other = fixture.Account with { SteamID = "76561198000000001" };
        Assert.Equal(CargoHandoffError.InvalidToken, Assert.Throws<CargoHandoffError>(() =>
            CargoHandoff.Seal(other, fixture.Client, fixture.Web, fixture.Pairing, route: null, Guid.NewGuid(), fixture.Now)));
        Assert.Equal(CargoHandoffError.InvalidToken, Assert.Throws<CargoHandoffError>(() =>
            CargoHandoff.Seal(fixture.Account, fixture.Client, fixture.Web, fixture.Pairing, route: null, Guid.NewGuid(), SwiftDate.FromUnixSeconds(2000))));
    }
}

/// <summary>Swift's <c>struct CargoWriterFixture</c>.</summary>
internal sealed class CargoWriterFixture
{
    public byte[] Recipient { get; } = Enumerable.Repeat((byte)0x33, 32).ToArray();
    public DateTimeOffset Now { get; } = SwiftDate.FromUnixSeconds(1000);
    public Account Account { get; }
    public CargoPairing Pairing { get; }
    public byte[] Client { get; }
    public byte[] Web { get; }

    public CargoWriterFixture()
    {
        Account = new Account
        {
            Id = SwiftUuid.Parse("AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE")!.Value, DisplayName = "Synthetic writer fixture", Login = "not-exported",
            Password = "SYNTHETIC-PASSWORD", SteamID = "76561198000000000",
            GuardSecrets = new GuardSecrets
            {
                SharedSecret = Convert.ToBase64String(Enumerable.Repeat((byte)1, 20).ToArray()),
                IdentitySecret = Convert.ToBase64String(Enumerable.Repeat((byte)2, 20).ToArray()), RevocationCode = "NOT-EXPORTED", DeviceID = "android:fixture",
            },
            Notes = "NOT-EXPORTED",
        };
        var recipientPublic = CargoCryptoKit.AgreementPublicKey(Recipient);
        Pairing = new CargoPairing
        {
            SigningPrivateKey = new ValueBytes(Enumerable.Repeat((byte)0x55, 32).ToArray()), CargoPublicKey = new ValueBytes(recipientPublic),
            CargoFingerprint = CargoPublicKey.FingerprintOf(recipientPublic),
        };
        Client = Token(["client", "web"]); Web = Token(["mobile", "web"]);
    }

    public static byte[] Token(string[] aud, string sub = "76561198000000000", JsonNode? iat = null, JsonNode? exp = null)
    {
        var claims = new JsonObject { ["sub"] = sub, ["aud"] = new JsonArray([.. aud.Select(item => (JsonNode)item)]), ["iat"] = iat ?? 900, ["exp"] = exp ?? 2000 };
        return TokenWithClaims(claims);
    }

    public static byte[] TokenWithClaims(JsonObject claims)
    {
        var body = Convert.ToBase64String(VaultJson.Serialize(claims, sortedKeys: true))
            .Replace("+", "-", StringComparison.Ordinal).Replace("/", "_", StringComparison.Ordinal).Replace("=", "", StringComparison.Ordinal);
        return Encoding.UTF8.GetBytes($"e30.{body}.SYNTHETIC");
    }

    public static byte[] TokenWithJson(string json)
    {
        var body = Convert.ToBase64String(Encoding.UTF8.GetBytes(json))
            .Replace("+", "-", StringComparison.Ordinal).Replace("/", "_", StringComparison.Ordinal).Replace("=", "", StringComparison.Ordinal);
        return Encoding.UTF8.GetBytes($"e30.{body}.SYNTHETIC");
    }

    public SealedCargoGrant Seal() =>
        CargoHandoff.Seal(Account, Client, Web, Pairing, route: null, SwiftUuid.Parse("11111111-2222-3333-4444-555555555555")!.Value, Now);

    /// <summary>Verifies the signature, then opens the box: the payload object.</summary>
    public JsonObject Open(SealedCargoGrant grant) => Assert.IsType<JsonObject>(VaultJson.Parse(OpenBytes(grant, Pairing, Recipient)));

    /// <summary>The payload bytes exactly as they were sealed.</summary>
    public static byte[] OpenBytes(SealedCargoGrant grant, CargoPairing pairing, byte[] recipient)
    {
        var envelope = Assert.IsType<JsonObject>(VaultJson.Parse(grant.Bytes.AsSpan()));
        var fields = new[] { "format", "kind", "grantID", "createdAt", "sender", "recipient" }.Select(key => Assert.IsType<string>(CargoJson.Text(envelope[key])));
        var header = string.Join("\n", fields.Append(grant.FileName[..^6]));
        byte[] Bytes(string field) => Assert.IsType<byte[]>(SwiftBase64.Decode(Assert.IsType<string>(CargoJson.Text(envelope[field]))));
        byte[] encapsulated = Bytes("encapsulatedKey"), ciphertext = Bytes("ciphertext");
        var signer = CargoCryptoKit.SigningPublicKey(pairing.SigningPrivateKey.AsSpan());
        Assert.True(CargoCryptoKit.IsValidSignature(signer, Bytes("signature"), [.. Encoding.UTF8.GetBytes(header + "\n"), .. encapsulated, .. ciphertext]));
        return CargoCryptoKit.Open(recipient, Encoding.UTF8.GetBytes(header), encapsulated, ciphertext, Encoding.UTF8.GetBytes(header));
    }
}

internal static class CargoJson
{
    /// <summary><c>value as? String</c>.</summary>
    public static string? Text(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == System.Text.Json.JsonValueKind.String ? value.GetValue<string>() : null;
}
