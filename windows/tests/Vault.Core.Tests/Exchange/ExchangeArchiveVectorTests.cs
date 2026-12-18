using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using Vault.Core;
using static Vault.Core.Tests.ExchangeTestSupport;
using V = Vault.Core.Tests.ExchangeArchiveVectors;

namespace Vault.Core.Tests;

/// <summary>
/// The <c>.vaultexport</c> container against bytes that Vault did not produce
/// (<see cref="ExchangeArchiveVectors"/>), and everything a damaged, foreign or newer file can do to it.
/// </summary>
public sealed class ExchangeArchiveVectorTests
{
    private const int HeaderLength = 4 + 1 + 16 + 4;

    /// <summary>The bundle whose JSON is <see cref="ExchangeArchiveVectors.PlainA"/>.</summary>
    private static ExportBundle BundleA() => new()
    {
        ExportedAt = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000),
        Accounts =
        [
            new ExportedAccount
            {
                DisplayName = "Harbor \u2014 \u00DCn\u00EF \U0001F511", Login = "quiet/main", Password = "p\"w\\ \u00E9",
                SteamID = "76561198000000001", Group = "Runners", Archived = true,
                Fields =
                [
                    new Field
                    {
                        Id = Guid.Parse("00000000-0000-0000-0000-0000000000A1"), Label = "Steam API key",
                        Value = "0123456789ABCDEF0123456789ABCDEF", Kind = FieldKind.Secret,
                    },
                    new Field { Id = Guid.Parse("00000000-0000-0000-0000-0000000000A2"), Label = "Phone number", Value = "+31 6 1234 4410" },
                ],
                Notes = "line one\nline two",
                MaFileJSON = "{\"account_name\":\"quiet/main\",\"shared_secret\":\"AQEBAQEBAQEBAQEBAQEBAQEBAQE=\",\"identity_secret\":\"AgICAgICAgICAgICAgICAgICAgI=\",\"Session\":{\"SteamID\":\"76561198000000001\"}}",
                Attachments = [new ExportedAttachment { Filename = "proof.png", Label = "Phone screenshot", Base64 = "UE5HREFUQQ==" }],
            },
            new ExportedAccount
            {
                DisplayName = "Second", Login = "second", Password = "", Archived = false, Fields = [], Notes = "", Attachments = [],
            },
        ],
    };

    private static ExportBundle EmptyBundle() => new() { ExportedAt = DateTimeOffset.FromUnixTimeSeconds(100), Accounts = [] };

    /// <summary>The container put together here, not by <see cref="Exporter.SealArchive(ExportBundle, string, uint)"/>, around any plaintext.</summary>
    private static byte[] Container(ReadOnlySpan<byte> plaintext, string passphrase, uint iterations, byte version = 1)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        using var key = Exporter.DeriveKey(passphrase, salt, iterations);
        var box = ChaChaPoly.Seal(plaintext, key);
        var archive = new byte[HeaderLength + box.Length];
        "VLTX"u8.CopyTo(archive);
        archive[4] = version;
        salt.CopyTo(archive, 5);
        BinaryPrimitives.WriteUInt32BigEndian(archive.AsSpan(21), iterations);
        box.CopyTo(archive, HeaderLength);
        return archive;
    }

    private static ExportError OpenFails(byte[] archive, string passphrase) =>
        Assert.Throws<ExportError>(() => Exporter.OpenArchive(archive, passphrase));

    // MARK: Key derivation

    [Fact]
    public void TestKeyDerivationMatchesPublishedValues()
    {
        using var one = Exporter.DeriveKey("password", "salt"u8, 1);
        using var two = Exporter.DeriveKey("password", "salt"u8, 2);
        using var many = Exporter.DeriveKey("password", "salt"u8, 4096);
        using var longer = Exporter.DeriveKey("passwordPASSWORDpassword", "saltSALTsaltSALTsaltSALTsaltSALTsalt"u8, 4096);
        using var sevens = Exporter.DeriveKey("p", Enumerable.Repeat((byte)7, 16).ToArray(), 1000);
        Assert.Equal(Hex(V.Pbkdf2Rounds1), one.ToArray());
        Assert.Equal(Hex(V.Pbkdf2Rounds2), two.ToArray());
        Assert.Equal(Hex(V.Pbkdf2Rounds4096), many.ToArray());
        Assert.Equal(Hex(V.Pbkdf2Long4096), longer.ToArray());
        Assert.Equal(Hex(V.KeySevens), sevens.ToArray());
        Assert.Equal(256, one.BitCount);
    }

    [Fact]
    public void TestPassphraseBytesAreUtf8AsTypedWithoutNormalisation()
    {
        Assert.Equal(Hex(V.PassphraseNfcUtf8), Utf8(V.PassphraseNfc));
        Assert.Equal(Hex(V.PassphraseNfdUtf8), Utf8(V.PassphraseNfd));
        Assert.Equal(V.PassphraseNfc, V.PassphraseNfd.Normalize(System.Text.NormalizationForm.FormC));
        using var nfc = Exporter.DeriveKey(V.PassphraseNfc, Hex(V.SaltUnicode), 2);
        using var nfd = Exporter.DeriveKey(V.PassphraseNfd, Hex(V.SaltUnicode), 2);
        Assert.Equal(Hex(V.KeyNfc), nfc.ToArray());
        Assert.Equal(Hex(V.KeyNfd), nfd.ToArray());
        Assert.NotEqual(nfc, nfd);
        // Nothing is trimmed and case matters.
        using var plain = Exporter.DeriveKey("pass", Hex(V.SaltUnicode), 2);
        foreach (var other in new[] { " pass", "pass ", "Pass", "pass\n", "\0pass" })
        {
            using var key = Exporter.DeriveKey(other, Hex(V.SaltUnicode), 2);
            Assert.NotEqual(plain, key);
        }
        // Not a difference between the systems but a property of HMAC, which fills a short key with
        // zero bytes: NUL characters at the end of a passphrase change nothing, on the Mac either.
        using var padded = Exporter.DeriveKey("pass\0\0", Hex(V.SaltUnicode), 2);
        Assert.Equal(plain, padded);
    }

    [Fact]
    public void TestHalfSurrogateInPassphraseBecomesReplacementCharacterAsOnTheMac()
    {
        // A Swift string cannot hold half of a pair; text that arrives with one holds U+FFFD instead.
        using var broken = Exporter.DeriveKey("a\uD83Db", Hex(V.SaltUnicode), 2);
        using var replaced = Exporter.DeriveKey("a\uFFFDb", Hex(V.SaltUnicode), 2);
        Assert.Equal(replaced, broken);
    }

    [Fact]
    public void TestOwnPbkdf2BlockAgreesWithTheFramework()
    {
        // Pbkdf2Block serves round counts above Int32.MaxValue, which nothing can run in a test. It is
        // the same loop for every count, so it is compared where the framework can be asked.
        var salt = Hex(V.SaltA);
        foreach (var passwordLength in new[] { 1, 31, 32, 33, 63, 64, 65, 200 })
        {
            var password = Enumerable.Range(0, passwordLength).Select(i => (byte)(i * 7 + 1)).ToArray();
            foreach (var rounds in new uint[] { 1, 2, 3, 17, 1000 })
            {
                var expected = Rfc2898DeriveBytes.Pbkdf2(password, salt, (int)rounds, HashAlgorithmName.SHA256, 32);
                var actual = new byte[32];
                Exporter.Pbkdf2Block(password, salt, rounds, actual);
                Assert.Equal(expected, actual);
            }
        }
        var published = new byte[32];
        Exporter.Pbkdf2Block("password"u8, "salt"u8, 4096, published);
        Assert.Equal(Hex(V.Pbkdf2Rounds4096), published);
        _ = Assert.Throws<ArgumentException>(() => Exporter.Pbkdf2Block("p"u8, "s"u8, 1, new byte[31]));
        _ = Assert.Throws<ArgumentOutOfRangeException>(() => Exporter.Pbkdf2Block("p"u8, "s"u8, 0, new byte[32]));
    }

    [Fact]
    public void TestDerivationRefusesEmptyPassphraseAndZeroRounds()
    {
        Assert.Equal(ExportError.EmptyPassphrase, Assert.Throws<ExportError>(() => Exporter.DeriveKey("", Hex(V.SaltA), 1000)));
        // The empty passphrase is reported first, as in Swift.
        Assert.Equal(ExportError.EmptyPassphrase, Assert.Throws<ExportError>(() => Exporter.DeriveKey("", Hex(V.SaltA), 0)));
        Assert.Equal(ExportError.BadArchive, Assert.Throws<ExportError>(() => Exporter.DeriveKey("p", Hex(V.SaltA), 0)));
        Assert.Equal(ExportError.BadArchive, Assert.Throws<ExportError>(() => Exporter.SealArchive(EmptyBundle(), "p", iterations: 0)));
        Assert.Equal(ExportError.EmptyPassphrase, Assert.Throws<ExportError>(() => Exporter.SealArchive(EmptyBundle(), "")));
    }

    // MARK: Vectors

    [Fact]
    public void TestBundleJsonIsTheVectorPlaintext()
    {
        Assert.Equal(Convert.FromBase64String(V.PlainA), VaultJson.Encode(BundleA(), JsonDateStrategy.Iso8601));
        Assert.Equal(Convert.FromBase64String(V.PlainEmpty), VaultJson.Encode(EmptyBundle(), JsonDateStrategy.Iso8601));
        // Slashes are escaped the way Swift's JSONEncoder escapes them, text outside ASCII is not escaped, no byte-order mark.
        var text = Decoded(Convert.FromBase64String(V.PlainA));
        Assert.Contains("\"login\":\"quiet\\/main\"", text, StringComparison.Ordinal);
        Assert.Contains("Harbor \u2014 \u00DCn\u00EF \U0001F511", text, StringComparison.Ordinal);
        Assert.StartsWith("{\"format\":\"vault-export\",\"version\":1,\"exportedAt\":\"2023-11-14T22:13:20Z\"", text, StringComparison.Ordinal);
    }

    private static string Decoded(byte[] utf8) => new System.Text.UTF8Encoding(false, true).GetString(utf8);

    [Fact]
    public void TestSealedArchiveMatchesTheVectorByteForByte()
    {
        var sealedA = Exporter.SealArchive(BundleA(), V.Passphrase, 1000, Hex(V.SaltA), Hex(V.NonceA));
        Assert.Equal(Hex(V.ArchiveA), sealedA);
        var sealedUnicode = Exporter.SealArchive(BundleA(), V.PassphraseNfc, 2, Hex(V.SaltUnicode), Hex(V.NonceUnicode));
        Assert.Equal(Hex(V.ArchiveUnicode), sealedUnicode);
    }

    [Fact]
    public void TestDefaultRoundsVectorAndHeader()
    {
        Assert.Equal(600_000u, Exporter.Pbkdf2Iterations);
        Assert.Equal((byte)1, Exporter.ArchiveVersion);
        Assert.Equal("VLTX"u8.ToArray(), Exporter.ArchiveMagic.ToArray());
        var archive = Exporter.SealArchive(EmptyBundle(), V.SpacedPassphrase, Exporter.Pbkdf2Iterations, Hex(V.SaltDefault), Hex(V.NonceDefault));
        Assert.Equal(Hex(V.ArchiveDefaultRounds), archive);
        Assert.Equal(new byte[] { 0x00, 0x09, 0x27, 0xC0 }, archive[21..25]);
        Assert.Equal(EmptyBundle(), Exporter.OpenArchive(Hex(V.ArchiveDefaultRounds), V.SpacedPassphrase));
        // The spaces are part of the passphrase.
        Assert.Equal(ExportError.WrongPassphrase, OpenFails(Hex(V.ArchiveDefaultRounds), V.SpacedPassphrase.Trim()));
    }

    [Fact]
    public void TestVectorArchivesOpen()
    {
        Assert.Equal(BundleA(), Exporter.OpenArchive(Hex(V.ArchiveA), V.Passphrase));
        // The keys in another order, as a Mac may write them.
        Assert.Equal(BundleA(), Exporter.OpenArchive(Hex(V.ArchiveB), V.Passphrase));
        Assert.Equal(BundleA(), Exporter.OpenArchive(Hex(V.ArchiveUnicode), V.PassphraseNfc));
        Assert.Equal(ExportError.WrongPassphrase, OpenFails(Hex(V.ArchiveUnicode), V.PassphraseNfd));
        var restored = ArchiveRestore.Open(Hex(V.ArchiveB), V.Passphrase);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000), restored.ExportedAt);
        Assert.Equal(["quiet/main", "second"], restored.Document.Accounts.Select(account => account.Login));
        Assert.Equal("p\"w\\ \u00E9", restored.Document.Accounts[0].Password);
        Assert.Equal("AQEBAQEBAQEBAQEBAQEBAQEBAQE=", restored.Document.Accounts[0].GuardSecrets?.SharedSecret);
        Assert.Equal(BundleA().Accounts[0].MaFileJSON, restored.Document.Accounts[0].GuardSecrets?.MaFileJSON);
        Assert.Equal(["Runners"], restored.Document.Groups.Select(group => group.Name));
        Assert.Null(restored.Document.Accounts[1].GroupID);
        Assert.Equal("PNGDATA"u8.ToArray(), restored.Attachments.Values.Single().ToArray());
    }

    [Fact]
    public void TestDefaultSealUsesFreshSaltAndNonceAndTheDocumentedLayout()
    {
        var bundle = BundleA();
        var plain = VaultJson.Encode(bundle, JsonDateStrategy.Iso8601);
        var first = Exporter.SealArchive(bundle, V.Passphrase, iterations: 3);
        var second = Exporter.SealArchive(bundle, V.Passphrase, iterations: 3);
        foreach (var archive in new[] { first, second })
        {
            Assert.Equal(HeaderLength + 12 + plain.Length + 16, archive.Length);
            Assert.Equal("VLTX"u8.ToArray(), archive[..4]);
            Assert.Equal((byte)1, archive[4]);
            Assert.Equal(3u, BinaryPrimitives.ReadUInt32BigEndian(archive.AsSpan(21)));
            Assert.NotEqual(new byte[16], archive[5..21]);
            Assert.Equal(bundle, Exporter.OpenArchive(archive, V.Passphrase));
            // The box is nonce + ciphertext + tag under the derived key.
            using var key = Exporter.DeriveKey(V.Passphrase, archive.AsSpan(5, 16), 3);
            Assert.Equal(plain, ChaChaPoly.Open(archive.AsSpan(HeaderLength), key));
        }
        Assert.NotEqual(first[5..21], second[5..21]);
        Assert.NotEqual(first[25..37], second[25..37]);
        _ = Assert.Throws<ArgumentException>(() => Exporter.SealArchive(bundle, V.Passphrase, 3, new byte[15], Hex(V.NonceA)));
    }

    // MARK: Wrong passphrase, damage

    [Fact]
    public void TestWrongPassphrases()
    {
        var archive = Hex(V.ArchiveA);
        foreach (var wrong in new[] { "wrong", V.Passphrase + " ", " " + V.Passphrase, V.Passphrase.ToUpperInvariant(), V.Passphrase[..^1], "\0" + V.Passphrase })
        {
            Assert.Equal(ExportError.WrongPassphrase, OpenFails(archive, wrong));
        }
        // An empty passphrase is its own error, but only for a file that is an archive at all.
        Assert.Equal(ExportError.EmptyPassphrase, OpenFails(archive, ""));
        Assert.Equal(ExportError.BadArchive, OpenFails(Utf8("nope"), ""));
        Assert.Equal(ExportError.WrongPassphrase, Assert.Throws<ExportError>(() => ArchiveRestore.Open(archive, "wrong")));
    }

    [Fact]
    public void TestEveryTruncationIsRejected()
    {
        var archive = Hex(V.ArchiveUnicode); // 2 rounds, so that hundreds of attempts stay quick
        Assert.Equal(BundleA(), Exporter.OpenArchive(archive, V.PassphraseNfc));
        for (var length = 0; length < archive.Length; length++)
        {
            // Up to 53 bytes there cannot be a header and a box (25 + 12 + at least one byte + 16).
            var expected = length <= HeaderLength + 28 ? ExportError.BadArchive : ExportError.WrongPassphrase;
            Assert.Equal(expected, OpenFails(archive[..length], V.PassphraseNfc));
        }
        // Bytes after the end are as bad as missing ones.
        Assert.Equal(ExportError.WrongPassphrase, OpenFails([.. archive, 0], V.PassphraseNfc));
        Assert.Equal(ExportError.BadArchive, OpenFails([], V.PassphraseNfc));
    }

    [Fact]
    public void TestEveryFlippedBitIsRejected()
    {
        var archive = Exporter.SealArchive(ExchangeTestSupport.Bundle(), "p", 2, Hex(V.SaltA), Hex(V.NonceA));
        _ = Exporter.OpenArchive(archive, "p");
        for (var index = 0; index < archive.Length; index++)
        {
            for (var bit = 0; bit < 8; bit++)
            {
                var broken = (byte[])archive.Clone();
                broken[index] ^= (byte)(1 << bit);
                ExportError expected;
                if (index < 5)
                {
                    expected = ExportError.BadArchive; // magic, version
                }
                else if (index is >= 21 and < 25)
                {
                    var rounds = BinaryPrimitives.ReadUInt32BigEndian(broken.AsSpan(21));
                    // Another count within the limit derives another key. (Counts in the millions are
                    // left to TestIterationBounds: they take seconds each.)
                    if (rounds is > 100_000 and <= 5_000_000) continue;
                    expected = rounds is 0 or > 5_000_000 ? ExportError.BadArchive : ExportError.WrongPassphrase;
                }
                else
                {
                    expected = ExportError.WrongPassphrase; // salt, nonce, ciphertext, tag
                }
                Assert.Equal(expected, OpenFails(broken, "p"));
            }
        }
    }

    [Fact]
    public void TestMinimumLength()
    {
        // 54 bytes is the smallest file that is looked into: header, nonce, one byte, tag.
        var smallest = Container("1"u8, "p", 2);
        Assert.Equal(54, smallest.Length);
        // It opens (the passphrase is right) and then is not a bundle: Swift's DecodingError.
        _ = Assert.ThrowsAny<JsonException>(() => Exporter.OpenArchive(smallest, "p"));
        _ = Assert.ThrowsAny<JsonException>(() => ArchiveRestore.Open(smallest, "p"));
        Assert.Equal(ExportError.BadArchive, OpenFails(smallest[..53], "p"));
        // An empty plaintext (53 bytes) is refused before any work, even though the box is authentic.
        Assert.Equal(ExportError.BadArchive, OpenFails(Container([], "p", 2), "p"));
        var garbage = new byte[54];
        "VLTX"u8.CopyTo(garbage);
        garbage[4] = 1;
        garbage[24] = 1;
        Assert.Equal(ExportError.WrongPassphrase, OpenFails(garbage, "p"));
    }

    [Fact]
    public void TestIterationBounds()
    {
        var plain = VaultJson.Encode(EmptyBundle(), JsonDateStrategy.Iso8601);
        // One round and the largest count the reader accepts both work.
        Assert.Equal(EmptyBundle(), Exporter.OpenArchive(Exporter.SealArchive(EmptyBundle(), "p", iterations: 1), "p"));
        Assert.Equal(EmptyBundle(), Exporter.OpenArchive(Exporter.SealArchive(EmptyBundle(), "p", iterations: 5_000_000), "p"));
        // Anything else in the unauthenticated header is refused before a key is derived: the file below
        // is sealed with 2 rounds and its header then claims another count.
        foreach (var claimed in new uint[] { 0, 5_000_001, 0x7FFF_FFFF, 0x8000_0000, 0xFFFF_FFFF })
        {
            var archive = Container(plain, "p", 2);
            BinaryPrimitives.WriteUInt32BigEndian(archive.AsSpan(21), claimed);
            Assert.Equal(ExportError.BadArchive, OpenFails(archive, "p"));
        }
        // A count within the limit that is not the one used: the key differs.
        var other = Container(plain, "p", 2);
        BinaryPrimitives.WriteUInt32BigEndian(other.AsSpan(21), 3);
        Assert.Equal(ExportError.WrongPassphrase, OpenFails(other, "p"));
    }

    // MARK: Newer and foreign files

    [Fact]
    public void TestNewerContainerVersionIsNotAnArchiveForThisVault()
    {
        var plain = VaultJson.Encode(EmptyBundle(), JsonDateStrategy.Iso8601);
        Assert.Equal(EmptyBundle(), Exporter.OpenArchive(Container(plain, "p", 2, version: 1), "p"));
        foreach (var version in new byte[] { 0, 2, 3, 255 })
        {
            Assert.Equal(ExportError.BadArchive, OpenFails(Container(plain, "p", 2, version), "p"));
        }
        // Other files: a vault document ("VLT" + version), text, an empty file, a lower-case magic.
        var vaultFile = Container(plain, "p", 2);
        "VLT\u0001"u8.CopyTo(vaultFile);
        Assert.Equal(ExportError.BadArchive, OpenFails(vaultFile, "p"));
        var lowerCase = Container(plain, "p", 2);
        "vltx"u8.CopyTo(lowerCase);
        Assert.Equal(ExportError.BadArchive, OpenFails(lowerCase, "p"));
        Assert.Equal(ExportError.BadArchive, OpenFails(Utf8(new string('x', 500)), "p"));
        Assert.Equal(ExportError.BadArchive, OpenFails(new byte[500], "p"));
    }

    [Fact]
    public void TestNewerBundleVersionOpensButIsNotRestored()
    {
        const string accounts = "\"accounts\":[{\"displayName\":\"A\",\"login\":\"a\",\"password\":\"\",\"archived\":false,\"fields\":[],\"notes\":\"\",\"attachments\":[]}]";
        byte[] Sealed(string head) => Container(Utf8("{" + head + ",\"exportedAt\":\"2023-11-14T22:13:20Z\"," + accounts + "}"), "p", 2);

        // Version 2 of the bundle: the container opens, the restore refuses it by name.
        var newer = Sealed("\"format\":\"vault-export\",\"version\":2");
        Assert.Equal(2L, Exporter.OpenArchive(newer, "p").Version);
        Assert.Equal(VaultRecoveryError.InvalidArchive("unsupported format or version."),
            Assert.Throws<VaultRecoveryError>(() => ArchiveRestore.Open(newer, "p")));
        Assert.Equal("Cannot restore this archive: unsupported format or version.",
            Assert.Throws<VaultRecoveryError>(() => ArchiveRestore.Open(newer, "p")).Message);
        foreach (var head in new[] { "\"format\":\"vault-export\",\"version\":0", "\"format\":\"vault-export\",\"version\":-1", "\"format\":\"Vault-Export\",\"version\":1", "\"format\":\"\",\"version\":1" })
        {
            Assert.Equal(VaultRecoveryError.InvalidArchive("unsupported format or version."),
                Assert.Throws<VaultRecoveryError>(() => ArchiveRestore.Open(Sealed(head), "p")));
        }
        // Version 1 with keys this version does not know: they are ignored, as Swift's decoder ignores them.
        var extended = Container(Utf8("{\"format\":\"vault-export\",\"version\":1,\"exportedAt\":\"2023-11-14T22:13:20Z\",\"future\":{\"x\":[1,2]},"
            + "\"accounts\":[{\"displayName\":\"A\",\"login\":\"a\",\"password\":\"\",\"archived\":false,\"fields\":[],\"notes\":\"\",\"attachments\":[],\"futureField\":true}]}"), "p", 2);
        Assert.Equal("a", ArchiveRestore.Open(extended, "p").Document.Accounts.Single().Login);
        // What Swift's synthesized decoder requires is required here: every key without "?" in the Swift type.
        foreach (var head in new[] { "\"format\":\"vault-export\"", "\"version\":1", "\"format\":\"vault-export\",\"version\":\"1\"", "\"format\":\"vault-export\",\"version\":1.5", "\"format\":\"vault-export\",\"version\":99999999999999999999" })
        {
            _ = Assert.ThrowsAny<JsonException>(() => Exporter.OpenArchive(Sealed(head), "p"));
        }
        var noDate = Container(Utf8("{\"format\":\"vault-export\",\"version\":1," + accounts + "}"), "p", 2);
        _ = Assert.ThrowsAny<JsonException>(() => Exporter.OpenArchive(noDate, "p"));
        var noPassword = Container(Utf8("{\"format\":\"vault-export\",\"version\":1,\"exportedAt\":\"2023-11-14T22:13:20Z\",\"accounts\":[{\"displayName\":\"A\",\"login\":\"a\",\"archived\":false,\"fields\":[],\"notes\":\"\",\"attachments\":[]}]}"), "p", 2);
        _ = Assert.ThrowsAny<JsonException>(() => Exporter.OpenArchive(noPassword, "p"));
    }

    // MARK: Size

    [Fact]
    public void TestLargeAttachmentsRoundTripThroughArchiveRestoreAndStore()
    {
        // Two attachments of 6 MB and one empty one: megabytes of base64 inside the JSON inside the box.
        var first = RandomNumberGenerator.GetBytes(6 * 1024 * 1024);
        var second = RandomNumberGenerator.GetBytes((6 * 1024 * 1024) + 1);
        var bundle = ExchangeTestSupport.Bundle(attachments:
        [
            new ExportedAttachment { Filename = "first.bin", Label = "First", Base64 = Convert.ToBase64String(first) },
            new ExportedAttachment { Filename = "second.bin", Label = "Second", Base64 = Convert.ToBase64String(second) },
            new ExportedAttachment { Filename = "empty.bin", Label = "Empty", Base64 = "" },
        ]);
        var archive = Exporter.SealArchive(bundle, "p", iterations: 2);
        Assert.True(archive.Length > 16 * 1024 * 1024);
        var restored = ArchiveRestore.Open(archive, "p");
        var account = restored.Document.Accounts.Single();
        Assert.Equal(new[] { first.LongLength, second.LongLength, 0L }, account.Attachments.Select(attachment => attachment.ByteCount));
        Assert.Equal(first, restored.Attachments[account.Attachments[0].Id].ToArray());
        Assert.Equal(second, restored.Attachments[account.Attachments[1].Id].ToArray());
        Assert.True(restored.Attachments[account.Attachments[2].Id].IsEmpty);
        using var temp = new TempDirectory();
        var store = new VaultStore(temp.File("store"));
        using var key = SymmetricKey.Generate();
        restored.Save(store, key);
        restored.Verify(store, key);
        var again = new Exporter(store, key).Bundle(restored.Document, restored.Document.Accounts, includeAttachments: true);
        Assert.Equal(bundle.Accounts, again.Accounts);
        // One damaged byte in the middle of megabytes is still found.
        archive[archive.Length / 2] ^= 0x40;
        Assert.Equal(ExportError.WrongPassphrase, OpenFails(archive, "p"));
    }

    [Fact]
    public void TestManyAccountsRoundTrip()
    {
        var accounts = Enumerable.Range(0, 2000).Select(index => new ExportedAccount
        {
            DisplayName = $"Account {index}", Login = $"login_{index}", Password = $"password-{index}", SteamID = (76561198000000000 + index).ToString(System.Globalization.CultureInfo.InvariantCulture),
            Group = $"Group {index % 7}", Archived = index % 2 == 0, Fields = [new Field { Label = "Email", Value = $"{index}@example.invalid" }],
            Notes = new string('n', index % 50), Attachments = [],
        }).ToValueList();
        var bundle = new ExportBundle { ExportedAt = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000), Accounts = accounts };
        var opened = Exporter.OpenArchive(Exporter.SealArchive(bundle, "p", iterations: 2), "p");
        Assert.Equal(bundle, opened);
        var restored = new ArchiveRestore(opened);
        Assert.Equal(2000, restored.Document.Accounts.Count);
        Assert.Equal(7, restored.Document.Groups.Count);
    }

    // MARK: Errors and what they print

    [Fact]
    public void TestErrorTextsAreTheSwiftTexts()
    {
        Assert.Equal("Choose a passphrase for the encrypted archive.", ExportError.EmptyPassphrase.Message);
        Assert.Equal("No accounts selected.", ExportError.NothingToExport.Message);
        Assert.Equal("Select at least one item to export.", ExportError.NoFieldsSelected.Message);
        Assert.Equal("No saved values in the selected items.", ExportError.NothingToCopy.Message);
        Assert.Equal("This is not a Vault export archive.", ExportError.BadArchive.Message);
        Assert.Equal("Wrong passphrase, or the archive was altered.", ExportError.WrongPassphrase.Message);
        Assert.Equal("Cannot restore this archive: duplicate login x.", VaultRecoveryError.InvalidArchive("duplicate login x.").Message);
        Assert.Equal("Type the confirmation word before continuing.", VaultRecoveryError.ConfirmationRequired.Message);
        Assert.Equal("Authenticate again to restore or reset Vault.", VaultRecoveryError.AuthenticationRequired.Message);
        Assert.Equal("Close Vault's account browsers and wait for Steam operations to stop, then try again.", VaultRecoveryError.Busy.Message);
        Assert.Equal("The old master key could not be removed. Vault was not reset.", VaultRecoveryError.KeyNotDeleted.Message);
        Assert.Equal("Recovery could not finish. Keep the Vault folder and its dated recovery folders, then retry recovery.",
            VaultRecoveryError.RecoveryFailed.Message);
        // Equatable, payload included.
        Assert.Equal(ExportError.BadArchive, ExportError.BadArchive);
        Assert.NotEqual(ExportError.BadArchive, ExportError.WrongPassphrase);
        Assert.Equal(VaultRecoveryError.InvalidArchive("a"), VaultRecoveryError.InvalidArchive("a"));
        Assert.NotEqual(VaultRecoveryError.InvalidArchive("a"), VaultRecoveryError.InvalidArchive("b"));
        Assert.NotEqual(VaultRecoveryError.Busy, VaultRecoveryError.RecoveryFailed);
    }

    [Fact]
    public void TestNothingPrintsItsSecrets()
    {
        var bundle = BundleA();
        foreach (var text in new[]
        {
            bundle.ToString(), bundle.Accounts[0].ToString(), bundle.Accounts[0].Attachments[0].ToString(),
            new ExportFormat.EncryptedArchive("correct horse").ToString(), $"{(ExportFormat)new ExportFormat.EncryptedArchive("correct horse")}",
        })
        {
            foreach (var secret in new[] { "correct horse", "p\"w", "0123456789ABCDEF", "UE5HREFUQQ==", "quiet/main" })
            {
                Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
            }
        }
        // The errors of a failed open say nothing about the passphrase or the contents.
        var wrong = OpenFails(Hex(V.ArchiveA), "a-wrong-passphrase");
        Assert.DoesNotContain("a-wrong-passphrase", wrong.ToString(), StringComparison.Ordinal);
    }
}
