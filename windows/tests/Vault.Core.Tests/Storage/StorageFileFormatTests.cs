using System.Text;
using Vault.Core;
using static Vault.Core.Tests.StorageTestSupport;

namespace Vault.Core.Tests;

/// <summary>
/// The file format is the Mac's, byte for byte: "VLT" + version (1) + 12-byte nonce + ciphertext +
/// 16-byte tag, ChaCha20-Poly1305 without associated data, over the JSON that Swift's JSONEncoder
/// writes with ISO 8601 dates and sorted keys.
/// <para>
/// The vectors below were not made by Vault's code: the ciphertext comes from OpenSSL
/// (chacha20-poly1305 through Node's crypto module) and the JSON is written out by hand the way
/// JSONEncoder prints it ("/" as "\/", keys sorted, absent optionals left out).
/// </para>
/// </summary>
public sealed class StorageFileFormatTests
{
    // 00 01 02 ... 1f
    private static SymmetricKey Key() => new(Enumerable.Range(0, 32).Select(i => (byte)i).ToArray());

    // a0 a1 ... ab
    private static readonly byte[] Nonce = [.. Enumerable.Range(0, 12).Select(i => (byte)(0xa0 + i))];

    private const string DocumentJson =
        """{"accounts":[{"agentVisible":false,"archived":false,"attachments":[],"createdAt":"2026-01-02T03:04:05Z","displayName":"Harbor 01","fields":[],"groupID":"0A1B2C3D-4E5F-4A6B-8C7D-8E9FA0B1C2D3","id":"11111111-2222-4333-8444-555555555555","login":"sample","notes":"","password":"p\/w","updatedAt":"2026-01-03T04:05:06Z"}],"groups":[{"colorHex":"#1F3A5F","grantsEngineAccess":true,"id":"0A1B2C3D-4E5F-4A6B-8C7D-8E9FA0B1C2D3","name":"Runners"}],"version":1}""";

    private static readonly byte[] DocumentFile = Convert.FromHexString(
        "564c5401a0a1a2a3a4a5a6a7a8a9aaab7789193c2e89b7c3d47cd12ea781df9afa3bbdcb150313cad6b4be934b04a260" +
        "1fe53aa8cfbb9ce2afba90d93f6b1e2726b72f142b6d1ff54637632d2944d1bb93c13c1314cbf1824791a6ec69f1dd5c" +
        "3abb3dd32e8abb904a057ab2dafc9381ac735d90ba014fd98d240911e4ac7a8c06a3de30776ac8edc99ec23cc0b0800f" +
        "5d01de98e0c297a77697e5662799357eebbd74993f6c286bdc47c6d8fbb7a537dc972a176ddb105fec8dce6da0f25a09" +
        "da86a76442de819105deea272a68293b4be6da3e32ea3b674d21ff015002c300b21a6ada91a05ac04504abdda734fdaf" +
        "9fcef17ab38c40668cb15052513dbafab2493aa7b4e429e6a9c8a1f1b1ed40b10e8716910029fa346a0658a828daa934" +
        "c8bba6697853f5e8d43c9b77bf6c4259d5c6263912d8c553ddbdaf636a47d1b948d73fd2dad118fceec023dc11d32f37" +
        "b7d6b6ddc942f63a3635b29d1ac9a1aa3bc61b34ed7cc84c47d9dfd9253bfff487eb2d7cd433d2f2fed319075c283d4d" +
        "16dc391eeba02da497d9f02a2e1add50914b48627121a5cf283f3db7ea49337b0ff354568327fd21ecc492e4f41a60bb" +
        "29b291e7c0ada718f54a09eb08d58fc5817802958d7e56637458732a02f9b58bf3b4e4c73b038d39c2c7e767a2a9c61a" +
        "4861fe");

    /// <summary>An empty plaintext: the shortest file there can be (3 + 1 + 12 + 0 + 16 bytes).</summary>
    private static readonly byte[] EmptyFile = Convert.FromHexString("564c5401a0a1a2a3a4a5a6a7a8a9aaab03b413aef83b384887a4d68052fd59aa");

    /// <summary>An attachment whose bytes are 01 02 03 04.</summary>
    private static readonly byte[] AttachmentFile = Convert.FromHexString("564c5401a0a1a2a3a4a5a6a7a8a9aaab0da97b5bd100961a850f9c72e4fc1ad225d60d9f");

    private static readonly Guid GroupID = Guid.Parse("0A1B2C3D-4E5F-4A6B-8C7D-8E9FA0B1C2D3");
    private static readonly Guid AccountID = Guid.Parse("11111111-2222-4333-8444-555555555555");

    private static VaultDocument Document() => new()
    {
        Groups = [new Group { Id = GroupID, Name = "Runners", ColorHex = "#1F3A5F", GrantsEngineAccess = true }],
        Accounts =
        [
            new Account
            {
                Id = AccountID, DisplayName = "Harbor 01", Login = "sample", Password = "p/w", GroupID = GroupID,
                CreatedAt = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero),
                UpdatedAt = new DateTimeOffset(2026, 1, 3, 4, 5, 6, TimeSpan.Zero),
            },
        ],
    };

    private static VaultStoreError OpenError(byte[] blob, SymmetricKey key) => Assert.Throws<VaultStoreError>(() => VaultStore.Open(blob, key));

    [Fact]
    public void TheVectorsHaveTheDocumentedLayout()
    {
        Assert.Equal(451, Encoding.UTF8.GetByteCount(DocumentJson));
        Assert.Equal(3 + 1 + 12 + 451 + 16, DocumentFile.Length);
        Assert.Equal("VLT"u8.ToArray(), DocumentFile[..3]);
        Assert.Equal(1, DocumentFile[3]);
        Assert.Equal(Nonce, DocumentFile[4..16]);
        Assert.Equal("VLT"u8.ToArray(), VaultStore.Magic.ToArray());
        Assert.Equal(1, VaultStore.FormatVersion);
    }

    [Fact]
    public void AFileMadeElsewhereIsDecrypted()
    {
        using var key = Key();
        Assert.Equal(DocumentJson, Encoding.UTF8.GetString(VaultStore.Open(DocumentFile, key)));
        Assert.Empty(VaultStore.Open(EmptyFile, key));
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, VaultStore.Open(AttachmentFile, key));
    }

    [Fact]
    public void SealingWithTheSameKeyAndNonceGivesTheSameBytes()
    {
        using var key = Key();
        Assert.Equal(DocumentFile, VaultStore.Seal(Encoding.UTF8.GetBytes(DocumentJson), key, Nonce));
        Assert.Equal(EmptyFile, VaultStore.Seal([], key, Nonce));
        Assert.Equal(AttachmentFile, VaultStore.Seal([1, 2, 3, 4], key, Nonce));
    }

    [Fact]
    public void SealingWithoutANonceTakesAFreshOneEveryTime()
    {
        using var key = Key();
        var first = VaultStore.Seal([1, 2, 3, 4], key);
        var second = VaultStore.Seal([1, 2, 3, 4], key);
        Assert.Equal(AttachmentFile.Length, first.Length);
        Assert.Equal(AttachmentFile[..4], first[..4]);
        Assert.NotEqual(first[4..16], second[4..16]);
        Assert.NotEqual(Nonce, first[4..16]);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, VaultStore.Open(first, key));
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, VaultStore.Open(second, key));
    }

    [Fact]
    public void TheDocumentIsEncodedAsJSONEncoderEncodesIt()
    {
        Assert.Equal(DocumentJson, Encoding.UTF8.GetString(VaultJson.Encode(Document(), JsonDateStrategy.Iso8601, sortedKeys: true)));
        Assert.Equal(Document(), VaultJson.Decode<VaultDocument>(Encoding.UTF8.GetBytes(DocumentJson), JsonDateStrategy.Iso8601));
    }

    // The other two sealed documents, written out the way JSONEncoder prints them (sorted keys,
    // ISO 8601 dates, "/" as "\/", other characters as they are, absent optionals left out).
    private const string CustomersJson =
        """{"customers":[{"alts":[{"id":"22222222-3333-4444-8555-666666666666","note":"trade bot","steam":"[U:1:22202]"}],"attachments":[{"addedAt":"2026-01-04T05:06:07Z","byteCount":4,"filename":"chat.png","id":"33333333-4444-4555-8666-777777777777","label":"chat"}],"createdAt":"2026-01-02T03:04:05Z","discord":"zoë#1","fields":[{"id":"44444444-5555-4666-8777-888888888888","kind":"text","label":"Trade URL","value":"https:\/\/steamcommunity.com\/tradeoffer\/new\/?partner=22202&token=x"}],"id":"11111111-2222-4333-8444-555555555555","name":"Zoë","notes":"Pays in USDT","steam":"76561197960287930","tags":"vip, repeat buyer","updatedAt":"2026-01-03T04:05:06Z"}],"version":1}""";

    private static CustomerLedger Customers() => new()
    {
        Customers =
        [
            new Customer
            {
                Id = AccountID, Name = "Zoë", Steam = "76561197960287930", Discord = "zoë#1", Tags = "vip, repeat buyer",
                Fields = [new Field { Id = Guid.Parse("44444444-5555-4666-8777-888888888888"), Label = "Trade URL", Value = "https://steamcommunity.com/tradeoffer/new/?partner=22202&token=x" }],
                Notes = "Pays in USDT",
                Attachments =
                [
                    new Attachment
                    {
                        Id = Guid.Parse("33333333-4444-4555-8666-777777777777"), Filename = "chat.png", Label = "chat", ByteCount = 4,
                        AddedAt = new DateTimeOffset(2026, 1, 4, 5, 6, 7, TimeSpan.Zero),
                    },
                ],
                Alts = [new AltAccount { Id = Guid.Parse("22222222-3333-4444-8555-666666666666"), Note = "trade bot", Steam = "[U:1:22202]" }],
                CreatedAt = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero),
                UpdatedAt = new DateTimeOffset(2026, 1, 3, 4, 5, 6, TimeSpan.Zero),
            },
        ],
    };

    private const string HistoryJson =
        """{"entries":[{"accountID":"11111111-2222-4333-8444-555555555555","at":"2026-01-05T06:07:08Z","changedFields":["Password"],"id":"55555555-6666-4777-8888-999999999999","kind":"changed","summary":"Password changed"}],"version":1}""";

    private static HistoryDocument History() => new()
    {
        Entries =
        [
            new HistoryEntry
            {
                Id = Guid.Parse("55555555-6666-4777-8888-999999999999"), AccountID = AccountID, Kind = HistoryKind.Changed,
                At = new DateTimeOffset(2026, 1, 5, 6, 7, 8, TimeSpan.Zero), Summary = "Password changed", ChangedFields = ["Password"],
            },
        ],
    };

    [Fact]
    public void TheCustomerLedgerAndTheHistoryAreEncodedAsJSONEncoderEncodesThem()
    {
        Assert.Equal(CustomersJson, Encoding.UTF8.GetString(VaultJson.Encode(Customers(), JsonDateStrategy.Iso8601, sortedKeys: true)));
        Assert.Equal(Customers(), VaultJson.Decode<CustomerLedger>(Encoding.UTF8.GetBytes(CustomersJson), JsonDateStrategy.Iso8601));
        Assert.Equal(HistoryJson, Encoding.UTF8.GetString(VaultJson.Encode(History(), JsonDateStrategy.Iso8601, sortedKeys: true)));
        Assert.Equal(History(), VaultJson.Decode<HistoryDocument>(Encoding.UTF8.GetBytes(HistoryJson), JsonDateStrategy.Iso8601));
    }

    [Fact]
    public void TheStoreWritesThoseJSONTextsIntoItsOtherFilesAndReadsThemBack()
    {
        using var folder = new TempDirectory();
        using var key = Key();
        var store = new VaultStore(folder.Path);
        // Files sealed elsewhere would hold exactly these plaintexts; seal them with the fixed nonce and let the store read them.
        Write(store.CustomersURL, VaultStore.Seal(Encoding.UTF8.GetBytes(CustomersJson), key, Nonce));
        Write(store.HistoryURL, VaultStore.Seal(Encoding.UTF8.GetBytes(HistoryJson), key, Nonce));
        Assert.Equal(Customers(), store.LoadCustomers(key));
        Assert.Equal(History(), store.LoadHistory(key));

        store.SaveCustomers(Customers(), key);
        store.SaveHistory(History(), key);
        Assert.Equal(CustomersJson, Encoding.UTF8.GetString(VaultStore.Open(Read(store.CustomersURL), key)));
        Assert.Equal(HistoryJson, Encoding.UTF8.GetString(VaultStore.Open(Read(store.HistoryURL), key)));
    }

    [Fact]
    public void TheStoreReadsAVaultMadeElsewhereAndWritesTheSameJSON()
    {
        using var folder = new TempDirectory();
        using var key = Key();
        var store = new VaultStore(folder.Path);
        Write(store.DocumentURL, DocumentFile);
        var loaded = store.Load(key);
        Assert.Equal(Document(), loaded);
        Assert.Equal("p/w", loaded.Accounts[0].Password);

        // And the reverse: what the store writes is the same plaintext in the same envelope.
        store.Save(loaded, key);
        var written = Read(store.DocumentURL);
        Assert.Equal(DocumentFile.Length, written.Length);
        Assert.Equal(DocumentFile[..4], written[..4]);
        Assert.Equal(DocumentJson, Encoding.UTF8.GetString(VaultStore.Open(written, key)));
        // The backup of the first file is that file, byte for byte.
        var backup = Assert.Single(Directory.GetFiles(store.BackupsDirectory));
        Assert.Equal(DocumentFile, Read(backup));
    }

    [Fact]
    public void TheStoreReadsAnAttachmentMadeElsewhere()
    {
        using var folder = new TempDirectory();
        using var key = Key();
        var store = new VaultStore(folder.Path);
        var id = Guid.Parse("AAAAAAAA-BBBB-4CCC-8DDD-EEEEEEEEEEEE");
        _ = Directory.CreateDirectory(store.AttachmentsDirectory);
        // The file name is the UUID in upper case, as Swift's uuidString writes it.
        Write(Path.Combine(store.AttachmentsDirectory, "AAAAAAAA-BBBB-4CCC-8DDD-EEEEEEEEEEEE.bin"), AttachmentFile);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, store.LoadAttachment(id, key));

        _ = Directory.CreateDirectory(store.CustomerFilesDirectory);
        Write(Path.Combine(store.CustomerFilesDirectory, "AAAAAAAA-BBBB-4CCC-8DDD-EEEEEEEEEEEE.bin"), AttachmentFile);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, store.LoadCustomerFile(id, key));

        var other = Guid.NewGuid();
        store.SaveAttachment([9, 8, 7], other, key);
        Assert.True(File.Exists(Path.Combine(store.AttachmentsDirectory, other.ToString("D").ToUpperInvariant() + ".bin")));
        store.SaveCustomerFile([9, 8, 7], other, key);
        Assert.True(File.Exists(Path.Combine(store.CustomerFilesDirectory, other.ToString("D").ToUpperInvariant() + ".bin")));
    }

    [Fact]
    public void WrongMagicIsNotAVaultFile()
    {
        using var key = Key();
        for (var index = 0; index < 3; index++)
        {
            for (var bit = 0; bit < 8; bit++)
            {
                var blob = (byte[])DocumentFile.Clone();
                blob[index] ^= (byte)(1 << bit);
                Assert.Equal(VaultStoreError.BadMagic, OpenError(blob, key));
            }
        }
        Assert.Equal(VaultStoreError.BadMagic, OpenError([.. "vlt"u8, .. DocumentFile[3..]], key));
        Assert.Equal(VaultStoreError.BadMagic, OpenError(new byte[64], key));
    }

    [Fact]
    public void AnUnknownVersionIsReportedWithItsNumber()
    {
        using var key = Key();
        foreach (var version in new byte[] { 0, 2, 3, 0x7f, 0xff })
        {
            var blob = (byte[])DocumentFile.Clone();
            blob[3] = version;
            var error = OpenError(blob, key);
            Assert.Equal(VaultStoreError.UnsupportedVersion(version), error);
            Assert.Equal(VaultStoreError.Case.UnsupportedVersion, error.Kind);
            Assert.Equal(version, error.Version);
        }
    }

    [Fact]
    public void AFileShorterThanTheEnvelopeIsTruncated()
    {
        using var key = Key();
        // Magic + version + nonce + tag is 32 bytes. Anything shorter is "too short", whatever it contains:
        // the length is checked before the magic, as in Swift.
        for (var length = 0; length < 32; length++)
        {
            Assert.Equal(VaultStoreError.TooShort, OpenError(DocumentFile[..length], key));
            Assert.Equal(VaultStoreError.TooShort, OpenError(new byte[length], key));
        }
        Assert.Equal(VaultStoreError.TooShort, OpenError(EmptyFile[..^1], key));
    }

    [Fact]
    public void ATruncatedNonceCiphertextOrTagDoesNotAuthenticate()
    {
        using var key = Key();
        // Every shorter length that still holds an envelope: the tag no longer fits the rest.
        for (var length = 32; length < DocumentFile.Length; length++)
        {
            Assert.Equal(VaultStoreError.AuthenticationFailed, OpenError(DocumentFile[..length], key));
        }
        for (var length = 32; length < AttachmentFile.Length; length++)
        {
            Assert.Equal(VaultStoreError.AuthenticationFailed, OpenError(AttachmentFile[..length], key));
        }
        // A missing byte at the front of the nonce, the ciphertext or the tag.
        foreach (var missing in new[] { 4, 15, 16, 200, DocumentFile.Length - 16, DocumentFile.Length - 1 })
        {
            byte[] blob = [.. DocumentFile[..missing], .. DocumentFile[(missing + 1)..]];
            Assert.Equal(VaultStoreError.AuthenticationFailed, OpenError(blob, key));
        }
    }

    [Fact]
    public void AnyFlippedBitAfterTheVersionDoesNotAuthenticate()
    {
        using var key = Key();
        foreach (var file in new[] { EmptyFile, AttachmentFile, DocumentFile })
        {
            for (var index = 4; index < file.Length; index++)
            {
                for (var bit = 0; bit < 8; bit++)
                {
                    var blob = (byte[])file.Clone();
                    blob[index] ^= (byte)(1 << bit);
                    Assert.Equal(VaultStoreError.AuthenticationFailed, OpenError(blob, key));
                }
            }
        }
    }

    [Fact]
    public void TrailingGarbageDoesNotAuthenticate()
    {
        using var key = Key();
        foreach (var file in new[] { EmptyFile, AttachmentFile, DocumentFile })
        {
            Assert.Equal(VaultStoreError.AuthenticationFailed, OpenError([.. file, 0], key));
            Assert.Equal(VaultStoreError.AuthenticationFailed, OpenError([.. file, .. new byte[16]], key));
            Assert.Equal(VaultStoreError.AuthenticationFailed, OpenError([.. file, .. file], key));
            Assert.Equal(VaultStoreError.AuthenticationFailed, OpenError([.. file, (byte)'\n'], key));
        }
    }

    [Fact]
    public void AWrongKeyOrAKeyOfTheWrongSizeDoesNotAuthenticate()
    {
        using var other = new SymmetricKey(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray());
        Assert.Equal(VaultStoreError.AuthenticationFailed, OpenError(DocumentFile, other));
        // CryptoKit refuses a key that is not 256 bits; Swift's catch-all reports that the same way.
        using var half = new SymmetricKey(Enumerable.Range(0, 16).Select(i => (byte)i).ToArray());
        Assert.Equal(VaultStoreError.AuthenticationFailed, OpenError(DocumentFile, half));
        using var empty = new SymmetricKey([]);
        Assert.Equal(VaultStoreError.AuthenticationFailed, OpenError(DocumentFile, empty));
    }

    [Fact]
    public void TheStoreReportsTheSameErrorsForFilesOnDisk()
    {
        using var folder = new TempDirectory();
        using var key = Key();
        var store = new VaultStore(folder.Path);

        void Expect(VaultStoreError expected, byte[] file)
        {
            foreach (var url in new[] { store.DocumentURL, store.HistoryURL, store.CustomersURL })
            {
                Write(url, file);
            }
            Assert.Equal(expected, Assert.Throws<VaultStoreError>(() => store.Load(key)));
            Assert.Equal(expected, Assert.Throws<VaultStoreError>(() => store.LoadHistory(key)));
            Assert.Equal(expected, Assert.Throws<VaultStoreError>(() => store.LoadCustomers(key)));
        }

        Expect(VaultStoreError.TooShort, []);
        Expect(VaultStoreError.TooShort, DocumentFile[..31]);
        Expect(VaultStoreError.BadMagic, [(byte)'X', .. DocumentFile[1..]]);
        Expect(VaultStoreError.UnsupportedVersion(2), [.. DocumentFile[..3], 2, .. DocumentFile[4..]]);
        Expect(VaultStoreError.AuthenticationFailed, DocumentFile[..^1]);
        Expect(VaultStoreError.AuthenticationFailed, [.. DocumentFile, 0]);
        var flipped = (byte[])DocumentFile.Clone();
        flipped[100] ^= 0x10;
        Expect(VaultStoreError.AuthenticationFailed, flipped);
    }

    [Fact]
    public void ErrorsCompareAndReadAsInSwift()
    {
        Assert.Equal(VaultStoreError.BadMagic, VaultStoreError.BadMagic);
        Assert.NotEqual(VaultStoreError.BadMagic, VaultStoreError.TooShort);
        Assert.NotEqual(VaultStoreError.UnsupportedVersion(2), VaultStoreError.UnsupportedVersion(3));
        Assert.True(VaultStoreError.UnsupportedVersion(2) == VaultStoreError.UnsupportedVersion(2));
        Assert.Equal("This is not a Vault file.", VaultStoreError.BadMagic.Message);
        Assert.Equal("The Vault file is truncated.", VaultStoreError.TooShort.Message);
        Assert.Equal("The Vault file could not be decrypted. Wrong key or the file was altered.", VaultStoreError.AuthenticationFailed.Message);
        Assert.Equal("Vault file version 7 is not supported.", VaultStoreError.UnsupportedVersion(7).Message);
        Assert.Equal("Vault could not verify the encrypted file after writing it. The save was not accepted.", VaultStoreError.WriteVerificationFailed.Message);
        Assert.StartsWith("Vault could not complete the save or confirm restoration of the previous file.", VaultStoreError.WriteRecoveryFailed.Message, StringComparison.Ordinal);
        Assert.Equal(VaultStorageError.MissingKey, VaultStorageError.MissingKey);
        Assert.NotEqual(VaultStorageError.MissingKey, VaultStorageError.MissingDocument);
        foreach (var error in new[] { VaultStorageError.MissingKey, VaultStorageError.MissingDocument, VaultStorageError.InvalidKey, VaultStorageError.KeyNotSaved })
        {
            Assert.DoesNotContain("Keychain", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Windows Credential Manager", error.Message, StringComparison.Ordinal);
        }
    }
}
