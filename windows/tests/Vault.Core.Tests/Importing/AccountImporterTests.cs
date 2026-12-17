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

    // MARK: Windows additions. Line endings, byte-order marks and encodings that Windows files carry. Each test
    // asserts what the Swift code does with the same bytes (see the comment at the top of AccountImporter.cs).

    private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];

    private static byte[] WithBom(string text) => [.. Utf8Bom, .. Encoding.UTF8.GetBytes(text)];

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
    public void TestByteOrderMarkBeforeKeyValueSheetIsHarmless()
    {
        var alice = Assert.Single(AccountImporter.Parse(WithBom("Login: alice\r\nPassword: s\r\n"), "alice.txt"));
        Assert.Equal("alice", alice.Login);
        Assert.Equal("s", alice.Password);
        var bob = Assert.Single(AccountImporter.Parse(WithBom("<Username>: bob\r\n<Password>: t\r\n"), "bob.txt"));
        Assert.Equal("bob", bob.Login);
        Assert.Equal("t", bob.Password);
    }

    [Fact]
    public void TestByteOrderMarkStaysInCombineLineLogin()
    {
        // Swift behaviour, reported to the team lead: the BOM becomes part of the first login.
        var accounts = AccountImporter.Parse(WithBom($"a1:p1:::{Shared}:::{Identity}\r\na2:p2:::{Shared}:::{Identity}\r\n"), "list.txt");
        Assert.Equal(new[] { "\uFEFFa1", "a2" }, accounts.Select(a => a.Login));
    }

    [Fact]
    public void TestByteOrderMarkStaysInLoneValue()
    {
        // Swift behaviour, reported to the team lead: the BOM stays in front of the code.
        Assert.Equal("\uFEFF2MRAX-4Z6WX-FGPHX", AccountImporter.LoneValue(WithBom("2MRAX-4Z6WX-FGPHX\r\n")));
        Assert.Equal("2MRAX-4Z6WX-FGPHX", AccountImporter.LoneValue(Encoding.UTF8.GetBytes("2MRAX-4Z6WX-FGPHX\r\n")));
    }

    [Fact]
    public void TestByteOrderMarkStaysInUnknownLabelAndHidesFirstSectionMarker()
    {
        // Swift behaviour: an unknown first label keeps the BOM, and a ">>> Mail <<<" first line is not a section marker.
        var accounts = AccountImporter.Parse(WithBom("Hobby: chess\r\nLogin: alice\r\n"), "alice.txt");
        Assert.Equal("\uFEFFHobby", Assert.Single(accounts).Fields.First?.Label);
        var mail = Assert.Single(AccountImporter.Parse(WithBom(">>> Mail <<<\r\nLogin: alice\r\nPassword: s\r\n"), "alice.txt"));
        Assert.Equal("s", mail.Password);
        var plain = Assert.Single(AccountImporter.Parse(Encoding.UTF8.GetBytes(">>> Mail <<<\r\nLogin: alice\r\nPassword: s\r\n"), "alice.txt"));
        Assert.Null(plain.Password);
        Assert.Equal("s", plain.Fields.FirstOrDefault(f => f.Label == "Email password")?.Value);
    }

    [Fact]
    public void TestUtf16TextIsTreatedAsBinary()
    {
        // Notepad's "Unicode" (UTF-16 LE with a BOM): NUL bytes make decodeText reject it, as in Swift.
        var utf16 = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("Login: alice\r\nPassword: s\r\n")).ToArray();
        Assert.Empty(AccountImporter.Parse(utf16, "alice.txt"));
        Assert.Null(AccountImporter.LoneValue(Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("2MRAX-4Z6WX-FGPHX")).ToArray()));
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
    public void TestMaFileWithByteOrderMarkAndCrlf()
    {
        var json = $"{{\r\n  \"shared_secret\": \"{Shared}\",\r\n  \"identity_secret\": \"{Identity}\",\r\n  \"account_name\": \"harbor01\",\r\n  \"Session\": {{ \"SteamID\": 76561198000000001 }}\r\n}}\r\n";
        var acc = Assert.Single(AccountImporter.Parse(WithBom(json), "harbor01.maFile"));
        Assert.Equal("harbor01", acc.Login);
        Assert.Equal("76561198000000001", acc.SteamID);
        // `String(data:encoding: .utf8)` keeps the BOM, so the stored maFile text starts with U+FEFF.
        Assert.Equal("\uFEFF" + json, acc.MaFileJSON);
    }

    [Fact]
    public void TestUtf16MaFileParsesWithoutRawJson()
    {
        var json = $"{{\"shared_secret\":\"{Shared}\",\"identity_secret\":\"{Identity}\",\"account_name\":\"harbor01\"}}";
        var utf16 = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(json)).ToArray();
        var acc = Assert.Single(AccountImporter.Parse(utf16, "harbor01.maFile"));
        Assert.Equal("harbor01", acc.Login);
        Assert.True(acc.HasGuard);
        Assert.Null(acc.MaFileJSON);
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
