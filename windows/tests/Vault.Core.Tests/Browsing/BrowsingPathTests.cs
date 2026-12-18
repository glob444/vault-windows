using System.Diagnostics;

namespace Vault.Core.Tests;

/// <summary>
/// The Windows parts of AccountBrowser that have no Swift test: comparing profile folders as Windows paths,
/// telling the browser process from Chrome's helpers, and refusing links in a profile path.
/// </summary>
public sealed class BrowsingPathTests
{
    private static BrowserProcessInfo Made(int pid, int parent, params string[] arguments) => new(pid, parent, arguments.ToValueList());

    /// <summary>The 8.3 name of an existing path, or the path itself where the drive keeps no short names.</summary>
    private static async Task<string> ShortPathAsync(string path)
    {
        using var process = Process.Start(new ProcessStartInfo(BrowsingTestSupport.Cmd)
        {
            // cmd reads its command line by its own rules, so it is written out as one string.
            Arguments = "/d /c for %I in (\"" + path + "\") do @echo %~sI",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        })!;
        var output = await process.StandardOutput.ReadToEndAsync().WaitAsync(BrowsingTestSupport.Limit);
        await process.WaitForExitAsync().WaitAsync(BrowsingTestSupport.Limit);
        var line = output.Trim();
        return line.Length > 0 && Directory.Exists(line) ? line : path;
    }

    [Fact]
    public void TestSamePathIgnoresCaseSeparatorsAndTrailingSeparators()
    {
        // None of these exist: text alone decides, and nothing is opened.
        const string profile = @"C:\Vault Test\Profiles\0a1b2c3d";
        Assert.True(AccountBrowser.SamePath(profile, profile));
        Assert.True(AccountBrowser.SamePath(profile, @"c:\vault test\PROFILES\0A1B2C3D"));
        Assert.True(AccountBrowser.SamePath(profile, "C:/Vault Test/Profiles/0a1b2c3d"));
        Assert.True(AccountBrowser.SamePath(profile, profile + @"\"));
        Assert.True(AccountBrowser.SamePath(profile, profile + "/"));
        Assert.True(AccountBrowser.SamePath(profile, @"C:\Vault Test\Other\..\Profiles\.\0a1b2c3d"));
        Assert.True(AccountBrowser.SamePath(@"\\server\share\Profiles\a", @"\\SERVER\Share\profiles\A\"));

        Assert.False(AccountBrowser.SamePath(profile, profile + "-other"));
        Assert.False(AccountBrowser.SamePath(profile, @"D:\Vault Test\Profiles\0a1b2c3d"));
        Assert.False(AccountBrowser.SamePath(profile, @"C:\Vault Test\Profiles"));
        Assert.False(AccountBrowser.SamePath(profile, @"C:\Vault Test\Profiles\0a1b2c3d\Default"));
        // A path that is not complete means something else in every program: it equals nothing, not even itself.
        Assert.False(AccountBrowser.SamePath(@"Profiles\0a1b2c3d", @"Profiles\0a1b2c3d"));
        Assert.False(AccountBrowser.SamePath(@"\Vault Test\Profiles\0a1b2c3d", @"\Vault Test\Profiles\0a1b2c3d"));
        Assert.False(AccountBrowser.SamePath(@"C:Profiles", @"C:Profiles"));
        Assert.False(AccountBrowser.SamePath("", ""));
        Assert.False(AccountBrowser.SamePath(profile, ""));
        Assert.False(AccountBrowser.SamePath(profile + "\0", profile + "\0"));
    }

    [Fact]
    public async Task TestSamePathResolvesShortNamesAndLinks()
    {
        using var folder = new TempDirectory();
        var real = Directory.CreateDirectory(folder.File("A profile folder with a long name")).FullName;
        var other = Directory.CreateDirectory(folder.File("Another profile folder")).FullName;
        var link = folder.File("link");
        using var junction = await BrowsingTestSupport.CreateJunctionAsync(link, real);
        Assert.True(AccountBrowser.SamePath(link, real));
        Assert.True(AccountBrowser.SamePath(real, link + @"\"));
        Assert.False(AccountBrowser.SamePath(link, other));
        // Windows itself writes the temporary folder in its short form on some PCs (C:\Users\LONGNA~1\...).
        var brief = await ShortPathAsync(real);
        Assert.True(AccountBrowser.SamePath(brief, real));
        Assert.True(AccountBrowser.SamePath(real.ToUpperInvariant(), brief.ToLowerInvariant()));
        // A folder that is missing has only its text.
        Assert.False(AccountBrowser.SamePath(Path.Combine(link, "missing"), Path.Combine(real, "missing")));
    }

    [Fact]
    public void TestOnlyTheProcessWithoutATypeSwitchIsTheBrowser()
    {
        const string chrome = @"C:\Program Files\Google\Chrome\Application\chrome.exe";
        const string profile = @"C:\Vault Test\Profiles\0a1b2c3d";
        var flag = "--user-data-dir=" + profile;
        var browser = Made(100, 4, chrome, flag, "--no-first-run", "https://steamcommunity.com/");
        // Chrome's helpers on Windows are chrome.exe as well and repeat the profile folder.
        var gpu = Made(101, 100, chrome, "--type=gpu-process", flag);
        var renderer = Made(102, 100, chrome, "--type=renderer", flag, "--lang=en-US");
        var crashpad = Made(103, 100, chrome, "--type=crashpad-handler", flag);
        // A helper whose browser is gone: Windows no longer vouches for its parent.
        var orphan = Made(104, 0, chrome, "--type=utility", flag);
        var host = Made(105, 100, @"C:\Windows\System32\cmd.exe", "/d", "/c", "VaultBrowserBridge.exe");
        var bridge = Made(106, 105, @"C:\Program Files\Vault\VaultBrowserBridge.exe", "chrome-extension://aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa/");
        var personal = Made(200, 4, chrome, "https://example.com/");
        var personalHelper = Made(201, 200, chrome, "--type=renderer");
        var otherProfile = Made(300, 4, chrome, flag + "-other");
        var otherProgram = Made(400, 4, @"C:\Program Files\Other\chrome.exe", flag);

        Assert.True(AccountBrowser.IsBrowser(browser, profile, chrome));
        foreach (var process in new[] { gpu, renderer, crashpad, orphan, host, bridge, personal, personalHelper, otherProfile, otherProgram })
        {
            Assert.False(AccountBrowser.IsBrowser(process, profile, chrome), string.Join(" ", process.Arguments));
        }
        // Written another way, the same folder and the same program.
        Assert.True(AccountBrowser.IsBrowser(browser, profile.ToUpperInvariant() + @"\", chrome.Replace('\\', '/')));
        Assert.True(AccountBrowser.IsBrowser(Made(100, 4, chrome.ToLowerInvariant(), "--user-data-dir=C:/vault test/profiles/0A1B2C3D/"), profile, chrome));
        // A folder name that is not complete is nobody's profile.
        Assert.False(AccountBrowser.IsBrowser(Made(100, 4, chrome, @"--user-data-dir=Profiles\0a1b2c3d"), @"Profiles\0a1b2c3d", chrome));
        Assert.False(AccountBrowser.IsBrowser(Made(100, 4), profile, chrome));

        var all = new[] { personalHelper, bridge, renderer, otherProgram, orphan, browser, host, gpu, personal, crashpad, otherProfile };
        var found = AccountBrowser.ProfileProcesses(all, profile, chrome);
        // The browser and everything it started, in the order given; never the orphan, which nobody can attribute.
        Assert.Equal([106, 102, 100, 105, 101, 103], found.Select(process => process.Pid));
        Assert.Empty(AccountBrowser.ProfileProcesses(all, profile + "-missing", chrome));
        Assert.Equal([300], AccountBrowser.ProfileProcesses(all, profile + "-other", chrome).Select(process => process.Pid));
    }

    [Fact]
    public void TestTheProgramWindowsReportsCountsNotWhatTheStarterWrote()
    {
        const string chrome = @"C:\Program Files\Google\Chrome\Application\chrome.exe";
        const string profile = @"C:\Vault Test\Profiles\0a1b2c3d";
        var flag = "--user-data-dir=" + profile;
        // argv[0] is whatever the starter chose to write.
        var impostor = Made(10, 4, chrome, flag) with { ExecutablePath = @"C:\Users\Public\not-chrome.exe" };
        Assert.False(AccountBrowser.IsBrowser(impostor, profile, chrome));
        var bare = Made(11, 4, "chrome", flag) with { ExecutablePath = chrome };
        Assert.True(AccountBrowser.IsBrowser(bare, profile, chrome));
        var quoted = Made(12, 4, "chrome.exe", flag) with { ExecutablePath = chrome.ToUpperInvariant() };
        Assert.True(AccountBrowser.IsBrowser(quoted, profile, chrome));
        Assert.Equal([11, 12], AccountBrowser.ProfileProcesses([impostor, bare, quoted], profile, chrome).Select(process => process.Pid));
    }

    [Fact]
    public void TestProcessesAreEqualOnlyWithTheSameStartAndProgram()
    {
        var start = DateTimeOffset.UtcNow;
        var one = Made(10, 4, "a", "b") with { StartTime = start, ExecutablePath = @"C:\a.exe" };
        Assert.Equal(one, Made(10, 4, "a", "b") with { StartTime = start, ExecutablePath = @"C:\a.exe" });
        Assert.NotEqual(one, Made(10, 4, "a", "b") with { StartTime = start.AddSeconds(1), ExecutablePath = @"C:\a.exe" });
        Assert.NotEqual(one, Made(10, 4, "a", "c") with { StartTime = start, ExecutablePath = @"C:\a.exe" });
        Assert.NotEqual(one, Made(11, 4, "a", "b") with { StartTime = start, ExecutablePath = @"C:\a.exe" });
    }

    [Fact]
    public void TestProfileAccountIDReadsTheFolderOfAnAccount()
    {
        var id = Guid.NewGuid();
        const string root = @"C:\Vault Test\Browser Profiles";
        var profile = AccountBrowser.ProfileDirectory(root, id);
        Assert.Equal(Path.Combine(root, id.ToString("D")), profile); // lower case, as Swift names the folder
        Assert.Equal(id, AccountBrowser.ProfileAccountID(["chrome.exe", "--user-data-dir=" + profile, "https://x.test/"], root));
        Assert.Equal(id, AccountBrowser.ProfileAccountID(["--user-data-dir=" + profile.ToUpperInvariant().Replace('\\', '/') + "/"], root + @"\"));
        Assert.Null(AccountBrowser.ProfileAccountID(["chrome.exe", "https://x.test/"], root));
        Assert.Null(AccountBrowser.ProfileAccountID(["--user-data-dir=" + profile], @"C:\Vault Test\Other"));
        Assert.Null(AccountBrowser.ProfileAccountID(["--user-data-dir=" + Path.Combine(profile, "Default")], root));
        Assert.Null(AccountBrowser.ProfileAccountID(["--user-data-dir=" + Path.Combine(root, "not-an-account")], root));
        Assert.Null(AccountBrowser.ProfileAccountID(["--user-data-dir=" + id.ToString("D")], root));
        Assert.Equal(profile, AccountBrowser.UserDataDirectory(["chrome.exe", "--user-data-dir=" + profile, "--user-data-dir=second"]));
        Assert.Null(AccountBrowser.UserDataDirectory(["chrome.exe", "--User-Data-Dir=x"]));
    }

    [Fact]
    public async Task TestCreateProfileRefusesLinksOnTheWay()
    {
        using var folder = new TempDirectory();
        var plain = Path.Combine(folder.Path, "Profiles", "one", "NativeMessagingHosts");
        AccountBrowser.CreateProfile(plain, folder.Path);
        Assert.True(Directory.Exists(plain));
        AccountBrowser.CreateProfile(plain, folder.Path); // again: nothing to do
        // And with the whole path examined, on a PC whose temporary folder has no link in its path.
        if (PlatformFiles.FindReparsePoint(folder.Path) is null) AccountBrowser.CreateProfile(plain);

        // The profile folder was swapped for a link to somewhere else.
        var elsewhere = Directory.CreateDirectory(folder.File("elsewhere")).FullName;
        var link = Path.Combine(folder.Path, "Profiles", "two");
        using var junction = await BrowsingTestSupport.CreateJunctionAsync(link, elsewhere);
        Assert.Equal(AssistError.Unavailable, Assert.Throws<AssistError>(() => AccountBrowser.CreateProfile(link, folder.Path)));
        Assert.Equal(AssistError.Unavailable, Assert.Throws<AssistError>(() => AccountBrowser.CreateProfile(Path.Combine(link, "NativeMessagingHosts"), folder.Path)));
        // A link above the trusted root is the user's own arrangement and is not examined.
        AccountBrowser.CreateProfile(Path.Combine(link, "inside"), link);
        Assert.True(Directory.Exists(Path.Combine(elsewhere, "inside")));
        // A folder that is not below the trusted root cannot be vouched for.
        Assert.Equal(AssistError.Unavailable, Assert.Throws<AssistError>(() => AccountBrowser.CreateProfile(Path.Combine(elsewhere, "x"), Path.Combine(folder.Path, "Profiles"))));
        // A file where the folder should be.
        var file = folder.File("file");
        await File.WriteAllTextAsync(file, "x");
        _ = Assert.ThrowsAny<IOException>(() => AccountBrowser.CreateProfile(file, folder.Path));
    }
}
