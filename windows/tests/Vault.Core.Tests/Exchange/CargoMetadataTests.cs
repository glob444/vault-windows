using System.Text.Json.Nodes;
using Vault.Core;
using static Vault.Core.Tests.ExchangeTestSupport;
using static Vault.Core.Tests.StorageTestSupport;

namespace Vault.Core.Tests;

// Port of Tests/VaultCoreTests/CargoMetadataTests.swift.
public sealed class CargoMetadataTests
{
    [Fact]
    public void TestLegacyDocumentDecodesWithoutCargoFields()
    {
        var account = new Account { DisplayName = "Fixture", Login = "fixture" };
        var legacy = new VaultDocument { Accounts = [account] };
        var data = VaultJson.Encode(legacy);
        var json = Assert.IsType<JsonObject>(VaultJson.Parse(data));
        Assert.False(json.ContainsKey("cargoPairing"));
        var decoded = VaultJson.Decode<VaultDocument>(data);
        Assert.Null(decoded.CargoPairing);
        Assert.Null(decoded.Accounts[0].CargoGrant);
        Assert.Equal(legacy, decoded);
    }

    [Fact]
    public void TestEncryptedRoundTripAndAccountExportsExcludePairingPrivateKey()
    {
        using var temp = new TempDirectory();
        var directory = temp.File("vault-cargo-metadata-" + Guid.NewGuid().UuidString());
        var store = new VaultStore(directory);
        using var key = SymmetricKey.Generate();
        var canary = "SYNTHETIC-CARGO-SIGNING-KEY-ONLY"u8.ToArray();
        var account = new Account
        {
            DisplayName = "Fixture", Login = "fixture", Notes = "Preserved fixture",
            CreatedAt = DateTimeOffset.FromUnixTimeSeconds(100), UpdatedAt = DateTimeOffset.FromUnixTimeSeconds(100),
            CargoGrant = new CargoGrant
            {
                GrantID = Guid.NewGuid(), GrantedAt = DateTimeOffset.FromUnixTimeSeconds(100), TokenExpiresAt = DateTimeOffset.FromUnixTimeSeconds(200),
            },
        };
        var document = new VaultDocument
        {
            Accounts = [account],
            CargoPairing = new CargoPairing
            {
                SigningPrivateKey = new ValueBytes(canary), CargoPublicKey = new ValueBytes(Enumerable.Repeat((byte)1, 32).ToArray()),
                CargoFingerprint = "public-fixture",
            },
        };
        store.Save(document, key);
        Assert.Equal(document, store.Load(key));
        var sealedBytes = Read(store.DocumentURL);
        Assert.False(Contains(sealedBytes, canary));
        Assert.False(Contains(sealedBytes, Utf8(Convert.ToBase64String(canary))));
        var exported = new Exporter(store, key).Bundle(document, document.Accounts, includeAttachments: false);
        var exportBytes = VaultJson.Encode(exported);
        Assert.False(Contains(exportBytes, "cargoPairing"u8));
        Assert.False(Contains(exportBytes, "cargoGrant"u8));
        Assert.False(Contains(exportBytes, Utf8(Convert.ToBase64String(canary))));
        var pairing = document.CargoPairing;
        Assert.NotNull(pairing);
        // String(describing:) and String(reflecting:).
        Assert.Equal("<CargoPairing: redacted>", pairing.ToString());
        Assert.Equal("<CargoPairing: redacted>", $"{pairing}");
        // Swift also checks that its Mirror shows no children. .NET has no Mirror; what prints a record's
        // members here is the generated ToString, which CargoPairing replaces (the two lines above).
    }

    [Fact]
    public void TestGrantRegrantAndRevocationLabelsPreserveAllOtherAccountFields()
    {
        var before = new Account { DisplayName = "Fixture", Login = "fixture", Password = "synthetic-password", Notes = "Preserved notes" };
        var granted = before with
        {
            CargoGrant = new CargoGrant { GrantID = Guid.NewGuid(), GrantedAt = DateTimeOffset.UtcNow, TokenExpiresAt = SwiftDate.DistantFuture },
        };
        Assert.Equal(["Granted to Cargo"], AccountDiff.ChangedFields(before, granted));
        Assert.Equal("Granted to Cargo", AccountDiff.Summary(before, granted));
        var regranted = granted with { CargoGrant = granted.CargoGrant with { GrantID = Guid.NewGuid() } };
        Assert.Equal("Granted to Cargo", AccountDiff.Summary(granted, regranted));
        var revoked = regranted with { CargoGrant = regranted.CargoGrant with { RevokedAt = DateTimeOffset.UtcNow } };
        Assert.Equal(["Revoked from Cargo"], AccountDiff.ChangedFields(regranted, revoked));
        Assert.Equal("Revoked from Cargo", AccountDiff.Summary(regranted, revoked));
        revoked = revoked with { CargoGrant = null };
        Assert.Equal(before, revoked);
        Assert.DoesNotContain(before.Password, AccountDiff.Summary(before, granted), StringComparison.Ordinal);
    }

    [Fact]
    public void TestExistingCargoMetadataDefaultsToNormalDestinationAndNewTargetsRoundTrip()
    {
        var account = new Account
        {
            DisplayName = "Synthetic", Login = "fixture",
            CargoGrant = new CargoGrant
            {
                GrantID = Guid.NewGuid(), GrantedAt = DateTimeOffset.UtcNow, TokenExpiresAt = SwiftDate.DistantFuture,
                Destination = CargoDestination.CargoTest,
            },
        };
        var document = new VaultDocument
        {
            Accounts = [account],
            CargoPairing = new CargoPairing
            {
                SigningPrivateKey = new ValueBytes(Enumerable.Repeat((byte)7, 32).ToArray()), Destination = CargoDestination.CargoTest,
            },
        };
        var encoded = VaultJson.Encode(document);
        Assert.Equal(document, VaultJson.Decode<VaultDocument>(encoded));
        var legacy = Assert.IsType<JsonObject>(VaultJson.Parse(encoded));
        // (A JsonObject is changed in place; Swift's dictionaries are copies that it writes back.)
        var pairing = Assert.IsType<JsonObject>(legacy["cargoPairing"]);
        _ = pairing.Remove("destination");
        var accounts = Assert.IsType<JsonArray>(legacy["accounts"]);
        var grant = Assert.IsType<JsonObject>(Assert.IsType<JsonObject>(accounts[0])["cargoGrant"]);
        _ = grant.Remove("destination");
        var decoded = VaultJson.Decode<VaultDocument>(VaultJson.Serialize(legacy));
        Assert.Equal(CargoDestination.Cargo, decoded.CargoPairing?.Destination);
        Assert.Equal(CargoDestination.Cargo, decoded.Accounts[0].CargoGrant?.Destination);
        Assert.Equal(new CargoHandoff(CargoDestination.Cargo).Directory, new CargoHandoff().Directory);
        Assert.Equal(CargoHandoff.CargoPublicURLFor(CargoDestination.Cargo), CargoHandoff.CargoPublicURL);
        Assert.EndsWith(@"\Cargo Test Handoff", new CargoHandoff(CargoDestination.CargoTest).Directory, StringComparison.Ordinal);
        Assert.EndsWith(@"\Cargo Test\pairing\cargo-recipient.pub", CargoHandoff.CargoPublicURLFor(CargoDestination.CargoTest), StringComparison.Ordinal);
    }
}
