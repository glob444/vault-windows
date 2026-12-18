using System.Text.Json.Nodes;
using Vault.Core;
using static Vault.Core.Tests.ExchangeTestSupport;
using static Vault.Core.Tests.StorageTestSupport;

namespace Vault.Core.Tests;

// Port of Tests/VaultCoreTests/ExporterTests.swift.
public sealed class ExporterTests : IDisposable
{
    private readonly TempDirectory temp = new();
    private readonly string dir;
    private readonly VaultStore store;
    private readonly SymmetricKey key = SymmetricKey.Generate();
    private VaultDocument doc;
    private readonly Guid attachmentID = Guid.NewGuid();
    private readonly ValueList<Field> steamFields =
    [
        new Field { Label = "Trade URL", Value = "https://steamcommunity.com/tradeoffer/new/?partner=39734273&token=fixture1" },
        new Field { Label = "Steam API key", Value = "0123456789ABCDEF0123456789ABCDEF", Kind = FieldKind.Secret },
        new Field { Label = "Profile URL", Value = "https://steamcommunity.com/profiles/76561198000000001" },
    ];

    // setUpWithError
    public ExporterTests()
    {
        dir = temp.File("vault-export-" + Guid.NewGuid().UuidString());
        _ = Directory.CreateDirectory(dir);
        store = new VaultStore(Path.Combine(dir, "store"));
        doc = new VaultDocument();
        var a = new Account
        {
            DisplayName = "Harbor 01", Login = "harbor_runner_01", Password = "pw-sample", SteamID = "76561198000000001",
            GuardSecrets = new GuardSecrets
            {
                SharedSecret = "AAECAwQFBgcICQoLDA0ODxAREhM=", IdentitySecret = "yMfGxcTDwsHAv769vLu6ubi3trU=", RevocationCode = "R12345",
            },
            GroupID = doc.Groups[0].Id,
            Fields = [new Field { Label = "Phone number", Value = "+31 6 1234 4410" }, .. steamFields],
            Notes = "hello",
        };
        store.SaveAttachment("PNGDATA"u8, attachmentID, key);
        a = a with { Attachments = [new Attachment { Id = attachmentID, Filename = "proof.png", Label = "Phone screenshot", ByteCount = 7 }] };
        var b = new Account { DisplayName = "Main", Login = "quiet/main", Password = "", GroupID = doc.Groups[1].Id };
        doc = doc with { Accounts = [a, b] };
    }

    // tearDownWithError
    public void Dispose()
    {
        key.Dispose();
        temp.Dispose();
    }

    private static ExportFormat Quick(params QuickExportField[] fields) => new ExportFormat.QuickInfo(fields.ToValueSet());

    [Fact]
    public void TestQuickExportIncludesOnlyChosenFieldsAndDoesNotReadAttachments()
    {
        var account = doc.Accounts[0] with
        {
            Attachments = [new Attachment { Filename = "missing.txt", Label = "Missing blob", ByteCount = 1 }],
        };
        var exporter = new Exporter(store, key);
        var output = exporter.Export(doc, [account], dir, Quick(QuickExportField.SharedSecret), includeAttachments: true);
        var files = Names(output);
        Assert.Equal(["harbor_runner_01.txt"], files);
        var text = Text(Path.Combine(output, files[0]));
        Assert.Equal("Shared secret: AAECAwQFBgcICQoLDA0ODxAREhM=\n", text);
        Assert.DoesNotContain(account.Password, text, StringComparison.Ordinal);
        Assert.DoesNotContain(account.GuardSecrets!.IdentitySecret, text, StringComparison.Ordinal);
        Assert.DoesNotContain(steamFields[1].Value, text, StringComparison.Ordinal);
        // posixPermissions == 0o600. On Windows: the access list names the current user alone, wherever
        // a list can do that without making the export unreadable elsewhere (see Exporter.RestrictsAccess).
        // The temporary folder of a test is on such a disk on every PC this suite runs on.
        Assert.True(Exporter.RestrictsAccess(dir));
        Assert.True(IsPrivate(Path.Combine(output, files[0])));
    }

    [Fact]
    public void TestQuickMaFilesPreserveOriginalAndReportMissing()
    {
        var raw = "{\"account_name\":\"fixture\",\"extra\":\"preserved\"}";
        var first = doc.Accounts[0];
        doc = doc with { Accounts = doc.Accounts.SetItem(0, first with { GuardSecrets = first.GuardSecrets! with { MaFileJSON = raw } }) };
        var output = new Exporter(store, key).Export(doc, doc.Accounts, dir, Quick(QuickExportField.MaFile), includeAttachments: false);
        Assert.Equal(raw, Text(Path.Combine(output, "harbor_runner_01.maFile")));
        Assert.Equal(["Missing maFiles.txt", "harbor_runner_01.maFile"], Names(output));
        Assert.Contains("quiet/main", Text(Path.Combine(output, "Missing maFiles.txt")), StringComparison.Ordinal);
    }

    [Fact]
    public void TestQuickMissingValuesAndDuplicateNames()
    {
        var account = doc.Accounts[1] with { Login = "../duplicate" };
        var exporter = new Exporter(store, key);
        var output = exporter.Export(doc, [account, account], dir, Quick(QuickExportField.Password, QuickExportField.SteamID),
            includeAttachments: false);
        var files = Directory.EnumerateFileSystemEntries(output).ToList();
        Assert.Equal(2, files.Count);
        foreach (var file in files)
        {
            Assert.Equal(PlatformFiles.ResolveFinalPath(output), PlatformFiles.ResolveFinalPath(Path.GetDirectoryName(file)!));
            Assert.Equal("Password: Not saved\nSteamID64: Not saved\n", Text(file));
        }
        Assert.Equal(ExportError.NoFieldsSelected,
            Assert.Throws<ExportError>(() => exporter.Export(doc, [account], dir, Quick(), includeAttachments: false)));
    }

    [Fact]
    public void TestQuickCopySingleValuesAreReadyToPaste()
    {
        var account = doc.Accounts[0];
        Assert.Equal("pw-sample", Exporter.QuickInfoClipboard([account], [QuickExportField.Password]));
        Assert.Equal(account.GuardSecrets?.SharedSecret, Exporter.QuickInfoClipboard([account], [QuickExportField.SharedSecret]));
        var ma = Exporter.QuickInfoClipboard([account], [QuickExportField.MaFile]);
        Assert.Equal(account.Login, MaFile.Parse(Utf8(ma)).AccountName);
        Assert.Equal(ExportError.NothingToCopy,
            Assert.Throws<ExportError>(() => Exporter.QuickInfoClipboard([doc.Accounts[1]], [QuickExportField.Password])));
    }

    [Fact]
    public void TestQuickCopyLabelsMultipleFieldsAndAccountsWithoutExtraSecrets()
    {
        var text = Exporter.QuickInfoClipboard(doc.Accounts, [QuickExportField.Login, QuickExportField.SteamID]);
        Assert.Equal(
            "Account: harbor_runner_01\nLogin: harbor_runner_01\nSteamID64: 76561198000000001\n\nAccount: quiet/main\nLogin: quiet/main\nSteamID64: Not saved",
            text);
        Assert.DoesNotContain("pw-sample", text, StringComparison.Ordinal);
        Assert.DoesNotContain(doc.Accounts[0].GuardSecrets!.SharedSecret, text, StringComparison.Ordinal);
        Assert.Equal(ExportError.NoFieldsSelected, Assert.Throws<ExportError>(() => Exporter.QuickInfoClipboard(doc.Accounts, [])));
    }

    [Fact]
    public void TestQuickSteamDetailsExportAndCopySavedValuesOnly()
    {
        ValueSet<QuickExportField> fields = [QuickExportField.TradeURL, QuickExportField.ApiKey, QuickExportField.ProfileURL];
        var expected = string.Join("\n", steamFields.Select(field => $"{field.Label}: {field.Value}"));
        var account = doc.Accounts[0];
        Assert.Equal(expected, Exporter.QuickInfoClipboard([account], fields));
        foreach (var (field, saved) in new[] { QuickExportField.TradeURL, QuickExportField.ApiKey, QuickExportField.ProfileURL }.Zip(steamFields))
        {
            Assert.Equal(saved.Value, Exporter.QuickInfoClipboard([account], [field]));
        }
        var output = new Exporter(store, key).Export(doc, [account], dir, new ExportFormat.QuickInfo(fields), includeAttachments: true);
        Assert.Equal(["harbor_runner_01.txt"], Names(output));
        Assert.Equal(expected + "\n", Text(Path.Combine(output, "harbor_runner_01.txt")));
        Assert.Equal("Trade URL: Not saved\nSteam API key: Not saved\nProfile URL: Not saved\n",
            Exporter.QuickInfoText(doc.Accounts[1], fields));
        Assert.Equal(ExportError.NothingToCopy,
            Assert.Throws<ExportError>(() => Exporter.QuickInfoClipboard([doc.Accounts[1]], fields)));
        var imported = AccountImporter.ParseText(
            Exporter.QuickInfoText(account, fields.Union([QuickExportField.Login])), "account.txt").FirstOrDefault();
        Assert.NotNull(imported);
        var restored = new Account { DisplayName = "Imported", Login = imported.Login, Fields = imported.Fields };
        foreach (var field in fields)
        {
            Assert.Equal(field.Value(account), field.Value(restored));
        }
    }

    [Fact]
    public void TestQuickBackpackCredentialsExportWithLoginAndGuardDetails()
    {
        string apiKey = new('a', 24), token = new('b', 24);
        var account = doc.Accounts[0];
        account = account with
        {
            Fields = account.Fields.AddRange(
            [
                new Field { Label = "backpack.tf API key", Value = apiKey, Kind = FieldKind.Secret },
                new Field { Label = "bptf token", Value = token, Kind = FieldKind.Secret },
            ]),
        };
        Assert.Equal(apiKey, Exporter.QuickInfoClipboard([account], [QuickExportField.BackpackAPIKey]));
        Assert.Equal(token, Exporter.QuickInfoClipboard([account], [QuickExportField.BackpackAccessToken]));
        ValueSet<QuickExportField> fields =
        [
            QuickExportField.Login, QuickExportField.Password, QuickExportField.SteamID, QuickExportField.TradeURL,
            QuickExportField.ApiKey, QuickExportField.ProfileURL, QuickExportField.SharedSecret, QuickExportField.IdentitySecret,
            QuickExportField.BackpackAPIKey, QuickExportField.BackpackAccessToken,
        ];
        // Swift's multi-line literal, whose last line is empty: every line ends with "\n".
        var expected = string.Concat(new[]
        {
            "Login: harbor_runner_01",
            "Password: pw-sample",
            "SteamID64: 76561198000000001",
            $"Trade URL: {steamFields[0].Value}",
            $"Steam API key: {steamFields[1].Value}",
            $"Profile URL: {steamFields[2].Value}",
            $"backpack.tf API key: {apiKey}",
            $"backpack.tf access token: {token}",
            "Shared secret: AAECAwQFBgcICQoLDA0ODxAREhM=",
            "Identity secret: yMfGxcTDwsHAv769vLu6ubi3trU=",
        }.Select(line => line + "\n"));
        Assert.Equal(expected, Exporter.QuickInfoText(account, fields));
        Assert.Equal("backpack.tf API key: Not saved\nbackpack.tf access token: Not saved\n",
            Exporter.QuickInfoText(doc.Accounts[1], [QuickExportField.BackpackAPIKey, QuickExportField.BackpackAccessToken]));
    }

    [Fact]
    public void TestQuickSteamDetailsRecognizeAliasesAndSkipBlankValues()
    {
        var account = doc.Accounts[0] with
        {
            Fields =
            [
                new Field { Label = "Trade URL", Value = " \n" },
                new Field { Label = "Trade link", Value = steamFields[0].Value },
                new Field { Label = "Steam API key", Value = "" },
                new Field { Label = "Web API Key", Value = steamFields[1].Value, Kind = FieldKind.Secret },
                new Field { Label = "Profile URL", Value = "\t" },
                new Field { Label = "Steam profile", Value = steamFields[2].Value },
                new Field { Label = "Other API key", Value = "unrelated-secret", Kind = FieldKind.Secret },
            ],
        };
        Assert.Equal(steamFields[0].Value, QuickExportField.TradeURL.Value(account));
        Assert.Equal(steamFields[1].Value, QuickExportField.ApiKey.Value(account));
        Assert.Equal(steamFields[2].Value, QuickExportField.ProfileURL.Value(account));
        account = account with
        {
            Fields = account.Fields.RemoveAll(field => field.Value.TrimmingWhitespaceAndNewlines().Length != 0 && field.Label != "Other API key"),
        };
        foreach (var field in new[] { QuickExportField.TradeURL, QuickExportField.ApiKey, QuickExportField.ProfileURL })
        {
            Assert.Null(field.Value(account));
        }
    }

    [Fact]
    public void TestQuickWalletExportPreservesEveryCodeAndItsRedemptionLabel()
    {
        var account = doc.Accounts[0] with
        {
            Fields =
            [
                new Field { Label = "Wallet code redeemed 2026-09-06", Value = "AAAAA-BBBBB-CCCCC", Kind = FieldKind.Secret },
                new Field { Label = "Wallet code redeemed 2026-09-06", Value = "DDDDD-EEEEE-FFFFF", Kind = FieldKind.Secret },
            ],
        };
        Assert.Equal("AAAAA-BBBBB-CCCCC\nDDDDD-EEEEE-FFFFF", Exporter.QuickInfoClipboard([account], [QuickExportField.WalletCodes]));
        var text = Exporter.QuickInfoText(account, [QuickExportField.Login, QuickExportField.WalletCodes]);
        var restored = AccountImporter.ParseText(text, "wallet.txt").FirstOrDefault();
        Assert.NotNull(restored);
        Assert.Equal(account.Fields.Select(field => field.Label), restored.Fields.Select(field => field.Label));
        Assert.Equal(account.Fields.Select(field => field.Value), restored.Fields.Select(field => field.Value));
        Assert.All(restored.Fields, field => Assert.Equal(FieldKind.Secret, field.Kind));
        var existing = account with { Fields = account.Fields.RemoveAt(account.Fields.Count - 1) };
        Assert.True(AccountMerge.Fill(ref existing, restored));
        Assert.Equal(account.Fields.Select(field => field.Value), existing.Fields.Select(field => field.Value));
        Assert.False(AccountMerge.Fill(ref existing, restored));
    }

    [Fact]
    public void TestQuickGameKeyExportRoundTripsMultipleActivations()
    {
        var account = doc.Accounts[0] with
        {
            Fields =
            [
                new Field { Label = "Game key activated 2026-09-06", Value = "AAAAA-BBBBB-CCCCC", Kind = FieldKind.Secret },
                new Field { Label = "Game key activated 2026-09-06", Value = "DDDDD-EEEEE-FFFFF", Kind = FieldKind.Secret },
            ],
        };
        Assert.Equal("AAAAA-BBBBB-CCCCC\nDDDDD-EEEEE-FFFFF", Exporter.QuickInfoClipboard([account], [QuickExportField.GameKeys]));
        var text = Exporter.QuickInfoText(account, [QuickExportField.Login, QuickExportField.GameKeys]);
        var restored = AccountImporter.ParseText(text, "game-keys.txt").FirstOrDefault();
        Assert.NotNull(restored);
        Assert.Equal(account.Fields.Select(field => field.Label), restored.Fields.Select(field => field.Label));
        Assert.Equal(account.Fields.Select(field => field.Value), restored.Fields.Select(field => field.Value));
        Assert.All(restored.Fields, field => Assert.Equal(FieldKind.Secret, field.Kind));
        var existing = account with { Fields = account.Fields.RemoveAt(account.Fields.Count - 1) };
        Assert.True(AccountMerge.Fill(ref existing, restored));
        Assert.Equal(account.Fields.Select(field => field.Value), existing.Fields.Select(field => field.Value));
        Assert.False(AccountMerge.Fill(ref existing, restored));
    }

    [Fact]
    public void TestReadableFolder()
    {
        var exporter = new Exporter(store, key);
        var now = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
        var output = exporter.Export(doc, doc.Accounts, dir, new ExportFormat.ReadableFolder(), includeAttachments: true, now);
        Assert.Equal($"Vault Export {Exporter.DateStamp(now)}", Path.GetFileName(output));
        var harbor = Path.Combine(output, "harbor_runner_01");
        var json = Assert.IsType<JsonObject>(VaultJson.Parse(Read(Path.Combine(harbor, "account.json"))));
        Assert.Equal("pw-sample", (string?)json["password"]);
        Assert.Equal("Runners", (string?)json["group"]);
        var savedFields = VaultJson.Decode<ExportedAccount>(Read(Path.Combine(harbor, "account.json"))).Fields;
        Assert.Equal(doc.Accounts[0].Fields, savedFields);
        Assert.False(json.ContainsKey("maFileJSON"));
        var ma = MaFile.Parse(Read(Path.Combine(harbor, "harbor_runner_01.maFile")));
        Assert.Equal("AAECAwQFBgcICQoLDA0ODxAREhM=", ma.SharedSecret);
        Assert.Equal("76561198000000001", ma.SteamID);
        Assert.Equal("R12345", ma.RevocationCode);
        Assert.Equal("PNGDATA"u8.ToArray(), Read(Path.Combine(harbor, "attachments", "proof.png")));
        // slash in login is neutralised, no maFile without guard
        var main = Path.Combine(output, "quiet_main");
        Assert.True(File.Exists(Path.Combine(main, "account.json")));
        Assert.False(File.Exists(Path.Combine(main, "quiet_main.maFile")));
        // second export the same day gets a new name
        var again = exporter.Export(doc, doc.Accounts, dir, new ExportFormat.ReadableFolder(), includeAttachments: false, now);
        Assert.Equal($"Vault Export {Exporter.DateStamp(now)} 2", Path.GetFileName(again));
    }

    [Fact]
    public void TestEncryptedArchiveRoundTrip()
    {
        var exporter = new Exporter(store, key);
        var output = exporter.Export(doc, doc.Accounts, dir, new ExportFormat.EncryptedArchive("correct horse"), includeAttachments: true);
        Assert.Equal(".vaultexport", Path.GetExtension(output));
        var raw = Read(output);
        foreach (var needle in new[] { "harbor_runner_01", "pw-sample", "AAECAwQFBgcI", "PNGDATA" }.Concat(steamFields.Select(field => field.Value)))
        {
            Assert.False(Contains(raw, Utf8(needle)), $"plaintext {needle} in archive");
        }
        var bundle = Exporter.OpenArchive(raw, "correct horse");
        Assert.Equal(2, bundle.Accounts.Count);
        Assert.Equal(Convert.ToBase64String("PNGDATA"u8), bundle.Accounts[0].Attachments.First?.Base64);
        Assert.NotNull(bundle.Accounts[0].MaFileJSON);
        Assert.Equal(doc.Accounts[0].Fields, bundle.Accounts[0].Fields);
        Assert.Equal(ExportError.WrongPassphrase, Assert.Throws<ExportError>(() => Exporter.OpenArchive(raw, "wrong")));
        Assert.Equal(ExportError.BadArchive, Assert.Throws<ExportError>(() => Exporter.OpenArchive("nope"u8, "x")));
        Assert.Equal(ExportError.EmptyPassphrase, Assert.Throws<ExportError>(() =>
            exporter.Export(doc, doc.Accounts, dir, new ExportFormat.EncryptedArchive(""), includeAttachments: false)));
    }

    [Fact]
    public void TestKeyDerivationIsDeterministic()
    {
        var salt = Enumerable.Repeat((byte)7, 16).ToArray();
        using var a = Exporter.DeriveKey("p", salt, 1000);
        using var b = Exporter.DeriveKey("p", salt, 1000);
        using var c = Exporter.DeriveKey("q", salt, 1000);
        Assert.Equal(a, b);
        Assert.NotEqual(a, c);
    }
}
