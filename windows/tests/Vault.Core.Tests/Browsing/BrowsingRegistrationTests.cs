using System.Text;
using Microsoft.Win32;

namespace Vault.Core.Tests;

/// <summary>
/// BrowserNativeInstallation on Windows: the profile's configuration file, the manifest, and the registration
/// for the current user. The registry root is a throw-away key under HKCU\Software\Vault Tests, never the keys
/// Chrome reads.
/// </summary>
public sealed class BrowsingRegistrationTests : IDisposable
{
    private const string Chrome = @"Software\Google\Chrome\NativeMessagingHosts\local.vault.browser";
    private const string Chromium = @"Software\Chromium\NativeMessagingHosts\local.vault.browser";

    private readonly TempDirectory folder = new();
    private readonly BrowsingTestSupport.RegistryRoot registry = new();
    private readonly string profile;
    private readonly string helper;
    private readonly string manifests;
    private readonly BrowserNativeConfiguration configuration = new()
    {
        SocketPath = @"\\.\pipe\vault-native-0123456789abcdef0123456789abcdef",
        Token = "token-that-must-stay-in-the-profile",
        ExtensionOrigin = "chrome-extension://" + new string('a', 32),
    };

    public BrowsingRegistrationTests()
    {
        profile = Directory.CreateDirectory(folder.File("Profile One")).FullName;
        manifests = folder.File("Vault Data");
        // Any plain file stands for the bridge here: installing never runs it.
        helper = folder.File("VaultBrowserBridge.exe");
        File.WriteAllBytes(helper, [0x4D, 0x5A]);
    }

    public void Dispose()
    {
        registry.Dispose();
        folder.Dispose();
    }

    private RegistryKey Root => registry.Key;

    private void Install(string? toProfile = null, string? manifestDirectory = null, BrowserNativeConfiguration? with = null) =>
        BrowserNativeInstallation.Install(toProfile ?? profile, helper, with ?? configuration, manifestDirectory ?? manifests, folder.Path, Root,
            BrowserNativeInstallation.RegistryBases);

    private void Remove(string? manifestDirectory = null) =>
        BrowserNativeInstallation.Remove(manifestDirectory ?? manifests, Root, BrowserNativeInstallation.RegistryBases);

    private static string[] Names(string directory) => [.. new DirectoryInfo(directory).GetFileSystemInfos().Select(entry => entry.Name).Order(StringComparer.Ordinal)];

    private string? Registered(string host)
    {
        using var key = Root.OpenSubKey(host);
        return key?.GetValue("") as string;
    }

    [Fact]
    public void TestInstallWritesConfigurationManifestAndBothRegistrations()
    {
        Assert.Equal([@"Software\Google\Chrome", @"Software\Chromium"], BrowserNativeInstallation.RegistryBases);
        Install();

        // The profile holds the configuration and nothing else: the bridge is not copied on Windows.
        var directory = Path.Combine(profile, "NativeMessagingHosts");
        Assert.Equal(["binding.json"], Names(directory));
        var binding = BrowserNativeInstallation.ConfigurationPath(profile);
        Assert.Equal(Path.Combine(directory, "binding.json"), binding);
        Assert.Equal(configuration, VaultJson.Decode<BrowserNativeConfiguration>(File.ReadAllBytes(binding)));
        var stored = VaultJson.ParseObject(File.ReadAllBytes(binding));
        Assert.NotNull(stored);
        Assert.Equal(["extensionOrigin", "socketPath", "token"], stored.Select(pair => pair.Key).Order(StringComparer.Ordinal));
        // What the bridge insists on: the user's own plain file that nobody else may open.
        Assert.Equal(PathKind.File, PlatformFiles.GetKind(binding));
        Assert.True(PlatformFiles.IsOwnedByCurrentUser(binding));
        Assert.True(PlatformFiles.IsRestrictedToCurrentUser(binding));
        Assert.True(new FileInfo(binding).Length < 4096);

        // The manifest, byte for byte: sorted keys, Swift's JSON escaping.
        var manifest = BrowserNativeInstallation.ManifestPath(manifests);
        Assert.Equal(Path.Combine(manifests, "local.vault.browser.json"), manifest);
        Assert.Equal("{\"allowed_origins\":[\"chrome-extension:\\/\\/" + new string('a', 32) + "\\/\"],\"description\":\"Vault account password manager\","
            + "\"name\":\"local.vault.browser\",\"path\":\"" + helper.Replace(@"\", @"\\", StringComparison.Ordinal) + "\",\"type\":\"stdio\"}",
            File.ReadAllText(manifest, Encoding.UTF8));
        // The token never leaves the profile.
        Assert.DoesNotContain(configuration.Token, File.ReadAllText(manifest, Encoding.UTF8), StringComparison.Ordinal);
        Assert.DoesNotContain(configuration.Token, BrowsingTestSupport.Dump(Root), StringComparison.Ordinal);

        Assert.Equal(manifest, Registered(Chrome));
        Assert.Equal(manifest, Registered(Chromium));
        Assert.Equal(
            "\\Software\n"
            + "\\Software\\Chromium\n"
            + "\\Software\\Chromium\\NativeMessagingHosts\n"
            + "\\Software\\Chromium\\NativeMessagingHosts\\local.vault.browser\n"
            + "\\Software\\Chromium\\NativeMessagingHosts\\local.vault.browser @ = String " + manifest + "\n"
            + "\\Software\\Chromium\\NativeMessagingHosts\\local.vault.browser @VaultCreatedKeys = MultiString [Software\\Chromium|Software\\Chromium\\NativeMessagingHosts]\n"
            + "\\Software\\Chromium\\NativeMessagingHosts\\local.vault.browser @VaultOwned = DWord 1\n"
            + "\\Software\\Google\n"
            + "\\Software\\Google\\Chrome\n"
            + "\\Software\\Google\\Chrome\\NativeMessagingHosts\n"
            + "\\Software\\Google\\Chrome\\NativeMessagingHosts\\local.vault.browser\n"
            + "\\Software\\Google\\Chrome\\NativeMessagingHosts\\local.vault.browser @ = String " + manifest + "\n"
            + "\\Software\\Google\\Chrome\\NativeMessagingHosts\\local.vault.browser @VaultCreatedKeys = MultiString [Software|Software\\Google|Software\\Google\\Chrome|Software\\Google\\Chrome\\NativeMessagingHosts]\n"
            + "\\Software\\Google\\Chrome\\NativeMessagingHosts\\local.vault.browser @VaultOwned = DWord 1\n",
            BrowsingTestSupport.Dump(Root));
    }

    [Fact]
    public void TestInstallAndRemoveCanBeRepeatedAndRemoveLeavesNothing()
    {
        Remove(); // nothing installed: nothing happens
        Assert.Equal("", BrowsingTestSupport.Dump(Root));
        Install();
        var once = BrowsingTestSupport.Dump(Root);
        var manifest = BrowserNativeInstallation.ManifestPath(manifests);
        var written = File.GetLastWriteTimeUtc(manifest);
        // A second profile, a new token for the first: the registration and the manifest stay as they are.
        var second = Directory.CreateDirectory(folder.File("Profile Two")).FullName;
        Install(second, with: configuration with { Token = "second" });
        Install(with: configuration with { Token = "rotated" });
        Assert.Equal(once, BrowsingTestSupport.Dump(Root));
        Assert.Equal(written, File.GetLastWriteTimeUtc(manifest));
        Assert.Equal("rotated", VaultJson.Decode<BrowserNativeConfiguration>(File.ReadAllBytes(BrowserNativeInstallation.ConfigurationPath(profile))).Token);
        Assert.Equal("second", VaultJson.Decode<BrowserNativeConfiguration>(File.ReadAllBytes(BrowserNativeInstallation.ConfigurationPath(second))).Token);
        Assert.True(PlatformFiles.IsRestrictedToCurrentUser(BrowserNativeInstallation.ConfigurationPath(profile)));
        // No staging file is left next to the configuration.
        Assert.Equal(["binding.json"], Names(Path.Combine(profile, "NativeMessagingHosts")));
        Assert.Equal(["local.vault.browser.json"], Names(manifests));

        Remove();
        Assert.Equal("", BrowsingTestSupport.Dump(Root)); // every key Vault created is gone, "Software" included
        Assert.False(File.Exists(manifest));
        Remove();
        Assert.Equal("", BrowsingTestSupport.Dump(Root));
        Remove(folder.File("never created"));
        // And it comes back the same.
        Install();
        Assert.Equal(once, BrowsingTestSupport.Dump(Root));
        Remove();
        Assert.Equal("", BrowsingTestSupport.Dump(Root));
    }

    [Fact]
    public void TestRemoveKeepsEveryKeyAndValueVaultDidNotWrite()
    {
        // What a PC with Chrome and another password manager looks like before Vault comes.
        using (var other = Root.CreateSubKey(@"Software\Google\Chrome\NativeMessagingHosts\com.other.manager"))
        {
            other.SetValue("", @"C:\Other\manifest.json");
        }
        using (var chrome = Root.CreateSubKey(@"Software\Google\Chrome"))
        {
            chrome.SetValue("UsageStatsInSample", 0, RegistryValueKind.DWord);
        }
        using (var unrelated = Root.CreateSubKey(@"Software\Unrelated")) unrelated.SetValue("Keep", "me");
        var before = BrowsingTestSupport.Dump(Root);

        Install();
        using (var host = Root.OpenSubKey(Chrome))
        {
            Assert.NotNull(host);
            Assert.Empty(Assert.IsType<string[]>(host.GetValue(BrowserNativeInstallation.CreatedValue))); // every key on the way was there
        }
        using (var host = Root.OpenSubKey(Chromium))
        {
            Assert.NotNull(host);
            Assert.Equal([@"Software\Chromium", @"Software\Chromium\NativeMessagingHosts"], Assert.IsType<string[]>(host.GetValue(BrowserNativeInstallation.CreatedValue)));
        }
        Remove();
        Assert.Equal(before, BrowsingTestSupport.Dump(Root));

        // Chromium is installed after Vault registered and puts its own things under the key Vault created.
        Install();
        using (var chromium = Root.CreateSubKey(@"Software\Chromium")) chromium.SetValue("pv", "159.0");
        using (var foreign = Root.CreateSubKey(@"Software\Chromium\NativeMessagingHosts\com.other.manager")) foreign.SetValue("", @"C:\Other\manifest.json");
        Remove();
        Assert.Equal(before
            .Replace("\\Software\\Google\n", "\\Software\\Chromium\n\\Software\\Chromium @pv = String 159.0\n\\Software\\Chromium\\NativeMessagingHosts\n"
                + "\\Software\\Chromium\\NativeMessagingHosts\\com.other.manager\n\\Software\\Chromium\\NativeMessagingHosts\\com.other.manager @ = String C:\\Other\\manifest.json\n\\Software\\Google\n",
                StringComparison.Ordinal),
            BrowsingTestSupport.Dump(Root));
    }

    [Fact]
    public void TestAnotherProgramsRegistrationUnderVaultsNameIsNeverOverwrittenOrDeleted()
    {
        using (var foreign = Root.CreateSubKey(Chromium)) foreign.SetValue("", @"C:\Somebody Else\local.vault.browser.json");
        var before = BrowsingTestSupport.Dump(Root);
        // Chrome would start somebody else's program under Vault's name: refuse, and write nothing at all.
        Assert.Equal(AssistError.Unavailable, Assert.Throws<AssistError>(() => Install()));
        Assert.Equal(before, BrowsingTestSupport.Dump(Root));
        Assert.False(Directory.Exists(Path.Combine(profile, "NativeMessagingHosts")));
        Assert.False(Directory.Exists(manifests));
        Remove();
        Assert.Equal(before, BrowsingTestSupport.Dump(Root));

        // A key without Vault's mark that already names Vault's manifest works, and stays exactly as it is.
        var manifest = BrowserNativeInstallation.ManifestPath(manifests);
        using (var foreign = Root.CreateSubKey(Chromium)) foreign.SetValue("", manifest.ToUpperInvariant());
        Install();
        Assert.Equal(manifest.ToUpperInvariant(), Registered(Chromium));
        using (var host = Root.OpenSubKey(Chromium)) Assert.Equal([""], host!.GetValueNames());
        Assert.Equal(manifest, Registered(Chrome));
        Remove();
        Assert.Equal(manifest.ToUpperInvariant(), Registered(Chromium));
        Assert.Null(Registered(Chrome));
        using (var google = Root.OpenSubKey(@"Software\Google")) Assert.Null(google);
        // A key with no value at all is somebody's too.
        Root.DeleteSubKeyTree("Software");
        using (var empty = Root.CreateSubKey(Chrome)) { }
        Assert.Equal(AssistError.Unavailable, Assert.Throws<AssistError>(() => Install()));
        Assert.Null(Registered(Chromium));
    }

    [Fact]
    public void TestVaultsOwnRegistrationFollowsTheDataFolder()
    {
        Install();
        // Vault's data folder moved: the registration is Vault's own and follows.
        var moved = folder.File("Moved Data");
        Install(manifestDirectory: moved);
        Assert.Equal(BrowserNativeInstallation.ManifestPath(moved), Registered(Chrome));
        Assert.Equal(BrowserNativeInstallation.ManifestPath(moved), Registered(Chromium));
        Assert.True(File.Exists(BrowserNativeInstallation.ManifestPath(moved)));
        // The record of which keys Vault created is kept, so removal is still complete.
        Remove(moved);
        Assert.Equal("", BrowsingTestSupport.Dump(Root));
        Assert.False(File.Exists(BrowserNativeInstallation.ManifestPath(moved)));
    }

    [Fact]
    public void TestRemoveNeverDeletesWhatTheRecordedListDoesNotJustify()
    {
        Install();
        using (var precious = Root.CreateSubKey(@"Software\Precious")) { }
        using (var deep = Root.CreateSubKey(@"Other\Empty")) { }
        // Somebody edits Vault's record to make Vault delete other keys.
        using (var host = Root.OpenSubKey(Chromium, writable: true))
        {
            host!.SetValue(BrowserNativeInstallation.CreatedValue,
                new[] { @"Software\Precious", @"Other\Empty", "Other", @"Software\Chromium", @"Software\Chromium\NativeMessagingHosts", "Software" }, RegistryValueKind.MultiString);
        }
        // Somebody puts a key below Vault's own.
        using (var below = Root.CreateSubKey(Chrome + @"\Below")) below.SetValue("x", "y");
        Remove();
        Assert.Equal(
            "\\Other\n"
            + "\\Other\\Empty\n"
            + "\\Software\n"
            + "\\Software\\Google\n"
            + "\\Software\\Google\\Chrome\n"
            + "\\Software\\Google\\Chrome\\NativeMessagingHosts\n"
            + "\\Software\\Google\\Chrome\\NativeMessagingHosts\\local.vault.browser\n"
            + "\\Software\\Google\\Chrome\\NativeMessagingHosts\\local.vault.browser\\Below\n"
            + "\\Software\\Google\\Chrome\\NativeMessagingHosts\\local.vault.browser\\Below @x = String y\n"
            + "\\Software\\Precious\n",
            BrowsingTestSupport.Dump(Root));
    }

    [Fact]
    public async Task TestInstallRefusesAMissingBridgeALinkedProfileAndIncompletePaths()
    {
        var missing = folder.File("missing.exe");
        Assert.Equal(AssistError.Unavailable, Assert.Throws<AssistError>(() =>
            BrowserNativeInstallation.Install(profile, missing, configuration, manifests, folder.Path, Root, BrowserNativeInstallation.RegistryBases)));
        Assert.Equal(AssistError.Unavailable, Assert.Throws<AssistError>(() =>
            BrowserNativeInstallation.Install(profile, folder.Path, configuration, manifests, folder.Path, Root, BrowserNativeInstallation.RegistryBases)));
        Assert.Equal(AssistError.Unavailable, Assert.Throws<AssistError>(() =>
            BrowserNativeInstallation.Install(profile, "VaultBrowserBridge.exe", configuration, manifests, folder.Path, Root, BrowserNativeInstallation.RegistryBases)));
        Assert.Equal(AssistError.Unavailable, Assert.Throws<AssistError>(() =>
            BrowserNativeInstallation.Install(profile, helper, configuration, "Vault Data", folder.Path, Root, BrowserNativeInstallation.RegistryBases)));
        // A link to the bridge is not the bridge.
        var linked = folder.File("linked.exe");
        try
        {
            _ = File.CreateSymbolicLink(linked, helper);
            Assert.Equal(AssistError.Unavailable, Assert.Throws<AssistError>(() =>
                BrowserNativeInstallation.Install(profile, linked, configuration, manifests, folder.Path, Root, BrowserNativeInstallation.RegistryBases)));
        }
        catch (IOException) { } // Creating a symbolic link needs a privilege or developer mode; a PC without either skips this part.
        catch (UnauthorizedAccessException) { }

        // The profile's NativeMessagingHosts folder was replaced by a link to a folder somebody else can read.
        var elsewhere = Directory.CreateDirectory(folder.File("elsewhere")).FullName;
        using var junction = await BrowsingTestSupport.CreateJunctionAsync(Path.Combine(profile, "NativeMessagingHosts"), elsewhere);
        Assert.Equal(AssistError.Unavailable, Assert.Throws<AssistError>(() => Install()));
        Assert.Empty(Directory.GetFileSystemEntries(elsewhere));
        Assert.Equal("", BrowsingTestSupport.Dump(Root));
        Assert.False(Directory.Exists(manifests));
    }
}
