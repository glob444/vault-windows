using System.Globalization;
using System.Text.RegularExpressions;
using Vault.Core;
using static Vault.Core.Tests.ExchangeTestSupport;
using static Vault.Core.Tests.StorageTestSupport;

namespace Vault.Core.Tests;

/// <summary>
/// File and folder names made from account data, on a file system that forbids characters and
/// whole names, drops trailing dots and spaces, and compares without regard to case; and the exact
/// bytes of the text files an export writes.
/// </summary>
public sealed class ExchangeFileNameTests : IDisposable
{
    private readonly TempDirectory temp = new();
    private readonly SymmetricKey key = SymmetricKey.Generate();

    public void Dispose()
    {
        key.Dispose();
        temp.Dispose();
    }

    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);

    /// <summary>Names an account, a display name or an attachment may carry.</summary>
    private static readonly string[] HostileNames =
    [
        "", " ", "  ", ".", "..", "...", ". .", "a.", "a..", "a ", "a .", "a. ", "A", "a", "A.",
        "CON", "con", "Con", "PRN", "AUX", "NUL", "nul.txt", "NUL.tar.gz", "COM1", "com9", "COM0", "LPT1", "lpt9.maFile",
        "COM\u00B9", "LPT\u00B3", "CONIN$", "CONOUT$", "conout$.txt", "CON ", "CON.", "CON .txt", "AUX.h", "prn.", "COM10", "CONSOLE", "nul_", "LPT",
        "a/b", "a\\b", "a:b", "a*b", "a?b", "a\"b", "a<b", "a>b", "a|b", "a%b", "C:\\Windows\\System32", "../../escape", "..\\..\\escape",
        "/etc/passwd", "\\\\server\\share", "file.txt:stream", "a::$DATA", "\\\\?\\C:\\x", "\\\\.\\NUL",
        "a\tb", "a\nb", "a\rb", "a\0b", "\u0001\u0002\u001F", "a\u007Fb", "a\u0085b", "a\u200Bb", "\uFEFFa", "a\u202Eb", "a\U000E0001b", "\u200E",
        "caf\u00E9", "cafe\u0301", "\u00DCn\u00EF", "\U0001F511 key", "\uFF21 fullwidth", "\u01C5", "\u01C6", "a\u00A0", "a\u3000",
        "Missing maFiles", "missing mafiles", "README", "README.txt", "readme.TXT", "account", "account.json", "attachments", "desktop.ini",
        "$Recycle.Bin", "~$temp", "name;semi", "name,comma", "name=eq", "name[1]", "name{1}", "name'q", "name`b", "name!e", "name@a",
        "name#h", "name&a", "name(1)", "name+p", "na me", " leading", "-dash", ".hidden", "..hidden", "a.b.c", "a..b", "x 2", "x", "x",
        "harbor_runner_01", "quiet/main", "quiet_main",
    ];

    private static readonly string[] LongNames =
    [
        new('x', 240), new('x', 241), new('x', 255), new('x', 300), new string('x', 300) + ".txt", new string('x', 300) + ".maFile",
        new('.', 300), new(' ', 300), new string('x', 239) + "." + new string('y', 60), new string('x', 239) + "\U0001F511yyy",
        string.Concat(Enumerable.Repeat("\U0001F511", 150)), "CON." + new string('x', 300), new string('x', 5000),
    ];

    private static readonly HashSet<string> Devices = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM\u00B9", "COM\u00B2", "COM\u00B3",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT\u00B9", "LPT\u00B2", "LPT\u00B3",
    };

    /// <summary>The rules of Windows for one name, written down independently of <see cref="Exporter.SafeName"/>.</summary>
    private static void AssertValidWindowsName(string name)
    {
        Assert.NotEqual("", name);
        Assert.True(name.Length <= 240, $"{name.Length} UTF-16 units");
        Assert.DoesNotContain(name, c => c < ' ' || c is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*');
        Assert.False(name[^1] is '.' or ' ', "ends with a dot or a space");
        var stem = name.Split('.')[0].TrimEnd(' ');
        Assert.DoesNotContain(stem, Devices);
        for (var i = 0; i < name.Length; i++)
        {
            if (char.IsHighSurrogate(name[i]))
            {
                Assert.True(i + 1 < name.Length && char.IsLowSurrogate(name[i + 1]), "half of a surrogate pair");
                i++;
            }
            else
            {
                Assert.False(char.IsLowSurrogate(name[i]), "half of a surrogate pair");
            }
        }
    }

    // MARK: SafeName

    [Theory]
    // What Swift does (and Windows needs too).
    [InlineData("quiet/main", "quiet_main")]
    [InlineData("a:b\\c?d%e*f|g\"h<i>j", "a_b_c_d_e_f_g_h_i_j")]
    [InlineData("", "account")]
    [InlineData("tab\there", "tab_here")]
    [InlineData("line\nbreak\r", "line_break_")]
    [InlineData("nul\0", "nul_")]
    [InlineData("del\u007F", "del_")]
    [InlineData("zero\u200Bwidth", "zero_width")]
    [InlineData("\uFEFFbom", "_bom")]
    [InlineData("\U000E0001tag", "_tag")]
    [InlineData("../../escape", ".._.._escape")]
    // What only Windows needs.
    [InlineData("name.", "name_")]
    [InlineData("name..", "name__")]
    [InlineData("name ", "name_")]
    [InlineData("name. .", "name___")]
    [InlineData(".", "_")]
    [InlineData("..", "__")]
    [InlineData("...", "___")]
    [InlineData(" ", "_")]
    [InlineData("CON", "_CON")]
    [InlineData("con", "_con")]
    [InlineData("Con.txt", "_Con.txt")]
    [InlineData("NUL.tar.gz", "_NUL.tar.gz")]
    [InlineData("COM1", "_COM1")]
    [InlineData("COM0", "_COM0")]
    [InlineData("lpt9.x", "_lpt9.x")]
    [InlineData("COM\u00B9", "_COM\u00B9")]
    [InlineData("CONIN$", "_CONIN$")]
    [InlineData("conout$", "_conout$")]
    [InlineData("CON .txt", "_CON .txt")]
    [InlineData("AUX ", "AUX_")]
    [InlineData("PRN.", "PRN_")]
    public void TestSafeName(string name, string expected)
    {
        Assert.Equal(expected, Exporter.SafeName(name));
        AssertValidWindowsName(Exporter.SafeName(name));
    }

    [Fact]
    public void TestSafeNameReplacesHalfSurrogatePairs()
    {
        // (Not in the table above: an attribute cannot carry half of a pair.)
        Assert.Equal("a_b", Exporter.SafeName("a\uD800b"));
        Assert.Equal("_", Exporter.SafeName("\uDC00"));
        Assert.Equal("a_", Exporter.SafeName("a\uD83D"));
        Assert.Equal("_\U0001F511_", Exporter.SafeName("\uDD11\U0001F511\uD83D"));
    }

    [Theory]
    // Names that are valid on Windows stay exactly what the Mac writes.
    [InlineData("harbor_runner_01")]
    [InlineData("account")]
    [InlineData(" leading space")]
    [InlineData(".hidden")]
    [InlineData("..hidden")]
    [InlineData("a.b.c")]
    [InlineData("a..b")]
    [InlineData("\u00FCn\u00EF c\u00F6d\u00E9")]
    [InlineData("\U0001F511 key")]
    [InlineData("semi;colon,comma=eq[1]{2}'q`b!e@a#h&a(1)+p~t$d^c")]
    [InlineData("COM10")]
    [InlineData("CONSOLE")]
    [InlineData("LPT")]
    [InlineData("nul_")]
    [InlineData("a.CON")]
    [InlineData("x CON")]
    [InlineData("a\u00A0")]
    public void TestSafeNameKeepsValidNames(string name)
    {
        Assert.Equal(name, Exporter.SafeName(name));
        AssertValidWindowsName(name);
    }

    [Fact]
    public void TestSafeNameLimitsLength()
    {
        Assert.Equal(new string('x', 240), Exporter.SafeName(new string('x', 240)));
        Assert.Equal(new string('x', 240), Exporter.SafeName(new string('x', 241)));
        Assert.Equal(new string('x', 240), Exporter.SafeName(new string('x', 5000)));
        // A short extension survives the cut; a long one is just more name.
        Assert.Equal(new string('x', 236) + ".png", Exporter.SafeName(new string('x', 300) + ".png"));
        Assert.Equal(new string('x', 239) + "_", Exporter.SafeName(new string('x', 239) + "." + new string('y', 60)));
        // A pair is never cut in half.
        Assert.Equal(new string('x', 239), Exporter.SafeName(new string('x', 239) + "\U0001F511yyy"));
        Assert.Equal(240, Exporter.SafeName(string.Concat(Enumerable.Repeat("\U0001F511", 150))).Length);
        Assert.Equal(new string('_', 240), Exporter.SafeName(new string('.', 300)));
        // The "_" that takes a device name out of the way counts too.
        Assert.Equal("_CON." + new string('x', 235), Exporter.SafeName("CON." + new string('x', 300)));
        Assert.Equal("CON" + new string('_', 237), Exporter.SafeName("CON" + new string(' ', 300)));
        foreach (var name in LongNames) AssertValidWindowsName(Exporter.SafeName(name));
    }

    [Fact]
    public void TestEverySafeNameIsStoredByWindowsExactlyAsWritten()
    {
        var index = 0;
        foreach (var name in HostileNames.Concat(LongNames))
        {
            var safe = Exporter.SafeName(name);
            AssertValidWindowsName(safe);
            // As a folder, and as a file with the extensions the exports add. .NET and Windows change or
            // refuse a name that is not valid; the name found afterwards must be the one asked for.
            var parent = temp.File($"n{index++}");
            _ = Directory.CreateDirectory(parent);
            _ = Directory.CreateDirectory(Path.Combine(parent, safe));
            foreach (var extension in new[] { ".txt", ".maFile" })
            {
                Write(Path.Combine(parent, safe + extension), Utf8(name));
            }
            Assert.Equal(new[] { safe, safe + ".maFile", safe + ".txt" }.Order(StringComparer.Ordinal), Names(parent));
            Assert.Equal(Utf8(name), Read(Path.Combine(parent, safe + ".txt")));
            Assert.Equal(PathKind.Directory, PlatformFiles.GetKind(Path.Combine(parent, safe)));
        }
    }

    // MARK: UniqueURL

    [Theory]
    [InlineData("a.txt", "a", "txt")]
    [InlineData("a.b.c", "a.b", "c")]
    [InlineData("noext", "noext", "")]
    [InlineData(".profile", ".profile", "")]
    [InlineData("a.", "a.", "")]
    [InlineData("report.final draft", "report.final draft", "")]
    [InlineData(".._duplicate.txt", ".._duplicate", "txt")]
    [InlineData("Vault Export 2023-11-14.vaultexport", "Vault Export 2023-11-14", "vaultexport")]
    [InlineData("harbor.maFile", "harbor", "maFile")]
    public void TestSplitPathExtension(string name, string expectedBase, string expectedExtension)
    {
        Assert.Equal((expectedBase, expectedExtension), Exporter.SplitPathExtension(name));
    }

    [Fact]
    public void TestUniqueNamesCountEveryKindOfItemInAnyCase()
    {
        var free = temp.File("free.txt");
        Assert.Equal(free, Exporter.UniqueURL(free));
        Write(temp.File("README.TXT"), "x"u8);
        Assert.Equal(temp.File("readme 2.txt"), Exporter.UniqueURL(temp.File("readme.txt")));
        _ = Directory.CreateDirectory(temp.File("Folder"));
        Assert.Equal(temp.File("folder 2"), Exporter.UniqueURL(temp.File("folder")));
        Write(temp.File("folder 2"), "x"u8);
        Assert.Equal(temp.File("FOLDER 3"), Exporter.UniqueURL(temp.File("FOLDER")));
        // The number goes in front of the extension, and a dot elsewhere is left alone.
        Write(temp.File("a.b.txt"), "x"u8);
        Assert.Equal(temp.File("a.b 2.txt"), Exporter.UniqueURL(temp.File("a.b.txt")));
        Write(temp.File(".hidden"), "x"u8);
        Assert.Equal(temp.File(".hidden 2"), Exporter.UniqueURL(temp.File(".hidden")));
    }

    [Fact]
    public void TestUniqueNamesDoNotStopAt999()
    {
        // Swift gives up after " 999" and returns the taken name, which the export then overwrites.
        var folder = temp.File("many");
        _ = Directory.CreateDirectory(folder);
        Write(Path.Combine(folder, "x.txt"), "first"u8);
        for (var n = 2; n <= 999; n++) Write(Path.Combine(folder, $"x {n}.txt"), []);
        Assert.Equal(Path.Combine(folder, "x 1000.txt"), Exporter.UniqueURL(Path.Combine(folder, "x.txt")));
        Write(Path.Combine(folder, "x 1000.txt"), []);
        Assert.Equal(Path.Combine(folder, "x 1001.txt"), Exporter.UniqueURL(Path.Combine(folder, "x.txt")));
        Assert.Equal("first"u8.ToArray(), Read(Path.Combine(folder, "x.txt")));
    }

    // MARK: Whole exports with hostile names

    private static Account HostileAccount(int index, string login) => new()
    {
        DisplayName = $"display {index}", Login = login, Password = $"pw-{index}",
        GuardSecrets = index % 3 == 0 ? new GuardSecrets { SharedSecret = "AAEC", IdentitySecret = "yMfG", MaFileJSON = $"{{\"n\":{index}}}" } : null,
    };

    [Fact]
    public void TestQuickExportGivesEveryAccountItsOwnFilesWhateverItsName()
    {
        var destination = temp.File("quick");
        _ = Directory.CreateDirectory(destination);
        var accounts = HostileNames.Concat(LongNames).Select((name, index) => HostileAccount(index, name)).ToList();
        var output = Exporter.WriteQuickInfo(accounts, [QuickExportField.Password, QuickExportField.MaFile], destination, Now);

        Assert.Equal([Path.GetFileName(output)], Names(destination));
        var names = Names(output);
        Assert.DoesNotContain(names, name => name.StartsWith(".vault-export-", StringComparison.Ordinal));
        foreach (var name in names) Assert.True(name.Length <= 255);
        // (Which names differ "only in case" is for the file system to say: NTFS keeps U+01C5 and U+01C6
        // apart, .NET's comparison does not. The contents below show that nothing was overwritten.)
        Assert.All(names, name => Assert.Equal(PathKind.File, PlatformFiles.GetKind(Path.Combine(output, name))));

        var texts = names.Select(name => Text(Path.Combine(output, name))).ToList();
        var missing = accounts.Where(account => account.GuardSecrets is null)
            .Select(account => account.Login.Length == 0 ? account.DisplayName : account.Login).ToList();
        var expected = accounts.Select(account => $"Password: {account.Password}\n")
            .Concat(accounts.Where(account => account.GuardSecrets is not null).Select(account => account.GuardSecrets!.MaFileJSON!))
            .Append("maFile not saved for:\n" + string.Join("\n", missing) + "\n");
        // One file per account and per maFile and one report, each with its own contents: nothing was overwritten.
        Assert.Equal(expected.Order(StringComparer.Ordinal), texts.Order(StringComparer.Ordinal));
        Assert.Equal(accounts.Count, names.Count(name => name.EndsWith(".txt", StringComparison.Ordinal)) - 1);
    }

    [Fact]
    public void TestQuickExportNamesForCollidingLogins()
    {
        var destination = temp.File("quick");
        _ = Directory.CreateDirectory(destination);
        var logins = new[] { "Alice", "alice", "ALICE", "x 2", "x", "x", "a.b", "a.b", "CON", "con", "", "", "Missing maFiles" };
        var accounts = logins.Select((login, index) => new Account { DisplayName = "No Login", Login = login, Password = $"pw-{index}" }).ToList();
        var output = Exporter.WriteQuickInfo(accounts, [QuickExportField.Password, QuickExportField.MaFile], destination, Now);
        var expected = new[]
        {
            "Alice.txt", "alice 2.txt", "ALICE 3.txt", "x 2.txt", "x.txt", "x 3.txt", "a.b.txt", "a.b 2.txt", "_CON.txt", "_con 2.txt",
            "No Login.txt", "No Login 2.txt", "Missing maFiles.txt", "Missing maFiles 2.txt",
        };
        Assert.Equal(expected.Order(StringComparer.Ordinal), Names(output));
        for (var index = 0; index < logins.Length; index++)
        {
            Assert.Equal($"Password: pw-{index}\n", Text(Path.Combine(output, expected[index])));
        }
        Assert.Equal("maFile not saved for:\nAlice\nalice\nALICE\nx 2\nx\nx\na.b\na.b\nCON\ncon\nNo Login\nNo Login\nMissing maFiles\n",
            Text(Path.Combine(output, "Missing maFiles 2.txt")));
    }

    [Fact]
    public void TestReadableFolderKeepsEveryAccountAndAttachmentInsideItsOwnFolder()
    {
        var names = HostileNames.Concat(LongNames).ToList();
        var attachments = names.Select((name, index) => new ExportedAttachment
        {
            Filename = name, Label = $"label {index}", Base64 = Convert.ToBase64String(Utf8($"attachment {index}")),
        }).ToValueList();
        var accounts = names.Select((name, index) => new ExportedAccount
        {
            DisplayName = $"display {index}", Login = name, Password = $"pw-{index}", Archived = false, Fields = [], Notes = $"notes {index}",
            MaFileJSON = index % 2 == 0 ? $"{{\"n\":{index}}}" : null,
            Attachments = index == 0 ? attachments : [],
        }).ToValueList();
        var root = temp.File("readable");
        _ = Directory.CreateDirectory(root);
        var folder = Path.Combine(root, "Vault Export");
        Exporter.WriteReadableFolder(new ExportBundle { ExportedAt = Now, Accounts = accounts }, folder);

        // Nothing outside the export folder, nothing left over from the writing.
        Assert.Equal(["Vault Export"], Names(root));
        Assert.DoesNotContain(Tree(folder), path => path.Contains(".vault-export-", StringComparison.Ordinal));
        var folders = Names(folder).Where(name => name != "README.txt").ToList();
        Assert.Equal(accounts.Count, folders.Count);

        var found = new List<ExportedAccount>();
        foreach (var name in folders)
        {
            var directory = Path.Combine(folder, name);
            Assert.Equal(PathKind.Directory, PlatformFiles.GetKind(directory));
            var account = VaultJson.Decode<ExportedAccount>(Read(Path.Combine(directory, "account.json")));
            found.Add(account);
            var original = accounts.Single(candidate => candidate.Notes == account.Notes);
            var inside = Names(directory);
            var maFiles = inside.Where(file => file.EndsWith(".maFile", StringComparison.Ordinal)).ToList();
            if (original.MaFileJSON is { } ma)
            {
                Assert.Equal(ma, Text(Path.Combine(directory, Assert.Single(maFiles))));
            }
            else
            {
                Assert.Empty(maFiles);
            }
            Assert.Equal(original.Attachments.IsEmpty ? 1 + maFiles.Count : 2 + maFiles.Count, inside.Count);
            if (!original.Attachments.IsEmpty)
            {
                var files = Names(Path.Combine(directory, "attachments"));
                Assert.Equal(attachments.Count, files.Count);
                Assert.Equal(Enumerable.Range(0, attachments.Count).Select(index => $"attachment {index}").Order(StringComparer.Ordinal),
                    files.Select(file => Text(Path.Combine(directory, "attachments", file))).Order(StringComparer.Ordinal));
            }
        }
        // account.json carries the login as it was, whatever the folder had to be called.
        Assert.Equal(accounts.Select(account => account.Notes).Order(StringComparer.Ordinal), found.Select(account => account.Notes).Order(StringComparer.Ordinal));
        foreach (var account in found)
        {
            var original = accounts.Single(candidate => candidate.Notes == account.Notes);
            Assert.Equal(original with { MaFileJSON = null, Attachments = [] }, account);
        }
    }

    [Fact]
    public void TestReadableFolderNamesForCaseOnlyDifferences()
    {
        var accounts = new[] { "Alice", "alice", "ALICE", "README.txt", "x", "x 2", "x" }.Select((login, index) => new ExportedAccount
        {
            DisplayName = "d", Login = login, Password = "", Archived = false, Fields = [], Notes = $"{index}", MaFileJSON = "{}",
            Attachments =
            [
                new ExportedAttachment { Filename = "Proof.PNG", Label = "", Base64 = "AA==" },
                new ExportedAttachment { Filename = "proof.png", Label = "", Base64 = "AQ==" },
                new ExportedAttachment { Filename = "CON", Label = "", Base64 = "Ag==" },
            ],
        }).ToValueList();
        var folder = temp.File("Vault Export");
        Exporter.WriteReadableFolder(new ExportBundle { ExportedAt = Now, Accounts = accounts }, folder);
        Assert.Equal(new[] { "ALICE 3", "Alice", "README 2.txt", "README.txt", "alice 2", "x", "x 2", "x 3" }, Names(folder));
        // The maFile is named after the login, not after the numbered folder (as on the Mac).
        Assert.Equal(["account.json", "alice.maFile", "attachments"], Names(Path.Combine(folder, "alice 2")));
        Assert.Equal(["README.txt.maFile", "account.json", "attachments"], Names(Path.Combine(folder, "README 2.txt")));
        Assert.Equal(["Proof.PNG", "_CON", "proof 2.png"], Names(Path.Combine(folder, "ALICE 3", "attachments")));
        Assert.Equal(new byte[] { 1 }, Read(Path.Combine(folder, "ALICE 3", "attachments", "proof 2.png")));
    }

    [Fact]
    public void TestLoginWithHalfASurrogatePairStillExports()
    {
        // Text pasted into a Windows text box can hold half of a pair; a Swift string cannot.
        var account = new Account { DisplayName = "d", Login = "broken\uD83Dname", Password = "pw" };
        var destination = temp.File("out");
        _ = Directory.CreateDirectory(destination);
        var store = new VaultStore(temp.File("store"));
        var exporter = new Exporter(store, key);
        var quick = exporter.Export(new VaultDocument(), [account], destination, new ExportFormat.QuickInfo([QuickExportField.Login]), includeAttachments: false, Now);
        Assert.Equal(["broken_name.txt"], Names(quick));
        var readable = exporter.Export(new VaultDocument(), [account], destination, new ExportFormat.ReadableFolder(), includeAttachments: false, Now);
        Assert.Equal(["README.txt", "broken_name"], Names(readable));
        var archive = exporter.Export(new VaultDocument(), [account], destination, new ExportFormat.EncryptedArchive("p"), includeAttachments: false, Now);
        Assert.Single(Exporter.OpenArchive(Read(archive), "p").Accounts);
    }

    // MARK: Dates in names

    [Fact]
    public void TestDateStampIsTheLocalDateInPlainDigitsWhateverTheRegion()
    {
        var expected = Now.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        Assert.Matches("^[0-9]{4}-[0-9]{2}-[0-9]{2}$", expected);
        var before = CultureInfo.CurrentCulture;
        try
        {
            // Buddhist and Hijri calendars, other digits, other separators.
            foreach (var culture in new[] { "en-US", "th-TH", "ar-SA", "fa-IR", "de-DE", "ja-JP" })
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
                Assert.Equal(expected, Exporter.DateStamp(Now));
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
        // The same moment given in another offset is the same local date.
        Assert.Equal(expected, Exporter.DateStamp(Now.ToOffset(TimeSpan.FromHours(14))));
        Assert.Equal(expected, Exporter.DateStamp(Now.ToOffset(TimeSpan.FromHours(-12))));
    }

    [Fact]
    public void TestExportNamesHoldNoCharacterWindowsForbids()
    {
        var destination = temp.File("out");
        _ = Directory.CreateDirectory(destination);
        var store = new VaultStore(temp.File("store"));
        var exporter = new Exporter(store, key);
        var document = new VaultDocument { Accounts = [new Account { DisplayName = "d", Login = "login", Password = "pw" }] };
        var stamp = Exporter.DateStamp(Now);
        var quick = exporter.Export(document, document.Accounts, destination, new ExportFormat.QuickInfo([QuickExportField.Login]), includeAttachments: false, Now);
        var readable = exporter.Export(document, document.Accounts, destination, new ExportFormat.ReadableFolder(), includeAttachments: false, Now);
        var archive = exporter.Export(document, document.Accounts, destination, new ExportFormat.EncryptedArchive("p"), includeAttachments: false, Now);
        Assert.Equal($"Vault Quick Export {stamp}", Path.GetFileName(quick));
        Assert.Equal($"Vault Export {stamp}", Path.GetFileName(readable));
        Assert.Equal($"Vault Export {stamp}.vaultexport", Path.GetFileName(archive));
        // The same day again: numbered, the archive before its extension.
        Assert.Equal($"Vault Quick Export {stamp} 2",
            Path.GetFileName(exporter.Export(document, document.Accounts, destination, new ExportFormat.QuickInfo([QuickExportField.Login]), includeAttachments: false, Now)));
        Assert.Equal($"Vault Export {stamp} 2.vaultexport",
            Path.GetFileName(exporter.Export(document, document.Accounts, destination, new ExportFormat.EncryptedArchive("p"), includeAttachments: false, Now)));
        // The archive name is taken by the folder of the readable export only with its extension: both live side by side.
        foreach (var name in Names(destination))
        {
            AssertValidWindowsName(name);
            Assert.DoesNotContain(':', name);
        }
        Assert.DoesNotContain(Tree(destination), path => path.Contains(".vault-export-", StringComparison.Ordinal));
    }

    // MARK: The bytes of the text files

    private static void AssertPlainText(byte[] bytes)
    {
        Assert.False(bytes.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }), "byte-order mark");
        Assert.DoesNotContain((byte)'\r', bytes);
    }

    [Fact]
    public void TestReadableFolderFilesAreByteForByteWhatTheMacWrites()
    {
        var store = new VaultStore(temp.File("store"));
        var document = new VaultDocument();
        var fieldID = Guid.Parse("00000000-0000-0000-0000-0000000000A1");
        var harbor = new Account
        {
            DisplayName = "Harbor \u2014 01", Login = "harbor_runner_01", Password = "pw \"quoted\" \\ back", SteamID = "76561198000000001",
            GuardSecrets = new GuardSecrets { SharedSecret = "AAECAwQFBgcICQoLDA0ODxAREhM=", IdentitySecret = "yMfGxcTDwsHAv769vLu6ubi3trU=", RevocationCode = "R12345" },
            GroupID = document.Groups[0].Id, Archived = true,
            Fields = [new Field { Id = fieldID, Label = "Steam API key", Value = "0123", Kind = FieldKind.Secret }],
            Notes = "line one\nline two",
        };
        var main = new Account { DisplayName = "Main", Login = "quiet/main", Password = "", GroupID = document.Groups[1].Id };
        var destination = temp.File("out");
        _ = Directory.CreateDirectory(destination);
        var output = new Exporter(store, key).Export(document, [harbor, main], destination, new ExportFormat.ReadableFolder(), includeAttachments: true, Now);

        var readme = Read(Path.Combine(output, "README.txt"));
        AssertPlainText(readme);
        Assert.Equal(
            "Vault export, 2023-11-14T22:13:20Z\n" +
            "One folder per account. account.json holds login, password, notes and details.\n" +
            "<login>.maFile is the Steam Guard file for Steam Desktop Authenticator.\n" +
            "This folder is NOT encrypted. Keep the drive somewhere safe.",
            Text(Path.Combine(output, "README.txt")));

        // JSONEncoder with [.prettyPrinted, .sortedKeys]: two spaces, " : ", "\/", keys in order, nil left out.
        var mainJson = Read(Path.Combine(output, "quiet_main", "account.json"));
        AssertPlainText(mainJson);
        Assert.Equal(
            "{\n" +
            "  \"archived\" : false,\n" +
            "  \"attachments\" : [\n" +
            "\n" +
            "  ],\n" +
            "  \"displayName\" : \"Main\",\n" +
            "  \"fields\" : [\n" +
            "\n" +
            "  ],\n" +
            "  \"group\" : \"Main\",\n" +
            "  \"login\" : \"quiet\\/main\",\n" +
            "  \"notes\" : \"\",\n" +
            "  \"password\" : \"\"\n" +
            "}",
            Text(Path.Combine(output, "quiet_main", "account.json")));
        Assert.Equal(
            "{\n" +
            "  \"archived\" : true,\n" +
            "  \"attachments\" : [\n" +
            "\n" +
            "  ],\n" +
            "  \"displayName\" : \"Harbor \u2014 01\",\n" +
            "  \"fields\" : [\n" +
            "    {\n" +
            "      \"id\" : \"00000000-0000-0000-0000-0000000000A1\",\n" +
            "      \"kind\" : \"secret\",\n" +
            "      \"label\" : \"Steam API key\",\n" +
            "      \"value\" : \"0123\"\n" +
            "    }\n" +
            "  ],\n" +
            "  \"group\" : \"Runners\",\n" +
            "  \"login\" : \"harbor_runner_01\",\n" +
            "  \"notes\" : \"line one\\nline two\",\n" +
            "  \"password\" : \"pw \\\"quoted\\\" \\\\ back\",\n" +
            "  \"steamID\" : \"76561198000000001\"\n" +
            "}",
            Text(Path.Combine(output, "harbor_runner_01", "account.json")));

        // The maFile Vault writes when it never saw an original one. JSONSerialization orders the keys
        // without regard to case, so "Session" stands between "revocation_code" and "shared_secret".
        var maFile = Read(Path.Combine(output, "harbor_runner_01", "harbor_runner_01.maFile"));
        AssertPlainText(maFile);
        Assert.Equal(
            "{\n" +
            "  \"account_name\" : \"harbor_runner_01\",\n" +
            "  \"fully_enrolled\" : true,\n" +
            "  \"identity_secret\" : \"yMfGxcTDwsHAv769vLu6ubi3trU=\",\n" +
            "  \"revocation_code\" : \"R12345\",\n" +
            "  \"Session\" : {\n" +
            "    \"SteamID\" : \"76561198000000001\"\n" +
            "  },\n" +
            "  \"shared_secret\" : \"AAECAwQFBgcICQoLDA0ODxAREhM=\"\n" +
            "}",
            Text(Path.Combine(output, "harbor_runner_01", "harbor_runner_01.maFile")));
        Assert.Equal(["README.txt", "harbor_runner_01", "harbor_runner_01/account.json", "harbor_runner_01/harbor_runner_01.maFile", "quiet_main", "quiet_main/account.json"],
            Tree(output));
    }

    [Fact]
    public void TestSynthesizedMaFileHoldsOnlyWhatIsSavedAndAnOriginalIsKeptVerbatim()
    {
        var secrets = new GuardSecrets { SharedSecret = "c2hhcmVk", IdentitySecret = "aWRlbnRpdHk=" };
        var account = new Account { DisplayName = "d", Login = "login/with\"quote", GuardSecrets = secrets };
        Assert.Equal(
            "{\n  \"account_name\" : \"login\\/with\\\"quote\",\n  \"fully_enrolled\" : true,\n  \"identity_secret\" : \"aWRlbnRpdHk=\",\n  \"shared_secret\" : \"c2hhcmVk\"\n}",
            Exporter.MaFileJSON(account, secrets));
        var full = secrets with { RevocationCode = "R1", DeviceID = "android:x" };
        var text = Exporter.MaFileJSON(account with { SteamID = "7656", GuardSecrets = full }, full);
        Assert.NotNull(text);
        var parsed = MaFile.Parse(Utf8(text));
        Assert.Equal(("login/with\"quote", "c2hhcmVk", "aWRlbnRpdHk=", "R1", "android:x", "7656"),
            (parsed.AccountName, parsed.SharedSecret, parsed.IdentitySecret, parsed.RevocationCode, parsed.DeviceID, parsed.SteamID));
        Assert.Equal(["account_name", "device_id", "fully_enrolled", "identity_secret", "revocation_code", "Session", "shared_secret"],
            Regex.Matches(text, "^  \"([A-Za-z_]+)\" :", RegexOptions.Multiline).Select(match => match.Groups[1].Value));
        // An original maFile is returned untouched, whatever it holds; an empty one counts as none.
        const string raw = "{ \"account_name\":\"x\",\r\n\t\"extra\" : [1,2] }  ";
        Assert.Equal(raw, Exporter.MaFileJSON(account, secrets with { MaFileJSON = raw }));
        Assert.StartsWith("{\n", Exporter.MaFileJSON(account, secrets with { MaFileJSON = "" }), StringComparison.Ordinal);
    }

    [Fact]
    public void TestQuickExportFilesAreUtf8WithoutMarkAndWithLineFeeds()
    {
        var destination = temp.File("out");
        _ = Directory.CreateDirectory(destination);
        var raw = "{\"account_name\":\"\u00FCser\"}";
        var accounts = new List<Account>
        {
            new()
            {
                DisplayName = "d", Login = "\u00FCser", Password = "p\u00E4ss \U0001F511", SteamID = "7656",
                GuardSecrets = new GuardSecrets { SharedSecret = "c2hhcmVk", IdentitySecret = "aWRlbnRpdHk=", MaFileJSON = raw },
            },
            new() { DisplayName = "No Guard", Login = "", Password = "" },
        };
        var output = Exporter.WriteQuickInfo(accounts, [QuickExportField.Login, QuickExportField.Password, QuickExportField.SteamID, QuickExportField.MaFile], destination, Now);
        Assert.Equal(["Missing maFiles.txt", "No Guard.txt", "\u00FCser.maFile", "\u00FCser.txt"], Names(output));
        foreach (var name in Names(output)) AssertPlainText(Read(Path.Combine(output, name)));
        Assert.Equal(Utf8("Login: \u00FCser\nPassword: p\u00E4ss \U0001F511\nSteamID64: 7656\n"), Read(Path.Combine(output, "\u00FCser.txt")));
        Assert.Equal(Utf8(raw), Read(Path.Combine(output, "\u00FCser.maFile")));
        Assert.Equal(Utf8("Login: Not saved\nPassword: Not saved\nSteamID64: Not saved\n"), Read(Path.Combine(output, "No Guard.txt")));
        Assert.Equal(Utf8("maFile not saved for:\nNo Guard\n"), Read(Path.Combine(output, "Missing maFiles.txt")));
    }

    // MARK: Access, and where an export may go

    [Fact]
    public void TestQuickExportIsPrivateOnThisDiskAndPlainWhereAccessListsWouldLockTheFilesIn()
    {
        var destination = temp.File("out");
        _ = Directory.CreateDirectory(destination);
        var accounts = new List<Account> { new() { DisplayName = "d", Login = "login", Password = "pw" } };
        Assert.True(Exporter.RestrictsAccess(destination));
        var restricted = Exporter.WriteQuickInfo(accounts, [QuickExportField.Password], destination, Now);
        Assert.True(IsPrivate(restricted)); // 0o700
        Assert.True(IsPrivate(Path.Combine(restricted, "login.txt"))); // 0o600
        // A removable or network drive (decided by RestrictsAccess; forced here): the same files, readable wherever the drive goes.
        var plain = Exporter.WriteQuickInfo(accounts, [QuickExportField.Password], destination, Now, currentUserOnly: false);
        Assert.Equal("Password: pw\n", Text(Path.Combine(plain, "login.txt")));
        Assert.False(PlatformFiles.IsRestrictedToCurrentUser(plain));
        Assert.False(PlatformFiles.IsRestrictedToCurrentUser(Path.Combine(plain, "login.txt")));
        // The other two formats never were private on the Mac either.
        var store = new VaultStore(temp.File("store"));
        var document = new VaultDocument { Accounts = accounts.ToValueList() };
        var readable = new Exporter(store, key).Export(document, accounts, destination, new ExportFormat.ReadableFolder(), includeAttachments: false, Now);
        Assert.False(PlatformFiles.IsRestrictedToCurrentUser(Path.Combine(readable, "login", "account.json")));
    }

    [Fact]
    public void TestRestrictsAccessOnlyOnBuiltInDisksWithAccessLists()
    {
        Assert.True(Exporter.RestrictsAccess(temp.Path));
        Assert.True(Exporter.RestrictsAccess(temp.File("does not exist yet")));
        // A network share is never asked: the path alone says what it is.
        Assert.False(Exporter.RestrictsAccess(@"\\vault-test-server.invalid\share\folder"));
        var unused = "DEFGHIJKLMNOPQRSTUVWXYZ".Select(letter => $@"{letter}:\").FirstOrDefault(root => !Directory.Exists(root));
        if (unused is not null) Assert.False(Exporter.RestrictsAccess(unused + "folder"));
    }

    [Fact]
    public void TestMissingDestinationBehavesAsOnTheMac()
    {
        var store = new VaultStore(temp.File("store"));
        var exporter = new Exporter(store, key);
        var document = new VaultDocument { Accounts = [new Account { DisplayName = "d", Login = "login", Password = "pw" }] };
        var missing = temp.File("missing");
        // Quick export: createDirectory(withIntermediateDirectories: false) fails, and nothing is created.
        _ = Assert.ThrowsAny<IOException>(() =>
            exporter.Export(document, document.Accounts, missing, new ExportFormat.QuickInfo([QuickExportField.Login]), includeAttachments: false, Now));
        Assert.False(Directory.Exists(missing));
        // The archive: an atomic write into a folder that does not exist fails.
        var error = Assert.Throws<PlatformException>(() =>
            exporter.Export(document, document.Accounts, missing, new ExportFormat.EncryptedArchive("p"), includeAttachments: false, Now));
        Assert.True(error.IsNotFound);
        Assert.False(Directory.Exists(missing));
        // The readable folder creates what is missing (withIntermediateDirectories: true).
        var readable = exporter.Export(document, document.Accounts, missing, new ExportFormat.ReadableFolder(), includeAttachments: false, Now);
        Assert.True(File.Exists(Path.Combine(readable, "login", "account.json")));
    }

    [Fact]
    public void TestFailedQuickExportRemovesItsFolderAndNothingElse()
    {
        var destination = temp.File("out");
        _ = Directory.CreateDirectory(destination);
        Write(Path.Combine(destination, "keep.txt"), "keep"u8);
        // The second account cannot be written: its name passes SafeName (240), but in a folder this deep
        // the file would lie beyond the longest path Windows has (32,767). The first account's file fits.
        var deep = destination;
        while (deep.Length < 32_400) deep = Path.Combine(deep, new string('d', 200));
        deep = Path.Combine(deep, new string('d', 32_640 - deep.Length - 1));
        Assert.Equal(32_640, deep.Length);
        _ = Directory.CreateDirectory(deep);
        var accounts = new List<Account>
        {
            new() { DisplayName = "d", Login = "short", Password = "pw" },
            new() { DisplayName = "d", Login = new string('L', 240), Password = "pw" },
        };
        _ = Assert.ThrowsAny<Exception>(() => Exporter.WriteQuickInfo(accounts, [QuickExportField.Password], deep, Now));
        Assert.Empty(Names(deep));
        Assert.Equal("keep"u8.ToArray(), Read(Path.Combine(destination, "keep.txt")));
        // With one account fewer the same export works there.
        var output = Exporter.WriteQuickInfo(accounts[..1], [QuickExportField.Password], deep, Now);
        Assert.Equal("Password: pw\n", Text(Path.Combine(output, "short.txt")));
        Directory.Delete(Path.Combine(destination, new string('d', 200)), recursive: true);
        Assert.Equal(["keep.txt"], Names(destination));
    }

    [Fact]
    public void TestExportErrorsComeBeforeAnyFile()
    {
        var destination = temp.File("out");
        _ = Directory.CreateDirectory(destination);
        var store = new VaultStore(temp.File("store"));
        var exporter = new Exporter(store, key);
        var document = new VaultDocument { Accounts = [new Account { DisplayName = "d", Login = "login", Password = "pw" }] };
        foreach (var format in new ExportFormat[] { new ExportFormat.QuickInfo([QuickExportField.Login]), new ExportFormat.ReadableFolder(), new ExportFormat.EncryptedArchive("p") })
        {
            Assert.Equal(ExportError.NothingToExport,
                Assert.Throws<ExportError>(() => exporter.Export(document, [], destination, format, includeAttachments: false, Now)));
        }
        Assert.Equal(ExportError.NothingToExport, Assert.Throws<ExportError>(() => Exporter.QuickInfoClipboard([], [QuickExportField.Login])));
        // No accounts is reported before no fields, and both before an empty passphrase.
        Assert.Equal(ExportError.NothingToExport,
            Assert.Throws<ExportError>(() => exporter.Export(document, [], destination, new ExportFormat.QuickInfo([]), includeAttachments: false, Now)));
        Assert.Equal(ExportError.NothingToExport,
            Assert.Throws<ExportError>(() => exporter.Export(document, [], destination, new ExportFormat.EncryptedArchive(""), includeAttachments: false, Now)));
        // An attachment that cannot be read stops the readable folder and the archive before anything is written...
        var broken = document.Accounts[0] with { Attachments = [new Attachment { Filename = "gone.bin", Label = "", ByteCount = 1 }] };
        _ = Assert.ThrowsAny<Exception>(() => exporter.Export(document, [broken], destination, new ExportFormat.ReadableFolder(), includeAttachments: true, Now));
        _ = Assert.ThrowsAny<Exception>(() => exporter.Export(document, [broken], destination, new ExportFormat.EncryptedArchive("p"), includeAttachments: true, Now));
        Assert.Empty(Names(destination));
        // ...and is not looked at when attachments are left out.
        Assert.Single(exporter.Bundle(document, [broken], includeAttachments: false).Accounts);
    }
}
