using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Vault.Core;

namespace Vault.Core.Tests;

/// <summary>Invented accounts in the shapes sellers actually use. Port of Tests/VaultCoreTests/AccountImporterTests.swift.</summary>
public sealed class AccountImporterTests
{
    private const string Shared = "AAECAwQFBgcICQoLDA0ODxAREhMU";
    private const string Identity = "FBMSERAPDg0MCwoJCAcGBQQDAgEA";

    [Fact]
    public void TestCombineLine()
    {
        var acc = AccountImporter.ParseCombineLine($"harbor01:Pa:ss:word:::{Shared}:::{Identity}");
        Assert.NotNull(acc);
        Assert.Equal("harbor01", acc.Login);
        Assert.Equal("Pa:ss:word", acc.Password);
        Assert.Equal(Shared, acc.SharedSecret);
        Assert.Equal(Identity, acc.IdentitySecret);
        Assert.Null(acc.SteamID);
    }

    [Fact]
    public void TestAuthLineWithSteamIDAndTradeURL()
    {
        var line = $"harbor01:pw:::{Shared}:::{Identity}::::::76561198000000001::::::https://steamcommunity.com/tradeoffer/new/?partner=1&token=abc";
        var acc = AccountImporter.ParseCombineLine(line);
        Assert.NotNull(acc);
        Assert.Equal("76561198000000001", acc.SteamID);
        Assert.Equal("Trade URL", acc.Fields.First?.Label);
        Assert.True(acc.Fields.First?.Value.StartsWith("https://steamcommunity.com/tradeoffer", StringComparison.Ordinal) ?? false);
    }

    [Fact]
    public void TestSellerSheet()
    {
        var sheet = $"""
            >>>>>>>>>>>> SOMESHOP.MARKET <<<<<<<<<<<<

            <Username>: harbor01
            <Password>: Sw0rdfish!
            api key : 0123456789ABCDEF0123456789ABCDEF
            <SteamID>: 76561198000000001
            <Profile>: https://steamcommunity.com/profiles/76561198000000001
            <TradeOffer>: https://steamcommunity.com/tradeoffer/new/?partner=1&token=abc
            <Country>: PL

            <R-Code>: R12345
            <Steam Code>: null
            <Phone Number>: null
            <Shared Secret>: {Shared}
            <Identity Secret>: {Identity}
            <Steam Combine>: harbor01:Sw0rdfish!:::{Shared}:::{Identity}
            <Card>: 4111 1111 1111 1111 12/29 123

                        >>> Mail <<<

            <Email>: harbor01@example.com
            <Password>: mailpass
            <Personal Data>: Sam Harbor | 1.1.1990 | PL

                        >>> FAQ <<<

            ! Please change the password before use !
            Link to SteamDesktopAuthenticator: https://github.com/Jessecar96/SteamDesktopAuthenticator/releases
            Наш бот по продаже аккаунтов:
            https://t.me/somebot
            """;
        var accounts = AccountImporter.ParseText(sheet, "harbor01.txt");
        Assert.Single(accounts);
        var a = accounts[0];
        Assert.Equal("harbor01", a.Login);
        Assert.Equal("Sw0rdfish!", a.Password);
        Assert.Equal("76561198000000001", a.SteamID);
        Assert.Equal(Shared, a.SharedSecret);
        Assert.Equal(Identity, a.IdentitySecret);
        Assert.Equal("R12345", a.RevocationCode);
        var labels = a.Fields.Select(f => f.Label).ToList();
        Assert.Equal(new[] { "API key", "Profile", "Trade URL", "Country", "Card", "Email", "Email password", "Personal data" }, labels);
        Assert.Equal("mailpass", a.Fields.FirstOrDefault(f => f.Label == "Email password")?.Value);
        Assert.Equal(FieldKind.Secret, a.Fields.FirstOrDefault(f => f.Label == "Card")?.Kind);
        Assert.Equal(FieldKind.Secret, a.Fields.FirstOrDefault(f => f.Label == "API key")?.Kind);
        Assert.Equal(FieldKind.Text, a.Fields.FirstOrDefault(f => f.Label == "Email")?.Kind);
        Assert.DoesNotContain(labels, label => label.Contains("SteamDesktopAuthenticator", StringComparison.Ordinal));
        Assert.DoesNotContain("Steam Code", labels);
    }

    [Fact]
    public void TestMaFileAndSheetMerge()
    {
        var ma = $$$"""
            {"shared_secret":"{{{Shared}}}","identity_secret":"{{{Identity}}}","account_name":"harbor01","revocation_code":"R12345",
             "device_id":"android:ca748b58-133d-73d0-adcd-109baa02c0fa","Session":{"SteamID":76561198000000001}}
            """;
        var fromMa = AccountImporter.Parse(Encoding.UTF8.GetBytes(ma), "harbor01.maFile");
        var fromTxt = AccountImporter.ParseText("Login: harbor01\nPassword: pw\nEmail: a@b.c", "info.txt");
        var merged = AccountImporter.Merge([.. fromMa, .. fromTxt]);
        Assert.Single(merged);
        Assert.Equal("pw", merged[0].Password);
        Assert.Equal("android:ca748b58-133d-73d0-adcd-109baa02c0fa", merged[0].DeviceID);
        Assert.NotNull(merged[0].MaFileJSON);
        Assert.Equal(new[] { "harbor01.maFile", "info.txt" }, merged[0].Sources.Order(StringComparer.Ordinal));
        Assert.NotNull(merged[0].GuardSecrets);
    }

    [Fact]
    public void TestMultipleAccountsInOneFile()
    {
        var text = $"""
            a1:p1:::{Shared}:::{Identity}
            a2:p2:::{Shared}:::{Identity}

            Username: a3
            Password: p3
            Username: a4
            Password: p4
            """;
        var accounts = AccountImporter.ParseText(text, "list.txt");
        Assert.Equal(new[] { "a1", "a2", "a3", "a4" }, accounts.Select(a => a.Login));
        Assert.Equal("p4", accounts[3].Password);
    }

    [Fact]
    public void TestPasswordsBeforeLoginsStayWithTheNextAccount()
    {
        var accounts = AccountImporter.ParseText("Password: pa\nLogin: a\nPassword: pb\nLogin: b", "list.txt");
        Assert.Equal(new[] { "a", "b" }, accounts.Select(a => a.Login));
        Assert.Equal(new string?[] { "pa", "pb" }, accounts.Select(a => a.Password));
        Assert.DoesNotContain(accounts.SelectMany(a => a.Fields), f => f.Label == "Password (extra)");
    }

    [Fact]
    public void TestNicknameIsAFieldAndDoesNotStartAnotherAccount()
    {
        var accounts = AccountImporter.ParseText("Login: alice\nNickname: Alice The Great\nPassword: s\nSteamID: 76561198000000001", "alice.txt");
        Assert.Single(accounts);
        var alice = accounts.FirstOrDefault();
        Assert.NotNull(alice);
        Assert.Equal("alice", alice.Login);
        Assert.Equal("s", alice.Password);
        Assert.Equal("76561198000000001", alice.SteamID);
        Assert.Equal("Alice The Great", alice.Fields.FirstOrDefault(f => f.Label == "Nickname")?.Value);
    }

    [Fact]
    public void TestMailPasswordStillBelongsToCurrentAccount()
    {
        var accounts = AccountImporter.ParseText("Login: alice\nPassword: s\n>>> Mail <<<\nEmail: alice@example.com\nPassword: mailpass", "alice.txt");
        Assert.Single(accounts);
        var alice = accounts.FirstOrDefault();
        Assert.NotNull(alice);
        Assert.Equal("s", alice.Password);
        Assert.Equal("mailpass", alice.Fields.FirstOrDefault(f => f.Label == "Email password")?.Value);
    }

    [Fact]
    public void TestLoneValueAndNoise()
    {
        Assert.Equal("2MRAX-4Z6WX-FGPHX", AccountImporter.LoneValue(Encoding.UTF8.GetBytes("2MRAX-4Z6WX-FGPHX\n")));
        Assert.Null(AccountImporter.LoneValue(Encoding.UTF8.GetBytes("line one\nline two")));
        Assert.Null(AccountImporter.LoneValue(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x00, 0xFF }));
        Assert.Empty(AccountImporter.ParseText("just some prose without structure\nsecond line", "x.txt"));
    }

    // MARK: Windows additions. Line endings, byte-order marks and encodings that Windows files carry. Line endings
    // behave as in Swift. Byte-order marks and UTF-16 are a deliberate Windows difference from Swift (see the top
    // of AccountImporter.cs): a marked UTF-8 file and a UTF-16 file with a mark give exactly what the same text
    // saved as plain UTF-8 gives.

    private static readonly UnicodeEncoding Utf16LE = new(bigEndian: false, byteOrderMark: true);
    private static readonly UnicodeEncoding Utf16BE = new(bigEndian: true, byteOrderMark: true);

    /// <summary>
    /// <paramref name="text"/> as Windows tools save it with a byte-order mark: UTF-8 (old Notepad, PowerShell 5.1's
    /// <c>-Encoding UTF8</c>), UTF-16 LE (Notepad's "Unicode", PowerShell 5.1's <c>&gt;</c>) and UTF-16 BE.
    /// </summary>
    private static IEnumerable<(string Name, byte[] Bytes)> MarkedEncodings(string text)
    {
        yield return ("UTF-8 with mark", [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(text)]);
        yield return ("UTF-16 LE", [.. Utf16LE.GetPreamble(), .. Utf16LE.GetBytes(text)]);
        yield return ("UTF-16 BE", [.. Utf16BE.GetPreamble(), .. Utf16BE.GetBytes(text)]);
    }

    /// <summary>Field ids are new on every parse; everything else must be equal.</summary>
    private static List<ImportedAccount> WithoutFieldIds(IEnumerable<ImportedAccount> accounts) =>
        accounts.Select(a => a with { Fields = a.Fields.Map(f => f with { Id = Guid.Empty }) }).ToList();

    /// <summary>Parses <paramref name="text"/> as plain UTF-8, checks that every marked encoding gives the same accounts, and returns them.</summary>
    private static List<ImportedAccount> AssertParsesLikePlainUtf8(string text, string filename)
    {
        var expected = AccountImporter.Parse(Encoding.UTF8.GetBytes(text), filename);
        foreach (var (name, bytes) in MarkedEncodings(text))
        {
            var actual = AccountImporter.Parse(bytes, filename);
            Assert.True(WithoutFieldIds(expected).SequenceEqual(WithoutFieldIds(actual)), $"{name} parses differently from plain UTF-8");
        }
        return expected;
    }

    /// <summary>UTF-16 code units written as they are, so unpaired surrogates survive (an encoder would replace them).</summary>
    private static byte[] RawUtf16(string text, bool bigEndian)
    {
        var bytes = new byte[2 + text.Length * 2];
        if (bigEndian) BinaryPrimitives.WriteUInt16BigEndian(bytes, 0xFEFF);
        else BinaryPrimitives.WriteUInt16LittleEndian(bytes, 0xFEFF);
        for (var i = 0; i < text.Length; i++)
        {
            var unit = bytes.AsSpan(2 + i * 2, 2);
            if (bigEndian) BinaryPrimitives.WriteUInt16BigEndian(unit, text[i]);
            else BinaryPrimitives.WriteUInt16LittleEndian(unit, text[i]);
        }
        return bytes;
    }

    /// <summary>Bytes that look random but are the same on every run (SHA-256 of a counter).</summary>
    private static byte[] NoiseBytes(int count, int seed)
    {
        var output = new byte[count];
        for (var block = 0; block * 32 < count; block++)
        {
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{seed}/{block}")));
            hash.AsSpan(0, Math.Min(32, count - block * 32)).CopyTo(output.AsSpan(block * 32));
        }
        return output;
    }

    [Fact]
    public void TestCrlfSheetLeavesNoCarriageReturnInValues()
    {
        var accounts = AccountImporter.Parse(Encoding.UTF8.GetBytes("Login: alice\r\nPassword: s3cret\r\nEmail: a@b.c\r\nPhone: 123\r\n"), "alice.txt");
        var alice = Assert.Single(accounts);
        Assert.Equal("alice", alice.Login);
        Assert.Equal("s3cret", alice.Password);
        Assert.Equal(new[] { "a@b.c", "123" }, alice.Fields.Select(f => f.Value));
        Assert.DoesNotContain(alice.Fields, f => f.Value.Contains('\r', StringComparison.Ordinal) || f.Label.Contains('\r', StringComparison.Ordinal));
    }

    [Fact]
    public void TestCrlfCombineLines()
    {
        var accounts = AccountImporter.ParseText($"a1:p1:::{Shared}:::{Identity}\r\na2:p2:::{Shared}:::{Identity}\r\n", "list.txt");
        Assert.Equal(new[] { "a1", "a2" }, accounts.Select(a => a.Login));
        Assert.Equal(new string?[] { "p1", "p2" }, accounts.Select(a => a.Password));
        Assert.All(accounts, a => Assert.Equal(Identity, a.IdentitySecret));
    }

    [Fact]
    public void TestLoneCarriageReturnAndOtherNewlinesEndLines()
    {
        foreach (var separator in new[] { "\r", "\n", "\r\n", "\u000B", "\u000C", "\u0085", "\u2028", "\u2029", "\n\r" })
        {
            var accounts = AccountImporter.ParseText($"Login: alice{separator}Password: s{separator}", "alice.txt");
            var alice = Assert.Single(accounts);
            Assert.Equal("alice", alice.Login);
            Assert.Equal("s", alice.Password);
        }
    }

    [Fact]
    public void TestSplitLinesSplitsEachNewlineCharacterOnItsOwn()
    {
        // `components(separatedBy: .newlines)` treats "\r\n" as two separators: an empty piece between them.
        Assert.Equal(new[] { "a", "", "b", "" }, AccountImporter.SplitLines("a\r\nb\r"));
    }

    [Fact]
    public void TestMarkedAndUtf16KeyValueSheetsMatchPlainUtf8()
    {
        var alice = Assert.Single(AssertParsesLikePlainUtf8("Login: alice\r\nPassword: p\u00E4\uD83D\uDE00ss\r\nEmail: a@b.c\r\n\u0421\u0442\u0440\u0430\u043D\u0430: \u041F\u043E\u043B\u044C\u0448\u0430\r\n", "alice.txt"));
        Assert.Equal("alice", alice.Login);
        Assert.Equal("p\u00E4\uD83D\uDE00ss", alice.Password);
        Assert.Equal(new[] { "Email", "\u0421\u0442\u0440\u0430\u043D\u0430" }, alice.Fields.Select(f => f.Label));
        var bob = Assert.Single(AssertParsesLikePlainUtf8("<Username>: bob\r\n<Password>: t\r\n", "bob.txt"));
        Assert.Equal("bob", bob.Login);
        Assert.Equal("t", bob.Password);
    }

    [Fact]
    public void TestMarkedAndUtf16CombineLinesMatchPlainUtf8()
    {
        // Swift (and this port before the Windows difference) put U+FEFF in front of the first login.
        var accounts = AssertParsesLikePlainUtf8($"a1:p1:::{Shared}:::{Identity}\r\na2:p2:::{Shared}:::{Identity}\r\n", "list.txt");
        Assert.Equal(new[] { "a1", "a2" }, accounts.Select(a => a.Login));
        Assert.All(accounts, a => Assert.Equal(Identity, a.IdentitySecret));
    }

    [Fact]
    public void TestMarkedAndUtf16LoneValuesMatchPlainUtf8()
    {
        // Swift kept U+FEFF in front of the code and rejected UTF-16 as binary.
        foreach (var text in new[] { "2MRAX-4Z6WX-FGPHX\r\n", "2MRAX-4Z6WX-FGPHX", "  \u043A\u043E\u0434-\u00E4\uD83D\uDE00  \n\n" })
        {
            var expected = AccountImporter.LoneValue(Encoding.UTF8.GetBytes(text));
            Assert.NotNull(expected);
            Assert.DoesNotContain("\uFEFF", expected, StringComparison.Ordinal);
            foreach (var (name, bytes) in MarkedEncodings(text))
            {
                Assert.True(expected == AccountImporter.LoneValue(bytes), $"{name}: {text}");
            }
        }
        Assert.Equal("2MRAX-4Z6WX-FGPHX", AccountImporter.LoneValue(MarkedEncodings("2MRAX-4Z6WX-FGPHX\r\n").Last().Bytes));
        foreach (var (_, bytes) in MarkedEncodings("line one\r\nline two\r\n")) Assert.Null(AccountImporter.LoneValue(bytes));
    }

    [Fact]
    public void TestMarkedAndUtf16FirstLineSectionMarkerAndUnknownLabelMatchPlainUtf8()
    {
        // Swift did not see a ">>> Mail <<<" first line after a mark, and kept U+FEFF in an unknown first label.
        var mail = Assert.Single(AssertParsesLikePlainUtf8(">>> Mail <<<\r\nLogin: alice\r\nPassword: s\r\n", "alice.txt"));
        Assert.Null(mail.Password);
        Assert.Equal("s", mail.Fields.FirstOrDefault(f => f.Label == "Email password")?.Value);
        var hobby = Assert.Single(AssertParsesLikePlainUtf8("Hobby: chess\r\nLogin: alice\r\n", "alice.txt"));
        Assert.Equal("Hobby", hobby.Fields.First?.Label);
    }

    [Fact]
    public void TestUtf8WithoutByteOrderMarkRules()
    {
        static byte[] Convert(byte[] bytes) => AccountImporter.Utf8WithoutByteOrderMark(bytes).ToArray();
        const string text = "Login: \u00E4 \uD83D\uDE00\r\n";
        var utf8 = Encoding.UTF8.GetBytes(text);
        foreach (var (name, bytes) in MarkedEncodings(text)) Assert.True(utf8.SequenceEqual(Convert(bytes)), name);
        // Only one mark goes: a second U+FEFF is part of the text.
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF, (byte)'a' }, Convert([0xEF, 0xBB, 0xBF, 0xEF, 0xBB, 0xBF, (byte)'a']));
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF, (byte)'a' }, Convert([0xFF, 0xFE, 0xFF, 0xFE, (byte)'a', 0x00]));
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF, (byte)'a' }, Convert([0xFE, 0xFF, 0xFE, 0xFF, 0x00, (byte)'a']));
        // A mark alone is empty content.
        foreach (var mark in new byte[][] { [0xEF, 0xBB, 0xBF], [0xFF, 0xFE], [0xFE, 0xFF] }) Assert.Empty(Convert(mark));
        // Unchanged: no mark (nothing is guessed, not even for UTF-16 without a mark), the UTF-32 marks, an odd
        // length, unpaired surrogates in either byte order.
        byte[][] unchanged =
        [
            [], utf8, [0xCF, 0xE0, 0xF0], Encoding.Unicode.GetBytes(text), Encoding.BigEndianUnicode.GetBytes(text),
            [0xEF, 0xBB], [0xFF], [0xFE],
            [0xFF, 0xFE, 0x00, 0x00, (byte)'a', 0x00, 0x00, 0x00], [0x00, 0x00, 0xFE, 0xFF, 0x00, 0x00, 0x00, (byte)'a'],
            [0xFF, 0xFE, (byte)'a', 0x00, (byte)'b'], [0xFE, 0xFF, 0x00],
            RawUtf16("a\uD800b", bigEndian: false), RawUtf16("a\uDC00", bigEndian: false), RawUtf16("\uD800", bigEndian: false),
            RawUtf16("a\uD800b", bigEndian: true), RawUtf16("\uDC00\uD800", bigEndian: true), RawUtf16("a\uD800", bigEndian: true),
        ];
        foreach (var bytes in unchanged) Assert.Equal(bytes, Convert(bytes));
        // A valid surrogate pair is converted.
        Assert.Equal(Encoding.UTF8.GetBytes("\uD83D\uDE00"), Convert(RawUtf16("\uD83D\uDE00", bigEndian: true)));
    }

    [Fact]
    public void TestTextChecksApplyToTheConvertedContent()
    {
        static string? Decode(byte[] bytes) => AccountImporter.DecodeText(AccountImporter.Utf8WithoutByteOrderMark(bytes));
        static byte[] Utf16(string text) => [.. Utf16LE.GetPreamble(), .. Utf16LE.GetBytes(text)];
        Assert.Equal("Login: alice", Decode(Utf16("Login: alice")));
        // The size limit counts the UTF-8 text: 512 KiB of ASCII takes 1 MiB in UTF-16.
        Assert.NotNull(Decode(Utf16(new string('a', 512 * 1024))));
        Assert.Null(Decode(Utf16(new string('a', 512 * 1024 + 1))));
        // NUL and control characters in the text itself still mark it as binary.
        Assert.Null(Decode(Utf16("Login: alice\0")));
        Assert.NotNull(Decode(Utf16(new string('a', 19) + "\u0001")));
        Assert.Null(Decode(Utf16(new string('a', 18) + "\u0001")));
        // Content that is only a mark is empty, which is not text.
        Assert.Null(Decode([0xFF, 0xFE]));
    }

    [Fact]
    public void TestBinaryDataBehindAMarkIsNotImported()
    {
        var inputs = new List<byte[]>();
        foreach (var bigEndian in new[] { false, true })
        {
            byte[] mark = bigEndian ? [0xFE, 0xFF] : [0xFF, 0xFE];
            // Random bytes, even and odd lengths, so most are not valid UTF-16 and are left as they are.
            foreach (var length in new[] { 255, 256, 4095, 4096, 100_000 })
            {
                for (var seed = 0; seed < 8; seed++) inputs.Add([.. mark, .. NoiseBytes(length, seed)]);
            }
            // Odd length, with and without NUL bytes. Read as Windows-1251 before ("\u044F\u044EABC"), rejected now.
            inputs.Add([.. mark, (byte)'A', (byte)'B', (byte)'C']);
            inputs.Add([.. mark, (byte)'L', 0x00, (byte)'o']);
            // Readable text with an unpaired surrogate, with NUL bytes (ASCII) and without (CJK).
            inputs.Add(RawUtf16("Login: alice\uD800\r\nPassword: s\r\n", bigEndian));
            inputs.Add(RawUtf16("2MRAX-4Z6WX\uDC00-FGPHX", bigEndian));
            inputs.Add(RawUtf16("\u4E2D\uDC41\u4E2D", bigEndian));
            inputs.Add(RawUtf16("\u4E2D\uD841", bigEndian));
            // Only a mark.
            inputs.Add(mark);
        }
        inputs.Add([0xEF, 0xBB, 0xBF]);
        // UTF-32 with a mark is not converted and stays binary, as before.
        inputs.Add([0xFF, 0xFE, 0x00, 0x00, .. new UTF32Encoding(bigEndian: false, byteOrderMark: false).GetBytes("2MRAX-4Z6WX-FGPHX")]);
        inputs.Add([0x00, 0x00, 0xFE, 0xFF, .. new UTF32Encoding(bigEndian: true, byteOrderMark: false).GetBytes("2MRAX-4Z6WX-FGPHX")]);
        foreach (var bytes in inputs)
        {
            Assert.Empty(AccountImporter.Parse(bytes, "noise.bin"));
            Assert.Null(AccountImporter.LoneValue(bytes));
        }
    }

    [Fact]
    public void TestWindows1251IsTheFallbackForInvalidUtf8()
    {
        var cp1251 = CodePagesEncodingProvider.Instance.GetEncoding(1251)!;
        var alice = Assert.Single(AccountImporter.Parse(cp1251.GetBytes("Login: alice\r\nPassword: пароль\r\nСтрана: Польша\r\n"), "alice.txt"));
        Assert.Equal("пароль", alice.Password);
        Assert.Equal("Польша", alice.Fields.FirstOrDefault(f => f.Label == "Страна")?.Value);
        // 0x98 is unassigned in Windows-1251; Microsoft's table (and so .NET) maps it to U+0098.
        Assert.Equal("a\u0098b", AccountImporter.LoneValue(new byte[] { (byte)'a', 0x98, (byte)'b' }));
    }

    [Fact]
    public void TestMarkedAndUtf16MaFilesMatchPlainUtf8()
    {
        // Swift stored the maFile text with U+FEFF in front, and no text at all for a UTF-16 maFile.
        var json = $"{{\r\n  \"shared_secret\": \"{Shared}\",\r\n  \"identity_secret\": \"{Identity}\",\r\n  \"account_name\": \"harbor01\",\r\n"
            + "  \"device_id\": \"android:\u00E4\uD83D\uDE00\",\r\n  \"Session\": { \"SteamID\": 76561198000000001 }\r\n}\r\n";
        var acc = Assert.Single(AssertParsesLikePlainUtf8(json, "harbor01.maFile"));
        Assert.Equal("harbor01", acc.Login);
        Assert.Equal("76561198000000001", acc.SteamID);
        Assert.Equal("android:\u00E4\uD83D\uDE00", acc.DeviceID);
        Assert.True(acc.HasGuard);
        foreach (var (name, bytes) in MarkedEncodings(json))
        {
            Assert.True(json == Assert.Single(AccountImporter.Parse(bytes, "harbor01.maFile")).MaFileJSON, name);
        }
    }

    [Fact]
    public void TestDecodeTextLimits()
    {
        Assert.Null(AccountImporter.DecodeText([]));
        Assert.Null(AccountImporter.DecodeText(Enumerable.Repeat((byte)'a', 512 * 1024 + 1).ToArray()));
        Assert.NotNull(AccountImporter.DecodeText(Enumerable.Repeat((byte)'a', 512 * 1024).ToArray()));
        // One control byte in twenty is the most a text may have.
        Assert.NotNull(AccountImporter.DecodeText([.. Enumerable.Repeat((byte)'a', 19), 0x01]));
        Assert.Null(AccountImporter.DecodeText([.. Enumerable.Repeat((byte)'a', 18), 0x01]));
    }

    [Fact]
    public void TestLoginsMergeIgnoringCaseAndComposition()
    {
        var accounts = AccountImporter.Merge([
            new ImportedAccount("Alice") { Password = "a" },
            new ImportedAccount("alice") { SteamID = "76561198000000001", Sources = ["b.txt"] },
            new ImportedAccount("Jos\u00E9"),
            new ImportedAccount("JOSE\u0301") { Password = "j" },
        ]);
        Assert.Equal(2, accounts.Count);
        Assert.Equal("a", accounts[0].Password);
        Assert.Equal("76561198000000001", accounts[0].SteamID);
        Assert.Equal("j", accounts[1].Password);
    }
}
