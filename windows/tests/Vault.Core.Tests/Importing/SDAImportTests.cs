using System.Security.Cryptography;
using System.Text;
using Vault.Core;

namespace Vault.Core.Tests;

/// <summary>
/// All data here is invented. The tests build an SDA-style store in a temp
/// folder with the same PBKDF2 + AES-CBC scheme and read it back.
/// Port of Tests/VaultCoreTests/SDAImportTests.swift.
/// </summary>
public sealed class SDAImportTests : IDisposable
{
    private const string SampleMaFile = """
        {"shared_secret":"AAECAwQFBgcICQoLDA0ODxAREhMU","serial_number":"1234567890","revocation_code":"R12345",
         "uri":"otpauth://totp/Steam:harbor01?secret=AAAA&issuer=Steam","server_time":1700000000,
         "account_name":"harbor01","token_gid":"abc","identity_secret":"FBQTEhEQDw4NDAsKCQgHBgUEAwIBAA=",
         "secret_1":"x","status":1,"device_id":"android:ca748b58-133d-73d0-adcd-109baa02c0fa","fully_enrolled":true,
         "Session":{"SteamID":76561198000000001}}
        """;

    /// <summary>Swift makes each store under the temporary folder and removes it in a <c>defer</c>; this one temp folder per test does both.</summary>
    private readonly TempDirectory temp = new();

    public void Dispose() => temp.Dispose();

    private string NewFolder()
    {
        var dir = temp.File("vault-sda-" + Guid.NewGuid().ToString("D").ToUpperInvariant());
        Directory.CreateDirectory(dir);
        return dir;
    }

    private string MakeStore(bool encrypted, string passkey = "hunter2")
    {
        var dir = NewFolder();
        var plain = Encoding.UTF8.GetBytes(SampleMaFile);
        var entry = new SDAManifest.Entry("76561198000000001.maFile", steamID: "76561198000000001");
        if (encrypted)
        {
            var salt = RandomNumberGenerator.GetBytes(8);
            var iv = RandomNumberGenerator.GetBytes(16);
            var ct = SDACrypto.Encrypt(plain, passkey, salt, iv);
            entry = entry with { EncryptionSalt = Convert.ToBase64String(salt), EncryptionIV = Convert.ToBase64String(iv) };
            File.WriteAllBytes(Path.Join(dir, entry.Filename), Encoding.UTF8.GetBytes(Convert.ToBase64String(ct)));
        }
        else
        {
            File.WriteAllBytes(Path.Join(dir, entry.Filename), plain);
        }
        var manifest = new SDAManifest(encrypted, [entry]);
        File.WriteAllBytes(Path.Join(dir, "manifest.json"), VaultJson.Encode(manifest));
        return dir;
    }

    [Fact]
    public void TestDeriveKeyIsDeterministicAnd32Bytes()
    {
        byte[] salt = [1, 2, 3, 4, 5, 6, 7, 8];
        var a = SDACrypto.DeriveKey("pass", salt);
        var b = SDACrypto.DeriveKey("pass", salt);
        Assert.Equal(a, b);
        Assert.Equal(32, a.Length);
        Assert.NotEqual(a, SDACrypto.DeriveKey("pass2", salt));
    }

    [Fact]
    public void TestEncryptDecryptRoundTrip()
    {
        byte[] salt = [.. Enumerable.Repeat((byte)7, 8)], iv = [.. Enumerable.Repeat((byte)9, 16)];
        var ct = SDACrypto.Encrypt(Encoding.UTF8.GetBytes("hello sda"), "k", salt, iv);
        Assert.Equal(16, ct.Length); // one padded block
        var pt = SDACrypto.Decrypt(ct, "k", salt, iv);
        Assert.Equal("hello sda", Encoding.UTF8.GetString(pt));
    }

    [Fact]
    public void TestManifestParsesNumericAndStringSteamID()
    {
        const string json = """
            {"encrypted":true,"first_run":false,"entries":[
              {"encryption_iv":"aXY=","encryption_salt":"c2FsdA==","filename":"a.maFile","steamid":76561198000000001},
              {"encryption_iv":null,"encryption_salt":null,"filename":"b.maFile","steamid":"76561198000000002"}]}
            """;
        var m = SDAManifest.Parse(Encoding.UTF8.GetBytes(json));
        Assert.True(m.Encrypted);
        Assert.Equal(new string?[] { "76561198000000001", "76561198000000002" }, m.Entries.Select(e => e.SteamID));
        Assert.Equal("aXY=", m.Entries[0].EncryptionIV);
        Assert.Null(m.Entries[1].EncryptionSalt);
    }

    [Fact]
    public void TestPlainStoreReads()
    {
        var dir = MakeStore(encrypted: false);
        var store = new SDAStore(dir);
        Assert.False(store.IsEncrypted);
        Assert.Equal(1, store.Count);
        var data = store.MaFileData(store.Manifest.Entries[0], passkey: null);
        var ma = MaFile.Parse(data);
        Assert.Equal("harbor01", ma.AccountName);
        Assert.Equal("76561198000000001", ma.SteamID);
    }

    [Fact]
    public void TestEncryptedStoreReadsWithPasskey()
    {
        var dir = MakeStore(encrypted: true, passkey: "correct horse");
        var store = new SDAStore(dir);
        Assert.True(store.IsEncrypted);
        Assert.True(store.Verify("correct horse"));
        Assert.False(store.Verify("battery staple"));
        var data = store.MaFileData(store.Manifest.Entries[0], passkey: "correct horse");
        Assert.Equal("AAECAwQFBgcICQoLDA0ODxAREhMU", MaFile.Parse(data).SharedSecret);
        Assert.Equal(SDAImportError.WrongPasskey, Assert.Throws<SDAImportError>(() => store.MaFileData(store.Manifest.Entries[0], passkey: "nope")));
    }

    [Fact]
    public void TestFolderWithoutManifestIsAccepted()
    {
        var dir = NewFolder();
        File.WriteAllBytes(Path.Join(dir, "x.maFile"), Encoding.UTF8.GetBytes(SampleMaFile));
        File.WriteAllBytes(Path.Join(dir, "notes.txt"), Encoding.UTF8.GetBytes("junk"));
        var store = new SDAStore(dir);
        Assert.False(store.IsEncrypted);
        Assert.Equal(new[] { "x.maFile" }, store.Manifest.Entries.Select(e => e.Filename));
    }

    [Fact]
    public void TestMissingFolderThrows()
    {
        // Swift uses "/nonexistent/vault-sda-test"; a missing folder inside the test's own temp folder is the same case.
        Assert.Equal(SDAImportError.FolderNotFound, Assert.Throws<SDAImportError>(() => new SDAStore(Path.Join(temp.Path, "nonexistent", "vault-sda-test"))));
    }

    // MARK: Windows additions: stores as SDA for Windows writes them, and every reported failure.

    [Fact]
    public void TestDeriveKeyMatchesIndependentPbkdf2Vector()
    {
        // Python: hashlib.pbkdf2_hmac('sha1', b'pass', bytes([1,2,3,4,5,6,7,8]), 50000, 32).hex()
        Assert.Equal("3d937c0bd065793c279b137baf18466442709f7f2793e481fcc201e87c41afa8",
            Convert.ToHexStringLower(SDACrypto.DeriveKey("pass", [1, 2, 3, 4, 5, 6, 7, 8])));
    }

    /// <summary>The shape SDA for Windows writes (Newtonsoft, extra settings keys, CRLF).</summary>
    private const string WindowsManifest = "{\r\n  \"encrypted\": false,\r\n  \"first_run\": false,\r\n  \"entries\": [\r\n    {\r\n      \"encryption_iv\": null,\r\n"
        + "      \"encryption_salt\": null,\r\n      \"filename\": \"76561198000000001.maFile\",\r\n      \"steamid\": 76561198000000001\r\n    }\r\n  ],\r\n"
        + "  \"periodic_checking\": false,\r\n  \"periodic_checking_interval\": 5,\r\n  \"auto_confirm_market_transactions\": false\r\n}\r\n";

    /// <summary>
    /// <paramref name="text"/> as Windows tools save it with a byte-order mark: UTF-8 (old Notepad, PowerShell 5.1's
    /// <c>-Encoding UTF8</c>), UTF-16 LE (Notepad's "Unicode", PowerShell 5.1's <c>&gt;</c>) and UTF-16 BE.
    /// </summary>
    private static IEnumerable<(string Name, byte[] Bytes)> MarkedEncodings(string text)
    {
        Encoding[] encodings = [new UTF8Encoding(true), new UnicodeEncoding(bigEndian: false, byteOrderMark: true), new UnicodeEncoding(bigEndian: true, byteOrderMark: true)];
        foreach (var encoding in encodings) yield return (encoding.WebName, [.. encoding.GetPreamble(), .. encoding.GetBytes(text)]);
    }

    [Fact]
    public void TestWindowsManifestWithByteOrderMarkAndCrlfParses()
    {
        // Saved by an editor with a BOM and CRLF.
        var m = SDAManifest.Parse([0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(WindowsManifest)]);
        Assert.False(m.Encrypted);
        var entry = Assert.Single(m.Entries);
        Assert.Equal(new SDAManifest.Entry("76561198000000001.maFile", "76561198000000001"), entry);
    }

    [Fact]
    public void TestMarkedAndUtf16ManifestsMatchPlainUtf8()
    {
        // VaultJson reads these as Foundation does; nothing in this package converts the manifest.
        var expected = SDAManifest.Parse(Encoding.UTF8.GetBytes(WindowsManifest));
        Assert.Equal(new SDAManifest(false, [new SDAManifest.Entry("76561198000000001.maFile", "76561198000000001")]), expected);
        foreach (var (name, bytes) in MarkedEncodings(WindowsManifest))
        {
            Assert.True(expected == SDAManifest.Parse(bytes), name);
        }
        // A UTF-16 manifest that is only a mark, or has an unpaired surrogate, is a bad manifest, not a crash.
        foreach (var bad in new byte[][] { [0xFF, 0xFE], [0xFE, 0xFF], [0xFF, 0xFE, (byte)'{', 0x00, 0x00, 0xD8, (byte)'}', 0x00], [0xFF, 0xFE, (byte)'{'] })
        {
            Assert.Equal(SDAImportError.BadManifest, Assert.Throws<SDAImportError>(() => SDAManifest.Parse(bad)));
        }
    }

    [Fact]
    public void TestMarkedAndUtf16PlainStoreReadsAsUtf8WithoutMark()
    {
        // Swift returns a plain maFile's bytes as they are, mark and UTF-16 included.
        foreach (var (name, manifestBytes) in MarkedEncodings(WindowsManifest))
        {
            foreach (var (maFileName, maFileBytes) in MarkedEncodings(SampleMaFile))
            {
                var dir = NewFolder();
                File.WriteAllBytes(Path.Join(dir, "manifest.json"), manifestBytes);
                File.WriteAllBytes(Path.Join(dir, "76561198000000001.maFile"), maFileBytes);
                var store = new SDAStore(dir);
                Assert.False(store.IsEncrypted);
                var data = store.MaFileData(store.Manifest.Entries[0], passkey: null);
                Assert.True(Encoding.UTF8.GetBytes(SampleMaFile).SequenceEqual(data), $"manifest {name}, maFile {maFileName}");
                Assert.Equal("harbor01", MaFile.Parse(data).AccountName);
            }
        }
    }

    [Fact]
    public void TestMarkedAndUtf16EncryptedMaFilesDecrypt()
    {
        // Swift keeps a mark as U+FEFF, which is not whitespace, so its base64 does not decode: `.corrupt`.
        var dir = MakeStore(encrypted: true);
        var file = Path.Join(dir, "76561198000000001.maFile");
        var base64 = File.ReadAllText(file);
        var store = new SDAStore(dir);
        var expected = store.MaFileData(store.Manifest.Entries[0], "hunter2");
        Assert.True(Encoding.UTF8.GetBytes(SampleMaFile).SequenceEqual(expected));
        foreach (var text in new[] { base64, base64 + "\r\n" })
        {
            foreach (var (name, bytes) in MarkedEncodings(text))
            {
                File.WriteAllBytes(file, bytes);
                Assert.True(expected.SequenceEqual(store.MaFileData(store.Manifest.Entries[0], "hunter2")), name);
                Assert.True(store.Verify("hunter2"), name);
                Assert.False(store.Verify("battery staple"), name);
            }
        }
        // A UTF-16 mark in front of bytes that are not UTF-16 leaves them as they are: not UTF-8, so `.corrupt`.
        File.WriteAllBytes(file, [0xFF, 0xFE, .. Encoding.UTF8.GetBytes(base64), (byte)'\n']);
        Assert.Equal(SDAImportError.Corrupt("76561198000000001.maFile"), Assert.Throws<SDAImportError>(() => store.MaFileData(store.Manifest.Entries[0], "hunter2")));
    }

    [Fact]
    public void TestManifestDefaultsAndBadManifest()
    {
        Assert.Equal(new SDAManifest(false, []), SDAManifest.Parse(Encoding.UTF8.GetBytes("{}")));
        Assert.Equal(new SDAManifest(false, []), SDAManifest.Parse(Encoding.UTF8.GetBytes("{\"encrypted\":null,\"entries\":null}")));
        foreach (var bad in new[] { "", "[]", "{\"encrypted\":\"yes\"}", "{\"entries\":[{\"steamid\":1}]}", "{\"entries\":[{\"filename\":\"a\",\"encryption_iv\":5}]}", "not json" })
        {
            Assert.Equal(SDAImportError.BadManifest, Assert.Throws<SDAImportError>(() => SDAManifest.Parse(Encoding.UTF8.GetBytes(bad))));
        }
        // A steamid of any other type is dropped, as `try?` does.
        Assert.Null(SDAManifest.Parse(Encoding.UTF8.GetBytes("{\"entries\":[{\"filename\":\"a\",\"steamid\":true}]}")).Entries[0].SteamID);
    }

    [Fact]
    public void TestEntryEncodesNumericSteamIDAsNumber()
    {
        Assert.Equal("{\"filename\":\"a.maFile\",\"steamid\":76561198000000001}", VaultJson.EncodeToString(new SDAManifest.Entry("a.maFile", "76561198000000001")));
        Assert.Equal("{\"filename\":\"a.maFile\",\"steamid\":\"x1\",\"encryption_iv\":\"aXY=\",\"encryption_salt\":\"c2FsdA==\"}",
            VaultJson.EncodeToString(new SDAManifest.Entry("a.maFile", "x1", "aXY=", "c2FsdA==")));
        Assert.Equal("{\"filename\":\"a.maFile\"}", VaultJson.EncodeToString(new SDAManifest.Entry("a.maFile")));
    }

    [Fact]
    public void TestEncryptedMaFileWithTrailingCrlfDecrypts()
    {
        var dir = MakeStore(encrypted: true);
        var file = Path.Join(dir, "76561198000000001.maFile");
        File.WriteAllText(file, File.ReadAllText(file) + "\r\n", new UTF8Encoding(false));
        var store = new SDAStore(dir);
        Assert.Equal("harbor01", MaFile.Parse(store.MaFileData(store.Manifest.Entries[0], "hunter2")).AccountName);
    }

    [Fact]
    public void TestManifestFileNameMatchesDiskIgnoringCase()
    {
        var dir = MakeStore(encrypted: false);
        File.Move(Path.Join(dir, "76561198000000001.maFile"), Path.Join(dir, "76561198000000001.MAFILE"));
        var store = new SDAStore(dir);
        Assert.Equal("harbor01", MaFile.Parse(store.MaFileData(store.Manifest.Entries[0], null)).AccountName);
    }

    [Fact]
    public void TestFolderWithoutManifestMatchesExtensionIgnoringCaseAndSortsOrdinally()
    {
        var dir = NewFolder();
        foreach (var name in new[] { "b.MAFILE", "a.maFile", "C.mafile", ".maFile", "notes.txt", "maFile" })
        {
            File.WriteAllBytes(Path.Join(dir, name), Encoding.UTF8.GetBytes(SampleMaFile));
        }
        Directory.CreateDirectory(Path.Join(dir, "d.maFile"));
        var store = new SDAStore(dir);
        Assert.Equal(new[] { "C.mafile", "a.maFile", "b.MAFILE", "d.maFile" }, store.Manifest.Entries.Select(e => e.Filename));
        // A folder that looks like a maFile is listed, as in Swift, and cannot be read.
        Assert.Equal(SDAImportError.MissingFile("d.maFile"), Assert.Throws<SDAImportError>(() => store.MaFileData(store.Manifest.Entries[3], null)));
    }

    [Fact]
    public void TestEachFailureHasItsError()
    {
        var dir = MakeStore(encrypted: true);
        var store = new SDAStore(dir);
        var entry = store.Manifest.Entries[0];
        Assert.Equal(SDAImportError.MissingFile("gone.maFile"), Assert.Throws<SDAImportError>(() => store.MaFileData(entry with { Filename = "gone.maFile" }, "hunter2")));
        Assert.Equal(SDAImportError.NotEncryptedEntry(entry.Filename), Assert.Throws<SDAImportError>(() => store.MaFileData(entry with { EncryptionIV = null }, "hunter2")));
        Assert.Equal(SDAImportError.NotEncryptedEntry(entry.Filename), Assert.Throws<SDAImportError>(() => store.MaFileData(entry with { EncryptionSalt = "not base64!" }, "hunter2")));
        // A decodable IV of the wrong length fails in the cipher, which reports a wrong passkey.
        Assert.Equal(SDAImportError.WrongPasskey, Assert.Throws<SDAImportError>(() => store.MaFileData(entry with { EncryptionIV = "aXY=" }, "hunter2")));
        Assert.Equal(SDAImportError.WrongPasskey, Assert.Throws<SDAImportError>(() => store.MaFileData(entry, null)));
        File.WriteAllText(Path.Join(dir, entry.Filename), "%%%");
        Assert.Equal(SDAImportError.Corrupt(entry.Filename), Assert.Throws<SDAImportError>(() => store.MaFileData(entry, "hunter2")));
        // A ciphertext that is not a whole number of blocks.
        File.WriteAllText(Path.Join(dir, entry.Filename), "AAAA");
        Assert.Equal(SDAImportError.WrongPasskey, Assert.Throws<SDAImportError>(() => store.MaFileData(entry, "hunter2")));
        File.WriteAllText(Path.Join(dir, "manifest.json"), "{\"encrypted\":");
        Assert.Equal(SDAImportError.BadManifest, Assert.Throws<SDAImportError>(() => new SDAStore(dir)));
    }

    [Fact]
    public void TestDecryptedTextMustBeJson()
    {
        // Right passkey, but the plaintext is not JSON: indistinguishable from a wrong passkey, as in Swift.
        var dir = MakeStore(encrypted: true);
        var store = new SDAStore(dir);
        var entry = store.Manifest.Entries[0];
        var ct = SDACrypto.Encrypt(Encoding.UTF8.GetBytes("not json"), "hunter2", Convert.FromBase64String(entry.EncryptionSalt!), Convert.FromBase64String(entry.EncryptionIV!));
        File.WriteAllText(Path.Join(dir, entry.Filename), Convert.ToBase64String(ct));
        Assert.Equal(SDAImportError.WrongPasskey, Assert.Throws<SDAImportError>(() => store.MaFileData(entry, "hunter2")));
    }

    [Fact]
    public void TestVerifyWithoutEncryptionOrEntriesIsTrue()
    {
        Assert.True(new SDAStore(MakeStore(encrypted: false)).Verify("anything"));
        var empty = NewFolder();
        File.WriteAllText(Path.Join(empty, "manifest.json"), "{\"encrypted\":true,\"entries\":[]}");
        var store = new SDAStore(empty);
        Assert.True(store.IsEncrypted);
        Assert.Equal(0, store.Count);
        Assert.True(store.Verify("anything"));
    }

    [Fact]
    public void TestErrorMessages()
    {
        Assert.Equal("No SDA maFiles folder was found.", SDAImportError.FolderNotFound.Message);
        Assert.Equal("manifest.json could not be read.", SDAImportError.BadManifest.Message);
        Assert.Equal("a.maFile is listed in the manifest but missing.", SDAImportError.MissingFile("a.maFile").Message);
        Assert.Equal("a.maFile has no encryption salt or IV in the manifest.", SDAImportError.NotEncryptedEntry("a.maFile").Message);
        Assert.Equal("Wrong passkey.", SDAImportError.WrongPasskey.Message);
        Assert.Equal("a.maFile could not be decrypted.", SDAImportError.Corrupt("a.maFile").Message);
        Assert.NotEqual(SDAImportError.Corrupt("a"), SDAImportError.Corrupt("b"));
    }

    [Fact]
    public void TestExistsAndDefaultDirectorySearch()
    {
        var desktop = NewFolder();
        var downloads = NewFolder();
        var documents = NewFolder();
        string[] roots = [desktop, downloads, documents];
        // Nothing anywhere: the first root's maFiles, which does not exist.
        Assert.Equal(Path.Join(desktop, "maFiles"), SDAStore.FindDefaultDirectory(roots));
        Assert.False(SDAStore.Exists(SDAStore.FindDefaultDirectory(roots)));
        // An unpacked SDA one level down in Downloads.
        var unpacked = Path.Join(downloads, "Steam Desktop Authenticator 1.0.15", "maFiles");
        Directory.CreateDirectory(unpacked);
        Assert.False(SDAStore.Exists(unpacked));
        File.WriteAllText(Path.Join(unpacked, "manifest.json"), "{}");
        Assert.True(SDAStore.Exists(unpacked));
        Assert.Equal(unpacked, SDAStore.FindDefaultDirectory(roots));
        // An earlier root wins, and maFiles directly inside a root wins over its subfolders.
        var onDesktop = Path.Join(desktop, "B", "maFiles");
        Directory.CreateDirectory(onDesktop);
        File.WriteAllText(Path.Join(onDesktop, "manifest.json"), "{}");
        var first = Path.Join(desktop, "A", "maFiles");
        Directory.CreateDirectory(first);
        File.WriteAllText(Path.Join(first, "manifest.json"), "{}");
        Assert.Equal(first, SDAStore.FindDefaultDirectory(roots));
        var direct = Path.Join(desktop, "maFiles");
        Directory.CreateDirectory(direct);
        File.WriteAllText(Path.Join(direct, "manifest.json"), "{}");
        Assert.Equal(direct, SDAStore.FindDefaultDirectory(roots));
        // A missing root is skipped.
        Assert.Equal(unpacked, SDAStore.FindDefaultDirectory([Path.Join(desktop, "missing"), downloads]));
    }

    [Fact]
    public void TestDefaultSearchRootsAreTheUsersKnownFolders()
    {
        var roots = SDAStore.DefaultSearchRoots();
        Assert.Equal(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), roots[0]);
        Assert.Contains(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), roots);
        Assert.Equal(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), roots[^1]);
        Assert.InRange(roots.Count, 3, 4);
        Assert.Equal(roots.Count, roots.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }
}
