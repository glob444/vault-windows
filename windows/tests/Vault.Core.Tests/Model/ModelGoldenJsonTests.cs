using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vault.Core.Tests;

/// <summary>
/// Golden JSON for every Codable model type. Each literal is written by hand from the Swift source, as Swift's
/// JSONEncoder writes it with the options of the call site: VaultStore (vault and history documents, and every
/// type inside them) uses <c>.iso8601</c> dates and <c>.sortedKeys</c>; VaultPreferences uses a plain
/// <c>JSONEncoder()</c>; maFiles are read with a plain <c>JSONDecoder()</c>. Each golden must decode to the expected
/// value and that value must encode back to the same text, byte for byte. Swift escapes "/" as "\/".
/// </summary>
public sealed class ModelGoldenJsonTests
{
    private const JsonDateStrategy Store = JsonDateStrategy.Iso8601;

    private static Guid Id(string text) => SwiftUuid.Parse(text)!.Value;
    private static DateTimeOffset At(string iso) => SwiftDate.ParseIso8601(iso)!.Value;

    private const string AccountID = "11111111-2222-4333-8444-555555555555";
    private const string GroupID = "0A1B2C3D-4E5F-4A6B-8C7D-8E9FA0B1C2D3";
    private const string FieldID = "AAAAAAAA-BBBB-4CCC-8DDD-EEEEEEEEEEEE";
    private const string AttachmentID = "12345678-90AB-4CDE-8F01-234567890ABC";
    private const string GrantID = "FEDCBA98-7654-4321-8FED-CBA987654321";
    private const string EntryID = "99999999-8888-4777-8666-555555555555";

    /// <summary>Decodes <paramref name="json"/> to <paramref name="expected"/> and encodes it back to the same bytes.</summary>
    private static void AssertGolden<T>(string json, T expected, JsonDateStrategy dates = Store, bool sortedKeys = true)
    {
        Assert.Equal(expected, VaultJson.Decode<T>(json, dates));
        Assert.Equal(json, VaultJson.EncodeToString(expected, dates, sortedKeys: sortedKeys));
    }

    /// <summary>
    /// Removing a key listed in <paramref name="required"/> (or setting it to null) must fail to decode; removing any
    /// other key of the golden (or setting it to null) must still decode, as Swift's <c>decodeIfPresent</c> does.
    /// </summary>
    private static void AssertKeys<T>(string json, JsonDateStrategy dates, params string[] required)
    {
        var original = VaultJson.ParseObject(json)!;
        var keys = original.Select(pair => pair.Key).ToList();
        foreach (var key in required) Assert.Contains(key, keys);
        foreach (var key in keys)
        {
            var removed = (JsonObject)original.DeepClone();
            Assert.True(removed.Remove(key));
            var nulled = (JsonObject)original.DeepClone();
            nulled[key] = null;
            foreach (var variant in new[] { removed, nulled })
            {
                var text = VaultJson.SerializeToString(variant);
                if (required.Contains(key)) Assert.Throws<JsonException>(() => VaultJson.Decode<T>(text, dates));
                else _ = VaultJson.Decode<T>(text, dates);
            }
        }
    }

    // MARK: Account and its parts

    private const string FullAccountJson =
        """{"agentVisible":true,"archived":true,"attachments":[{"addedAt":"2026-01-02T03:04:05Z","byteCount":1234,"filename":"shot.png","id":"12345678-90AB-4CDE-8F01-234567890ABC","label":"Screenshot"}],"cargoGrant":{"destination":"cargoTest","grantID":"FEDCBA98-7654-4321-8FED-CBA987654321","grantedAt":"2026-01-02T03:04:05Z","revokedAt":"2026-01-03T00:00:00Z","tokenExpiresAt":"2026-02-01T00:00:00Z"},"createdAt":"2025-12-31T23:59:59Z","displayName":"Harbor 01","favorite":true,"fields":[{"id":"AAAAAAAA-BBBB-4CCC-8DDD-EEEEEEEEEEEE","kind":"secret","label":"Wallet code","value":"AAAAA-BBBBB"}],"groupID":"0A1B2C3D-4E5F-4A6B-8C7D-8E9FA0B1C2D3","guardAddedAt":"2026-01-04T05:06:07Z","guardSecrets":{"deviceID":"android:x","identitySecret":"yMfGxcTDwsHAv769vLu6ubi3trU=","maFileJSON":"{\"account_name\":\"harbor\"}","revocationCode":"R12345","sharedSecret":"AAECAwQFBgcICQoLDA0ODxAREhM="},"id":"11111111-2222-4333-8444-555555555555","login":"harbor","notes":"Line 1\nLine 2 \/ \"quoted\"","password":"p@ss","steamDetailsLastSavedAt":"2026-01-05T00:00:00Z","steamDetailsOptions":{"enabled":true,"selected":["apiKey"],"updateExisting":true},"steamDetailsSummary":"Saved Trade URL","steamGuardSetup":{"country":"US","deviceID":"android:setup","emailHint":"h***@example.test","phoneNumber":"+15550000000","secrets":{"identitySecret":"b","sharedSecret":"a"},"serverTimeOffset":-5,"stage":"phoneSMS","startedAt":"2026-01-06T00:00:00Z"},"steamID":"76561198000000001","steamRegistration":{"country":"US","email":"e@example.test","finishedAt":"2026-01-07T00:00:00Z","login":"harbor","parentalEmail":"","password":"pw","savedAt":"2026-01-06T12:00:00Z","submitted":true,"verified":true},"updatedAt":"2026-01-08T00:00:00Z","webSession":{"accessToken":"at","accessTokenSetAt":"2026-01-09T00:00:00Z","refreshToken":"rt","sessionID":"0123456789abcdef01234567","signedInAt":"2026-01-09T00:00:01Z","steamID":"76561198000000001"}}""";

    private static Account FullAccount => new()
    {
        Id = Id(AccountID), DisplayName = "Harbor 01", Login = "harbor", Password = "p@ss", SteamID = "76561198000000001",
        GuardSecrets = new GuardSecrets
        {
            SharedSecret = "AAECAwQFBgcICQoLDA0ODxAREhM=", IdentitySecret = "yMfGxcTDwsHAv769vLu6ubi3trU=",
            RevocationCode = "R12345", DeviceID = "android:x", MaFileJSON = "{\"account_name\":\"harbor\"}",
        },
        GroupID = Id(GroupID), Archived = true, AgentVisible = true,
        Fields = [new Field { Id = Id(FieldID), Label = "Wallet code", Value = "AAAAA-BBBBB", Kind = FieldKind.Secret }],
        Notes = "Line 1\nLine 2 / \"quoted\"",
        Attachments = [new Attachment { Id = Id(AttachmentID), Filename = "shot.png", Label = "Screenshot", ByteCount = 1234, AddedAt = At("2026-01-02T03:04:05Z") }],
        WebSession = new WebSession
        {
            SteamID = "76561198000000001", AccessToken = "at", RefreshToken = "rt", SessionID = "0123456789abcdef01234567",
            AccessTokenSetAt = At("2026-01-09T00:00:00Z"), SignedInAt = At("2026-01-09T00:00:01Z"),
        },
        SteamDetailsOptions = new SteamDetailsOptions { Enabled = true, Selected = [SteamDetail.ApiKey], UpdateExisting = true },
        SteamDetailsLastSavedAt = At("2026-01-05T00:00:00Z"),
        SteamDetailsSummary = "Saved Trade URL",
        SteamRegistration = new SteamRegistration
        {
            Login = "harbor", Password = "pw", Email = "e@example.test", Country = "US", ParentalEmail = "", Submitted = true,
            SavedAt = At("2026-01-06T12:00:00Z"), FinishedAt = At("2026-01-07T00:00:00Z"), Verified = true,
        },
        SteamGuardSetup = new SteamGuardSetupRecord
        {
            Stage = SteamGuardSetupRecordStage.PhoneSMS, DeviceID = "android:setup", Secrets = new GuardSecrets { SharedSecret = "a", IdentitySecret = "b" },
            ServerTimeOffset = -5, EmailHint = "h***@example.test", PhoneNumber = "+15550000000", Country = "US", StartedAt = At("2026-01-06T00:00:00Z"),
        },
        CargoGrant = new CargoGrant
        {
            GrantID = Id(GrantID), GrantedAt = At("2026-01-02T03:04:05Z"), TokenExpiresAt = At("2026-02-01T00:00:00Z"),
            RevokedAt = At("2026-01-03T00:00:00Z"), Destination = CargoDestination.CargoTest,
        },
        GuardAddedAt = At("2026-01-04T05:06:07Z"),
        Favorite = true,
        CreatedAt = At("2025-12-31T23:59:59Z"), UpdatedAt = At("2026-01-08T00:00:00Z"),
    };

    /// <summary>Every optional key absent: also the shape of accounts saved before those keys existed.</summary>
    private const string MinimalAccountJson =
        """{"agentVisible":false,"archived":false,"attachments":[],"createdAt":"2025-12-31T23:59:59Z","displayName":"Main","fields":[],"id":"11111111-2222-4333-8444-555555555555","login":"main","notes":"","password":"","updatedAt":"2026-01-08T00:00:00Z"}""";

    private static Account MinimalAccount => new()
    {
        Id = Id(AccountID), DisplayName = "Main", Login = "main", CreatedAt = At("2025-12-31T23:59:59Z"), UpdatedAt = At("2026-01-08T00:00:00Z"),
    };

    [Fact]
    public void AccountWithEveryFieldMatchesSwift() => AssertGolden(FullAccountJson, FullAccount);

    [Fact]
    public void AccountWithoutOptionalFieldsMatchesSwift()
    {
        AssertGolden(MinimalAccountJson, MinimalAccount);
        var decoded = VaultJson.Decode<Account>(MinimalAccountJson, Store);
        Assert.Null(decoded.Favorite);
        Assert.False(decoded.IsFavorite);
        Assert.Null(decoded.GuardAddedAt);
        Assert.Null(decoded.CargoGrant);
    }

    [Fact]
    public void AccountRequiresExactlyTheKeysSwiftRequires()
    {
        string[] required = ["agentVisible", "archived", "attachments", "createdAt", "displayName", "fields", "id", "login", "notes", "password", "updatedAt"];
        AssertKeys<Account>(FullAccountJson, Store, required);
        AssertKeys<Account>(MinimalAccountJson, Store, required);
    }

    [Fact]
    public void AccountRejectsWrongTypesAndBadValues()
    {
        foreach (var (key, value) in new (string, JsonNode)[]
                 {
                     ("archived", "yes"), ("id", "not-a-uuid"), ("createdAt", 789012345), ("createdAt", "2026-01-02T03:04:05.123Z"),
                     ("favorite", 1), ("fields", "none"), ("groupID", "11111111-2222-4333-8444-55555555555"),
                 })
        {
            var json = VaultJson.ParseObject(MinimalAccountJson)!;
            json[key] = value;
            Assert.Throws<JsonException>(() => VaultJson.Decode<Account>(VaultJson.SerializeToString(json), Store));
        }
        // Unknown keys are ignored, as Swift's synthesized decoder does.
        var extra = VaultJson.ParseObject(MinimalAccountJson)!;
        extra["fromTheFuture"] = new JsonObject { ["x"] = 1 };
        Assert.Equal(MinimalAccount, VaultJson.Decode<Account>(VaultJson.SerializeToString(extra), Store));
        // A lower-case UUID is accepted and written back upper-case, as Swift's UUID does.
        var lower = MinimalAccountJson.Replace(AccountID, AccountID.ToLowerInvariant(), StringComparison.Ordinal);
        Assert.Equal(MinimalAccountJson, VaultJson.EncodeToString(VaultJson.Decode<Account>(lower, Store), Store, sortedKeys: true));
    }

    [Fact]
    public void GroupMatchesSwift()
    {
        const string full = """{"colorHex":"#1F3A5F","grantsEngineAccess":true,"id":"0A1B2C3D-4E5F-4A6B-8C7D-8E9FA0B1C2D3","logoSVG":"<svg viewBox=\"0 0 1 1\"\/>","name":"Runners"}""";
        AssertGolden(full, new Group { Id = Id(GroupID), Name = "Runners", ColorHex = "#1F3A5F", GrantsEngineAccess = true, LogoSVG = "<svg viewBox=\"0 0 1 1\"/>" });
        const string older = """{"colorHex":"#5E5CE6","grantsEngineAccess":false,"id":"0A1B2C3D-4E5F-4A6B-8C7D-8E9FA0B1C2D3","name":"Main"}""";
        AssertGolden(older, new Group { Id = Id(GroupID), Name = "Main", ColorHex = "#5E5CE6" });
        AssertKeys<Group>(full, Store, "colorHex", "grantsEngineAccess", "id", "name");
    }

    [Fact]
    public void DefaultGroupsAreSwiftsAndSharedByEveryNewDocument()
    {
        Assert.Equal(["Runners", "Main", "Holding"], Group.Defaults.Select(group => group.Name));
        Assert.Equal(["#1F3A5F", "#5E5CE6", "#34C759"], Group.Defaults.Select(group => group.ColorHex));
        Assert.Equal([true, false, false], Group.Defaults.Select(group => group.GrantsEngineAccess));
        Assert.All(Group.Defaults, group => Assert.Null(group.LogoSVG));
        Assert.Equal(new VaultDocument().Groups, new VaultDocument().Groups);
        Assert.Equal(1, new VaultDocument().Version);
        Assert.True(new VaultDocument().Accounts.IsEmpty);
    }

    [Fact]
    public void FieldMatchesSwift()
    {
        const string json = """{"id":"AAAAAAAA-BBBB-4CCC-8DDD-EEEEEEEEEEEE","kind":"text","label":"Email","value":"a@b.test"}""";
        AssertGolden(json, new Field { Id = Id(FieldID), Label = "Email", Value = "a@b.test" });
        AssertKeys<Field>(json, Store, "id", "kind", "label", "value");
        Assert.Throws<JsonException>(() => VaultJson.Decode<Field>(json.Replace("\"text\"", "\"Text\"", StringComparison.Ordinal), Store));
        Assert.Equal(["Phone number", "Email", "Recovery email", "CD key", "Wallet code", "Trade URL", "Steam API key", "Profile URL", "Proxy", "Birthday", "Custom"], Field.PresetLabels);
        foreach (var label in Field.PresetLabels)
        {
            Assert.Equal(label is "CD key" or "Wallet code" or "Steam API key" or "Proxy" ? FieldKind.Secret : FieldKind.Text, Field.PresetKind(label));
        }
        Assert.Equal(FieldKind.Text, Field.PresetKind("cd key"));
    }

    [Fact]
    public void AttachmentMatchesSwift()
    {
        const string json = """{"addedAt":"2026-01-02T03:04:05Z","byteCount":5000000000,"filename":"big.bin","id":"12345678-90AB-4CDE-8F01-234567890ABC","label":"Backup"}""";
        AssertGolden(json, new Attachment { Id = Id(AttachmentID), Filename = "big.bin", Label = "Backup", ByteCount = 5_000_000_000, AddedAt = At("2026-01-02T03:04:05Z") });
        AssertKeys<Attachment>(json, Store, "addedAt", "byteCount", "filename", "id", "label");
        Assert.Throws<JsonException>(() => VaultJson.Decode<Attachment>(json.Replace("5000000000", "12.5", StringComparison.Ordinal), Store));
    }

    [Fact]
    public void AttachmentWithSwiftsDefaultDateEncodingMatchesSwift()
    {
        // `JSONEncoder()` without a date strategy writes seconds since 2001-01-01 as a number.
        const string json = """{"addedAt":789012345.5,"byteCount":5,"filename":"a.txt","id":"12345678-90AB-4CDE-8F01-234567890ABC","label":"A"}""";
        var expected = new Attachment
        {
            Id = Id(AttachmentID), Filename = "a.txt", Label = "A", ByteCount = 5, AddedAt = SwiftDate.ReferenceDate.AddTicks(7_890_123_455_000_000),
        };
        AssertGolden(json, expected, JsonDateStrategy.DeferredToDate);
    }

    [Fact]
    public void GuardSecretsMatchesSwift()
    {
        const string full = """{"deviceID":"android:x","identitySecret":"yMfGxcTDwsHAv769vLu6ubi3trU=","maFileJSON":"{\"account_name\":\"harbor\",\"url\":\"https:\/\/x\"}","revocationCode":"R12345","sharedSecret":"AAECAwQFBgcICQoLDA0ODxAREhM="}""";
        var expected = new GuardSecrets
        {
            SharedSecret = "AAECAwQFBgcICQoLDA0ODxAREhM=", IdentitySecret = "yMfGxcTDwsHAv769vLu6ubi3trU=", RevocationCode = "R12345",
            DeviceID = "android:x", MaFileJSON = """{"account_name":"harbor","url":"https://x"}""",
        };
        AssertGolden(full, expected);
        AssertGolden("""{"identitySecret":"b","sharedSecret":"a"}""", new GuardSecrets { SharedSecret = "a", IdentitySecret = "b" });
        AssertKeys<GuardSecrets>(full, Store, "identitySecret", "sharedSecret");
        Assert.Equal(Enumerable.Range(0, 20).Select(i => (byte)i), expected.SharedSecretData!);
        Assert.Equal(20, expected.IdentitySecretData!.Length);
        Assert.Null(new GuardSecrets { SharedSecret = "AAEC AwQF", IdentitySecret = "" }.SharedSecretData);
        Assert.DoesNotContain("AAEC", expected.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void CargoGrantMatchesSwiftAndOlderGrantsDefaultToCargo()
    {
        const string full = """{"destination":"cargoTest","grantID":"FEDCBA98-7654-4321-8FED-CBA987654321","grantedAt":"2026-01-02T03:04:05Z","revokedAt":"2026-01-03T00:00:00Z","tokenExpiresAt":"2026-02-01T00:00:00Z"}""";
        AssertGolden(full, new CargoGrant
        {
            GrantID = Id(GrantID), GrantedAt = At("2026-01-02T03:04:05Z"), TokenExpiresAt = At("2026-02-01T00:00:00Z"),
            RevokedAt = At("2026-01-03T00:00:00Z"), Destination = CargoDestination.CargoTest,
        });
        const string minimal = """{"destination":"cargo","grantID":"FEDCBA98-7654-4321-8FED-CBA987654321","grantedAt":"2026-01-02T03:04:05Z","tokenExpiresAt":"2026-02-01T00:00:00Z"}""";
        var cargo = new CargoGrant { GrantID = Id(GrantID), GrantedAt = At("2026-01-02T03:04:05Z"), TokenExpiresAt = At("2026-02-01T00:00:00Z") };
        AssertGolden(minimal, cargo);
        // Grants saved before destinations existed: no key, or a null, decode as `.cargo`.
        Assert.Equal(cargo, VaultJson.Decode<CargoGrant>("""{"grantID":"FEDCBA98-7654-4321-8FED-CBA987654321","grantedAt":"2026-01-02T03:04:05Z","tokenExpiresAt":"2026-02-01T00:00:00Z"}""", Store));
        Assert.Equal(cargo, VaultJson.Decode<CargoGrant>(minimal.Replace("\"cargo\"", "null", StringComparison.Ordinal), Store));
        // `decodeIfPresent` still fails on a value it cannot read.
        Assert.Throws<JsonException>(() => VaultJson.Decode<CargoGrant>(minimal.Replace("\"cargo\"", "\"elsewhere\"", StringComparison.Ordinal), Store));
        Assert.Throws<JsonException>(() => VaultJson.Decode<CargoGrant>(full.Replace("\"2026-01-03T00:00:00Z\"", "5", StringComparison.Ordinal), Store));
        Assert.Throws<JsonException>(() => VaultJson.Decode<CargoGrant>("[]", Store));
        AssertKeys<CargoGrant>(full, Store, "grantID", "grantedAt", "tokenExpiresAt");
        Assert.Equal("Cargo", CargoDestination.Cargo.DisplayName());
        Assert.Equal("Cargo Test", CargoDestination.CargoTest.DisplayName());
    }

    [Fact]
    public void CargoPairingMatchesSwiftAndNeverPrintsItsKey()
    {
        const string full = """{"cargoFingerprint":"fp","cargoPublicKey":"AQEB","destination":"cargoTest","signingPrivateKey":"BwcH"}""";
        var pairing = new CargoPairing
        {
            SigningPrivateKey = new ValueBytes([7, 7, 7]), CargoPublicKey = new ValueBytes([1, 1, 1]), CargoFingerprint = "fp", Destination = CargoDestination.CargoTest,
        };
        AssertGolden(full, pairing);
        const string minimal = """{"destination":"cargo","signingPrivateKey":"BwcH"}""";
        var bare = new CargoPairing { SigningPrivateKey = new ValueBytes([7, 7, 7]) };
        AssertGolden(minimal, bare);
        Assert.Equal(bare, VaultJson.Decode<CargoPairing>("""{"signingPrivateKey":"BwcH"}""", Store));
        Assert.Equal(bare, VaultJson.Decode<CargoPairing>("""{"destination":null,"signingPrivateKey":"BwcH"}""", Store));
        Assert.Throws<JsonException>(() => VaultJson.Decode<CargoPairing>("""{"signingPrivateKey":"BwcH "}""", Store));
        Assert.Throws<JsonException>(() => VaultJson.Decode<CargoPairing>("""{"cargoFingerprint":5,"signingPrivateKey":"BwcH"}""", Store));
        AssertKeys<CargoPairing>(full, Store, "signingPrivateKey");
        Assert.Equal("<CargoPairing: redacted>", pairing.ToString());
        Assert.Equal("<CargoPairing: redacted>", $"{pairing}");
    }

    [Fact]
    public void SteamDetailsOptionsMatchesSwift()
    {
        const string defaults = """{"enabled":false,"selected":["tradeURL","apiKey","profileURL","walletCode","gameKey","backpackAPIKey","backpackAccessToken"],"updateExisting":false}""";
        AssertGolden(defaults, new SteamDetailsOptions());
        AssertKeys<SteamDetailsOptions>(defaults, Store, "enabled", "selected", "updateExisting");
        // A set: order and repeats do not matter.
        Assert.Equal(new SteamDetailsOptions { Selected = [SteamDetail.GameKey, SteamDetail.ApiKey] },
            VaultJson.Decode<SteamDetailsOptions>("""{"enabled":false,"selected":["apiKey","gameKey","apiKey"],"updateExisting":false}""", Store));
        Assert.Throws<JsonException>(() => VaultJson.Decode<SteamDetailsOptions>("""{"enabled":false,"selected":["password"],"updateExisting":false}""", Store));
    }

    [Fact]
    public void SteamRegistrationMatchesSwift()
    {
        const string full = """{"country":"US","email":"e@example.test","finishedAt":"2026-01-07T00:00:00Z","login":"harbor","parentalEmail":"p@example.test","password":"pw","savedAt":"2026-01-06T12:00:00Z","submitted":true,"verified":true}""";
        AssertGolden(full, new SteamRegistration
        {
            Login = "harbor", Password = "pw", Email = "e@example.test", Country = "US", ParentalEmail = "p@example.test", Submitted = true,
            SavedAt = At("2026-01-06T12:00:00Z"), FinishedAt = At("2026-01-07T00:00:00Z"), Verified = true,
        });
        const string draft = """{"country":"","email":"","login":"","parentalEmail":"","password":"","submitted":false,"verified":false}""";
        AssertGolden(draft, new SteamRegistration());
        Assert.True(new SteamRegistration().Pending);
        AssertKeys<SteamRegistration>(full, Store, "country", "email", "login", "parentalEmail", "password", "submitted", "verified");
    }

    [Fact]
    public void SteamRegistrationInputDecodesEveryKeyOptionally()
    {
        Assert.Equal(new SteamRegistrationInput(), VaultJson.Decode<SteamRegistrationInput>("{}"));
        Assert.Equal(new SteamRegistrationInput { Login = "x", Submitted = true, Country = "US" },
            VaultJson.Decode<SteamRegistrationInput>("""{"login":"x","submitted":true,"country":"US","html":"<b>"}"""));
        Assert.Equal(new SteamRegistrationInput(), VaultJson.Decode<SteamRegistrationInput>("""{"login":null,"password":null}"""));
        Assert.Throws<JsonException>(() => VaultJson.Decode<SteamRegistrationInput>("""{"submitted":"yes"}"""));
        Assert.Throws<JsonException>(() => VaultJson.Decode<SteamRegistrationInput>("""{"password":12}"""));
    }

    [Fact]
    public void SteamGuardSetupRecordMatchesSwift()
    {
        const string full = """{"country":"US","deviceID":"android:setup","emailHint":"h***@example.test","phoneNumber":"+15550000000","secrets":{"identitySecret":"b","sharedSecret":"a"},"serverTimeOffset":-5,"stage":"phoneSMS","startedAt":"2026-01-06T00:00:00Z"}""";
        AssertGolden(full, FullAccount.SteamGuardSetup);
        const string minimal = """{"deviceID":"android:setup","serverTimeOffset":0,"stage":"requesting","startedAt":"2026-01-06T00:00:00Z"}""";
        AssertGolden(minimal, new SteamGuardSetupRecord { DeviceID = "android:setup", StartedAt = At("2026-01-06T00:00:00Z") });
        AssertKeys<SteamGuardSetupRecord>(full, Store, "deviceID", "serverTimeOffset", "stage", "startedAt");
        Assert.Equal(["requesting", "phone", "phoneEmail", "phoneSMS", "activation"], SwiftEnum.AllCases<SteamGuardSetupRecordStage>().Select(stage => stage.RawValue()));
        // `deviceID` defaults to "android:" and a lower-case UUID.
        var fresh = new SteamGuardSetupRecord();
        Assert.StartsWith("android:", fresh.DeviceID, StringComparison.Ordinal);
        Assert.Equal(fresh.DeviceID["android:".Length..].ToLowerInvariant(), fresh.DeviceID["android:".Length..]);
        Assert.NotNull(SwiftUuid.Parse(fresh.DeviceID["android:".Length..]));
        Assert.NotEqual(fresh.DeviceID, new SteamGuardSetupRecord().DeviceID);
        Assert.Equal(SteamGuardSetupRecordStage.Requesting, fresh.Stage);
        Assert.Equal(0, fresh.ServerTimeOffset);
    }

    // MARK: Documents

    private static string FullDocumentJson =>
        """{"accounts":[""" + FullAccountJson + """],"cargoPairing":{"cargoFingerprint":"fp","cargoPublicKey":"AQEB","destination":"cargo","signingPrivateKey":"BwcH"},"groups":[{"colorHex":"#5E5CE6","grantsEngineAccess":true,"id":"0A1B2C3D-4E5F-4A6B-8C7D-8E9FA0B1C2D3","logoSVG":"<svg\/>","name":"Main"}],"proxySettings":{"accountPorts":{"assigned":{"11111111-2222-4333-8444-555555555555":10000},"first":10000,"last":20000},"accounts":{"11111111-2222-4333-8444-555555555555":{"endpoint":{"host":"proxy.test","kind":"socks5","password":"pw","port":"1080","username":"user"},"mode":"custom"}},"enabled":true,"endpoint":{"host":"global.test","kind":"http","password":"","port":"8080","username":""}},"version":1}""";

    private static VaultDocument FullDocument => new()
    {
        Groups = [new Group { Id = Id(GroupID), Name = "Main", ColorHex = "#5E5CE6", GrantsEngineAccess = true, LogoSVG = "<svg/>" }],
        Accounts = [FullAccount],
        ProxySettings = new ProxySettings
        {
            Enabled = true,
            Endpoint = new ProxyEndpoint { Kind = ProxyEndpointKind.Http, Host = "global.test", Port = "8080" },
            Accounts = new Dictionary<string, AccountProxyRule>
            {
                [AccountID] = new AccountProxyRule
                {
                    Mode = AccountProxyRuleMode.Custom,
                    Endpoint = new ProxyEndpoint { Kind = ProxyEndpointKind.Socks5, Host = "proxy.test", Port = "1080", Username = "user", Password = "pw" },
                },
            }.ToValueDictionary(),
            AccountPorts = new AccountPorts { Assigned = new Dictionary<string, int> { [AccountID] = 10000 }.ToValueDictionary() },
        },
        CargoPairing = new CargoPairing { SigningPrivateKey = new ValueBytes([7, 7, 7]), CargoPublicKey = new ValueBytes([1, 1, 1]), CargoFingerprint = "fp" },
    };

    [Fact]
    public void VaultDocumentWithEveryFieldMatchesSwift() => AssertGolden(FullDocumentJson, FullDocument);

    [Fact]
    public void VaultDocumentWithoutOptionalFieldsMatchesSwift()
    {
        // Vaults saved before proxy settings and Cargo pairing existed.
        const string older = """{"accounts":[],"groups":[],"version":1}""";
        AssertGolden(older, new VaultDocument { Groups = [] });
        AssertKeys<VaultDocument>(FullDocumentJson, Store, "accounts", "groups", "version");
        // `version` has a default in Swift but no hand-written decoder, so the key is required.
        Assert.Throws<JsonException>(() => VaultJson.Decode<VaultDocument>("""{"accounts":[],"groups":[]}""", Store));
    }

    [Fact]
    public void HistoryDocumentMatchesSwift()
    {
        var json = """{"entries":[{"accountID":"11111111-2222-4333-8444-555555555555","at":"2026-01-10T00:00:00Z","before":""" + MinimalAccountJson +
                   ""","changedFields":["Password","Notes"],"id":"99999999-8888-4777-8666-555555555555","kind":"changed","summary":"Changed password"},""" +
                   """{"accountID":"11111111-2222-4333-8444-555555555555","at":"2026-01-11T00:00:00Z","changedFields":[],"id":"99999999-8888-4777-8666-555555555556","kind":"imported","summary":"Imported"}],"version":1}""";
        var expected = new HistoryDocument
        {
            Entries =
            [
                new HistoryEntry
                {
                    Id = Id(EntryID), AccountID = Id(AccountID), Kind = HistoryKind.Changed, At = At("2026-01-10T00:00:00Z"),
                    Summary = "Changed password", Before = MinimalAccount, ChangedFields = ["Password", "Notes"],
                },
                new HistoryEntry
                {
                    Id = Id("99999999-8888-4777-8666-555555555556"), AccountID = Id(AccountID), Kind = HistoryKind.Imported,
                    At = At("2026-01-11T00:00:00Z"), Summary = "Imported",
                },
            ],
        };
        AssertGolden(json, expected);
        AssertGolden("""{"entries":[],"version":1}""", new HistoryDocument());
        AssertKeys<HistoryDocument>(json, Store, "entries", "version");
        var entry = VaultJson.ParseObject(json)!["entries"]![0]!.ToJsonString();
        AssertKeys<HistoryEntry>(VaultJson.SerializeToString(VaultJson.Parse(entry)), Store, "accountID", "at", "changedFields", "id", "kind", "summary");
        Assert.Equal(["changed", "deleted", "restored", "created", "imported"], SwiftEnum.AllCases<HistoryKind>().Select(kind => kind.RawValue()));
    }

    // MARK: Outside the vault document

    [Fact]
    public void MaFileMatchesSwift()
    {
        // Read with a plain JSONDecoder; Swift's encode(to:) writes its keys in this order.
        const string full = """{"account_name":"alpha","shared_secret":"AAECAwQFBgcICQoLDA0ODxAREhM=","identity_secret":"yMfGxcTDwsHAv769vLu6ubi3trU=","steamid":"76561198000000001","revocation_code":"R1","device_id":"android:x"}""";
        var expected = new MaFile
        {
            AccountName = "alpha", SharedSecret = "AAECAwQFBgcICQoLDA0ODxAREhM=", IdentitySecret = "yMfGxcTDwsHAv769vLu6ubi3trU=",
            SteamID = "76561198000000001", RevocationCode = "R1", DeviceID = "android:x",
        };
        AssertGolden(full, expected, JsonDateStrategy.DeferredToDate, sortedKeys: false);
        const string minimal = """{"account_name":"alpha","shared_secret":"a","identity_secret":"b"}""";
        AssertGolden(minimal, new MaFile { AccountName = "alpha", SharedSecret = "a", IdentitySecret = "b" }, JsonDateStrategy.DeferredToDate, sortedKeys: false);
        // Sorted, as an export would write it.
        Assert.Equal("""{"account_name":"alpha","device_id":"android:x","identity_secret":"yMfGxcTDwsHAv769vLu6ubi3trU=","revocation_code":"R1","shared_secret":"AAECAwQFBgcICQoLDA0ODxAREhM=","steamid":"76561198000000001"}""",
            VaultJson.EncodeToString(expected, sortedKeys: true));
        AssertKeys<MaFile>(full, JsonDateStrategy.DeferredToDate, "account_name", "shared_secret", "identity_secret");
    }

    [Fact]
    public void MaFileOlderShapesAndMalformedFields()
    {
        static MaFile Parse(string json) => MaFile.Parse(System.Text.Encoding.UTF8.GetBytes(json));
        const string head = "{\"account_name\":\"a\",\"shared_secret\":\"s\",\"identity_secret\":\"i\"";
        // SDA versions disagree on how the SteamID is written.
        Assert.Equal("76561198000000001", Parse(head + ""","steamid":76561198000000001}""").SteamID);
        Assert.Equal("-5", Parse(head + ""","steamid":-5}""").SteamID);
        Assert.Equal("18446744073709551615", Parse(head + ""","steamid":18446744073709551615}""").SteamID);
        Assert.Equal("", Parse(head + ""","steamid":""}""").SteamID);
        Assert.Equal("76561198000000001", Parse(head + ""","Session":{"SteamID":"76561198000000001","AccessToken":"x"}}""").SteamID);
        // A top-level SteamID that cannot be read falls back to the session's.
        Assert.Equal("7", Parse(head + ""","steamid":true,"Session":{"SteamID":7}}""").SteamID);
        Assert.Equal("7", Parse(head + ""","steamid":null,"Session":{"SteamID":7}}""").SteamID);
        Assert.Equal("7", Parse(head + ""","steamid":1.5,"Session":{"SteamID":7}}""").SteamID);
        Assert.Equal("7", Parse(head + ""","steamid":18446744073709551616,"Session":{"SteamID":7}}""").SteamID);
        Assert.Equal("1", Parse(head + ""","steamid":"1","Session":{"SteamID":7}}""").SteamID);
        Assert.Null(Parse(head + ""","Session":"76561198000000001"}""").SteamID);
        Assert.Null(Parse(head + ""","Session":{"SteamID":[1]}}""").SteamID);
        Assert.Null(Parse(head + ""","Session":null}""").SteamID);
        // The other optional fields are `decodeIfPresent`: a null is nil, a wrong type fails.
        Assert.Null(Parse(head + ""","revocation_code":null,"device_id":null}""").RevocationCode);
        Assert.Throws<JsonException>(() => Parse(head + ""","revocation_code":12345}"""));
        Assert.Throws<JsonException>(() => Parse(head + ""","device_id":{}}"""));
        Assert.Throws<JsonException>(() => Parse("""{"account_name":5,"shared_secret":"s","identity_secret":"i"}"""));
        Assert.Throws<JsonException>(() => Parse("[]"));
        Assert.Throws<JsonException>(() => Parse("not json"));
        // Session data Vault does not model is not written back; the raw maFile keeps it (GuardSecrets.maFileJSON).
        Assert.Equal("""{"account_name":"a","shared_secret":"s","identity_secret":"i","steamid":"7"}""",
            VaultJson.EncodeToString(Parse(head + ""","Session":{"SteamID":7,"RefreshToken":"r"}}""")));
        Assert.DoesNotContain("s\"", Parse(head + ",\"x\":1}").ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void AccountFromMaFileKeepsTheRawJSON()
    {
        const string raw = """{"account_name":"alpha","shared_secret":"AAECAwQFBgcICQoLDA0ODxAREhM=","identity_secret":"b","revocation_code":"R1","device_id":"android:x","Session":{"SteamID":76561198000000001}}""";
        var maFile = MaFile.Parse(System.Text.Encoding.UTF8.GetBytes(raw));
        var groupID = Id(GroupID);
        var account = new Account(maFile, raw, groupID);
        Assert.Equal("alpha", account.DisplayName);
        Assert.Equal("alpha", account.Login);
        Assert.Equal("", account.Password);
        Assert.Equal("76561198000000001", account.SteamID);
        Assert.Equal(new GuardSecrets { SharedSecret = maFile.SharedSecret, IdentitySecret = "b", RevocationCode = "R1", DeviceID = "android:x", MaFileJSON = raw }, account.GuardSecrets);
        Assert.Equal(groupID, account.GroupID);
        Assert.True(account.HasGuard);
        Assert.Null(new Account(maFile, null).GroupID);
        Assert.False((account with { GuardSecrets = account.GuardSecrets! with { SharedSecret = "not base64" } }).HasGuard);
        Assert.False(account.Archived);
        Assert.True(account.Fields.IsEmpty);
    }

    [Fact]
    public void VaultPreferencesMatchesSwift()
    {
        // A plain JSONEncoder: no sorting, keys in the order of Swift's CodingKeys.
        const string changed = """{"autoLockSeconds":300,"lockOnSleep":true,"clearClipboardSeconds":30,"clearClipboardOnLock":true,"appearance":"dark","keepInDock":true,"hideListCodes":true,"copyCodeOnClick":false,"deletedRetentionDays":90,"accountSort":"newest","collapsedSections":["ungrouped"]}""";
        AssertGolden(changed, new VaultPreferences
        {
            AutoLockSeconds = 300, LockOnSleep = true, ClearClipboardSeconds = 30, ClearClipboardOnLock = true, Appearance = VaultPreferencesAppearance.Dark,
            KeepInDock = true, HideListCodes = true, CopyCodeOnClick = false, DeletedRetentionDays = 90, AccountSort = VaultPreferencesAccountSort.Newest,
            CollapsedSections = ["ungrouped"],
        }, JsonDateStrategy.DeferredToDate, sortedKeys: false);
        const string defaults = """{"autoLockSeconds":0,"lockOnSleep":false,"clearClipboardSeconds":0,"clearClipboardOnLock":false,"appearance":"system","keepInDock":false,"hideListCodes":false,"copyCodeOnClick":true,"deletedRetentionDays":0,"accountSort":"name","collapsedSections":[]}""";
        AssertGolden(defaults, new VaultPreferences(), JsonDateStrategy.DeferredToDate, sortedKeys: false);
        // Every key may be missing.
        AssertKeys<VaultPreferences>(changed, JsonDateStrategy.DeferredToDate);
        Assert.Equal(new VaultPreferences(), VaultJson.Decode<VaultPreferences>("{}"));
    }

    [Fact]
    public void VaultPreferencesToleratesWhatSwiftToleratesAndNothingElse()
    {
        static VaultPreferences Decode(string json) => VaultJson.Decode<VaultPreferences>(json);
        // `?? default` and option lists.
        Assert.Equal(new VaultPreferences(), Decode("""{"autoLockSeconds":null,"copyCodeOnClick":null,"appearance":null,"collapsedSections":null}"""));
        Assert.Equal(0, Decode("""{"autoLockSeconds":10000000000}""").AutoLockSeconds);
        Assert.Equal(3600, Decode("""{"autoLockSeconds":3600}""").AutoLockSeconds);
        Assert.Equal(120, Decode("""{"clearClipboardSeconds":120}""").ClearClipboardSeconds);
        Assert.Equal(365, Decode("""{"deletedRetentionDays":365}""").DeletedRetentionDays);
        // `try?`: a wrong type falls back to the default.
        Assert.Equal(VaultPreferencesAppearance.System, Decode("""{"appearance":5}""").Appearance);
        Assert.Equal(VaultPreferencesAccountSort.Name, Decode("""{"accountSort":{"by":"name"}}""").AccountSort);
        Assert.True(Decode("""{"collapsedSections":"ungrouped"}""").CollapsedSections.IsEmpty);
        Assert.True(Decode("""{"collapsedSections":["a",1]}""").CollapsedSections.IsEmpty);
        Assert.Equal(VaultPreferencesAccountSort.Custom, Decode("""{"accountSort":"custom"}""").AccountSort);
        // `try decodeIfPresent`: a wrong type fails the whole decode.
        foreach (var json in new[] { """{"lockOnSleep":"yes"}""", """{"autoLockSeconds":"300"}""", """{"autoLockSeconds":1.5}""", """{"copyCodeOnClick":0}""",
                     """{"deletedRetentionDays":true}""", """{"autoLockSeconds":99999999999999999999}""", "[]", "\"x\"" })
        {
            Assert.Throws<JsonException>(() => Decode(json));
        }
    }

    [Fact]
    public void VaultPreferencesLoadAndSaveUseTheVaultPreferencesKey()
    {
        var defaults = new UserDefaults();
        Assert.Equal(new VaultPreferences(), VaultPreferences.Load(defaults));
        var changed = new VaultPreferences { AutoLockSeconds = 60, AccountSort = VaultPreferencesAccountSort.Oldest, CollapsedSections = ["ungrouped"] };
        changed.Save(defaults);
        Assert.Equal(changed, VaultPreferences.Load(defaults));
        Assert.Equal(VaultJson.Encode(changed), defaults.Data("VaultPreferences"));
        // Unreadable data reads as the defaults instead of failing.
        defaults.Set(System.Text.Encoding.UTF8.GetBytes("""{"lockOnSleep":"yes"}"""), "VaultPreferences");
        Assert.Equal(new VaultPreferences(), VaultPreferences.Load(defaults));
        defaults.Set("not data", "VaultPreferences");
        Assert.Equal(new VaultPreferences(), VaultPreferences.Load(defaults));
        Assert.Equal([0, 90, 365], VaultPreferences.DeletedRetentionOptions);
        Assert.Equal([0, 60, 300, 900, 1800, 3600], VaultPreferences.AutoLockOptions);
        Assert.Equal([0, 15, 30, 60, 120], VaultPreferences.ClipboardOptions);
        Assert.Equal(["Name", "Newest added", "Oldest added", "Custom order"], SwiftEnum.AllCases<VaultPreferencesAccountSort>().Select(sort => sort.Label()));
    }
}
