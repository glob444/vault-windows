using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Vault.Core.Tests;

// Port of Tests/VaultCoreTests/BrowserLocaleTests.swift.
//
// Two assertions test a macOS mechanism and are rewritten for the Windows one:
// - testLaunchArgumentsSetLanguageWithoutExtraTabAndForceRelaunch looks for -AppleLanguages and TZ. Chrome on
//   Windows takes the language from --lang and ignores TZ, so the test asserts --lang and an empty environment.
// - testSavedLocationsAreKeyedByRouteAndStoreNoProxySecrets asserts mode 0600. Here the file is asserted to be
//   a plain file owned by the user (see PORTING.md, "Folders under %LOCALAPPDATA% already belong to the user alone").
public sealed partial class BrowserLocaleTests
{
    private static BrowserLocale Locale(string countryCode, string timeZone)
    {
        var locale = BrowserLocale.Create(countryCode, timeZone);
        Assert.NotNull(locale);
        return locale;
    }

    private static JsonObject ReadObject(string file)
    {
        var root = VaultJson.Parse(File.ReadAllBytes(file)) as JsonObject;
        Assert.NotNull(root);
        return root;
    }

    private static int? Number(JsonNode? value) =>
        value is JsonValue item && item.GetValueKind() == JsonValueKind.Number && item.TryGetValue<int>(out var number) ? number : null;

    private static string? Text(JsonNode? value) => value is JsonValue item && item.GetValueKind() == JsonValueKind.String ? item.GetValue<string>() : null;

    [Fact]
    public void TestParsesBothGeoServices()
    {
        var ipinfo = """{"ip":"203.0.113.9","country":"DE","timezone":"Europe/Berlin","loc":"52.5,13.4"}"""u8;
        var ipwho = """{"success":true,"country_code":"br","timezone":{"id":"America/Sao_Paulo"}}"""u8;
        Assert.Equal(BrowserLocale.Create("DE", "Europe/Berlin"), BrowserLocale.Parse(ipinfo));
        var brazil = BrowserLocale.Parse(ipwho);
        Assert.NotNull(brazil);
        Assert.Equal("BR", brazil.CountryCode);
        Assert.Equal("pt-BR", brazil.Language);
        Assert.Null(BrowserLocale.Parse("""{"success":false,"country_code":"DE","timezone":{"id":"Europe/Berlin"}}"""u8));
        Assert.Null(BrowserLocale.Parse("not json"u8));
    }

    [Fact]
    public void TestRejectsUnsafeOrUnknownValues()
    {
        Assert.Null(BrowserLocale.Create("DEU", "Europe/Berlin"));
        Assert.Null(BrowserLocale.Create("DE", "Mars/Olympus"));
        Assert.Null(BrowserLocale.Create("DE", "../../etc/passwd"));
        Assert.Null(BrowserLocale.Create("D1", "Europe/Berlin"));
    }

    [Fact]
    public void TestLanguagesMatchCountry()
    {
        Dictionary<string, (string Language, string Accept)> cases = new()
        {
            ["DE"] = ("de-DE", "de-DE,de,en-US,en"), ["US"] = ("en-US", "en-US,en"), ["FR"] = ("fr-FR", "fr-FR,fr,en-US,en"),
            ["JP"] = ("ja-JP", "ja-JP,ja,en-US,en"), ["IN"] = ("en-IN", "en-IN,en"), ["GB"] = ("en-GB", "en-GB,en"),
        };
        foreach (var (country, expected) in cases)
        {
            var locale = Locale(country, "UTC");
            Assert.Equal(expected.Language, locale.Language);
            Assert.Equal(expected.Accept, locale.AcceptLanguages);
        }
    }

    [Fact]
    public void TestLaunchArgumentsSetLanguageWithoutExtraTabAndForceRelaunch()
    {
        const string profile = @"C:\tmp\profile";
        var germany = Locale("DE", "Europe/Berlin");
        var france = Locale("FR", "Europe/Paris");
        var url = new Uri("https://steamcommunity.com/");
        var args = AccountBrowser.Arguments(profile, null, url, proxyPort: 4000, locale: germany);
        // Windows: --lang where macOS has -AppleLanguages and its value.
        Assert.Contains("--lang=de-DE", args);
        Assert.DoesNotContain("-AppleLanguages", args);
        // Nothing but the page may look like a page to Chrome: every other argument is a switch.
        Assert.All(args.Take(args.Count - 1), argument => Assert.StartsWith("--", argument, StringComparison.Ordinal));
        Assert.Equal(url.OriginalString, args[^1]);
        // Windows: Chrome does not read TZ, so nothing is put into its environment.
        Assert.Empty(germany.Environment);
        var same = AccountBrowser.Arguments(profile, null, url, proxyPort: 4000, locale: germany);
        var moved = AccountBrowser.Arguments(profile, null, url, proxyPort: 4000, locale: france);
        var none = AccountBrowser.Arguments(profile, null, url, proxyPort: 4000);
        Assert.True(AccountBrowser.MatchesNetwork(same, args));
        Assert.False(AccountBrowser.MatchesNetwork(moved, args));
        Assert.False(AccountBrowser.MatchesNetwork(none, args));
    }

    [Fact]
    public void TestPreferencesBlockGeolocationAndKeepChromeSettings()
    {
        using var folder = new TempDirectory();
        var profile = folder.File(Guid.NewGuid().UuidString());
        var file = Path.Combine(profile, "Default", "Preferences");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, """{"browser":{"has_seen_welcome_page":true},"profile":{"name":"Vault","default_content_setting_values":{"notifications":2}}}"""u8.ToArray());
        BrowserLocale.ApplyPreferences(profile, BrowserLocale.Create("DE", "Europe/Berlin"));
        var root = ReadObject(file);
        var section = Assert.IsType<JsonObject>(root["profile"]);
        var defaults = Assert.IsType<JsonObject>(section["default_content_setting_values"]);
        Assert.Equal(2, Number(defaults["geolocation"]));
        Assert.Equal(2, Number(defaults["notifications"]));
        Assert.Equal("Vault", Text(section["name"]));
        Assert.True(root["browser"] is JsonObject browser && browser["has_seen_welcome_page"] is JsonValue seen && seen.GetValueKind() == JsonValueKind.True);
        Assert.Equal("de-DE,de,en-US,en", Text((root["intl"] as JsonObject)?["accept_languages"]));

        BrowserLocale.ApplyPreferences(profile, null);
        var direct = ReadObject(file);
        Assert.False(direct.ContainsKey("intl"), "A direct route must not keep the last proxy's language");
        Assert.Equal(2, Number(((direct["profile"] as JsonObject)?["default_content_setting_values"] as JsonObject)?["geolocation"]));

        File.WriteAllBytes(file, "{broken"u8.ToArray());
        BrowserLocale.ApplyPreferences(profile, null);
        Assert.Equal("{broken", File.ReadAllText(file, Encoding.UTF8)); // Never overwrite a profile Vault cannot parse
    }

    [Fact]
    public void TestPreferencesPinVaultExtensionOnceAndKeepLaterUnpin()
    {
        using var folder = new TempDirectory();
        var profile = folder.File(Guid.NewGuid().UuidString());
        var file = Path.Combine(profile, "Default", "Preferences");
        string extensionID = new('a', 32), other = new('b', 32);
        _ = Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "{\"extensions\":{\"pinned_extensions\":[\"" + other + "\"]}}", new UTF8Encoding(false));
        string[]? Pinned()
        {
            if ((ReadObject(file)["extensions"] as JsonObject)?["pinned_extensions"] is not JsonArray list || list.Any(item => Text(item) is null)) return null;
            return [.. list.Select(item => Text(item)!)];
        }
        BrowserLocale.ApplyPreferences(profile, null, pinExtension: "not-an-extension-id");
        Assert.Equal(new[] { other }, Pinned());
        BrowserLocale.ApplyPreferences(profile, null, pinExtension: extensionID);
        Assert.Equal(new[] { other, extensionID }, Pinned()); // Keeps the user's own pins
        BrowserLocale.ApplyPreferences(profile, null, pinExtension: extensionID);
        Assert.Equal(new[] { other, extensionID }, Pinned());
        // The user unpins Vault in Chrome: later launches must not pin it again.
        File.WriteAllText(file, "{\"extensions\":{\"pinned_extensions\":[]}}", new UTF8Encoding(false));
        BrowserLocale.ApplyPreferences(profile, null, pinExtension: extensionID);
        Assert.Equal(Array.Empty<string>(), Pinned());
    }

    [Fact]
    public async Task TestLookupGoesThroughRelayAndFallsBackToSecondService()
    {
        using var fixture = new ProxyFixture();
        using var relay = new BrowserProxy(fixture.Endpoint("socks_auth"), certificateAuthority: fixture.Certificate);
        try
        {
            string[] urls = ["https://vault-proxy-test.invalid/geo-down", "https://vault-proxy-test.invalid/geo"];
            var locale = await BrowserLocale.LookupAsync(relay.Port, urls, fixture.Certificate);
            Assert.Equal(BrowserLocale.Create("DE", "Europe/Berlin"), locale);
            var paths = fixture.Events.Select(item => item.Text("request")).OfType<string>().ToList();
            Assert.True(paths.Any(path => path.Contains("/geo-down", StringComparison.Ordinal)) && paths.Any(path => GeoPath().IsMatch(path)));
            Assert.Contains(fixture.Events, item => item.Is("socks") && item.Text("host") == "vault-proxy-test.invalid");
            Assert.DoesNotContain(fixture.Events, item => item.Is("DIRECT_LEAK"));
            var down = await BrowserLocale.LookupAsync(relay.Port, [urls[0]], fixture.Certificate);
            Assert.Null(down);
        }
        finally { relay.Stop(); }
    }

    [Fact]
    public async Task TestRestrictedRelayCarriesLookupAndRefusesOtherHosts()
    {
        foreach (var url in BrowserLocale.LookupURLs) Assert.Contains(new Uri(url).Host, BrowserLocale.LookupHosts);
        using var fixture = new ProxyFixture();
        using var allowed = new BrowserProxy(fixture.Endpoint("socks_auth"), certificateAuthority: fixture.Certificate, allowedHosts: ["vault-proxy-test.invalid"]);
        using var denied = new BrowserProxy(fixture.Endpoint("socks_auth"), certificateAuthority: fixture.Certificate, allowedHosts: ["other.invalid"]);
        try
        {
            var found = await BrowserLocale.LookupAsync(allowed.Port, ["https://vault-proxy-test.invalid/geo"], fixture.Certificate);
            Assert.Equal(BrowserLocale.Create("DE", "Europe/Berlin"), found);

            var before = fixture.Events.Count(item => item.ContainsKey("request"));
            var refused = await BrowserLocale.LookupAsync(denied.Port, ["https://vault-proxy-test.invalid/geo"], fixture.Certificate);
            Assert.Null(refused);
            Assert.Equal(before, fixture.Events.Count(item => item.ContainsKey("request"))); // A refused host never reaches the proxy
        }
        finally
        {
            allowed.Stop();
            denied.Stop();
        }
    }

    [Fact]
    public void TestSavedLocationsAreKeyedByRouteAndStoreNoProxySecrets()
    {
        using var folder = new TempDirectory();
        var directory = folder.File(Guid.NewGuid().UuidString());
        var cache = new ProxyLocationCache(Path.Combine(directory, "Proxy Locations.json"));
        var endpoint = new ProxyEndpoint { Kind = ProxyEndpointKind.Socks5, Host = "proxy.example", Port = "1080", Username = "user-country-de", Password = "hunter2" };
        var other = endpoint with { Username = "user-country-fr" };
        var rotated = endpoint with { Password = "new-password" };
        Assert.NotEqual(BrowserLocale.RouteKey(other), BrowserLocale.RouteKey(endpoint));
        Assert.Equal(BrowserLocale.RouteKey(rotated), BrowserLocale.RouteKey(endpoint)); // A new password keeps the same exit
        var locale = Locale("DE", "Europe/Berlin");
        cache.Save(new Dictionary<string, BrowserLocale> { [BrowserLocale.RouteKey(endpoint)] = locale, ["not-a-route-key"] = locale });
        Assert.Equal(new Dictionary<string, BrowserLocale> { [BrowserLocale.RouteKey(endpoint)] = locale }.ToValueDictionary(), cache.Load());
        var stored = File.ReadAllText(cache.File, Encoding.UTF8);
        foreach (var secret in new[] { "proxy.example", "user-country-de", "hunter2" }) Assert.DoesNotContain(secret, stored, StringComparison.Ordinal);
        // Windows: a plain file of the user's, where Swift asserts mode 0600.
        Assert.Equal(PathKind.File, PlatformFiles.GetKind(cache.File));
        Assert.True(PlatformFiles.IsOwnedByCurrentUser(cache.File));
        File.WriteAllText(cache.File, "{\"" + BrowserLocale.RouteKey(other) + "\":{\"countryCode\":\"FR\",\"timeZone\":\"../../x\",\"language\":\"fr-FR\"}}", new UTF8Encoding(false));
        Assert.Equal(ValueDictionary<string, BrowserLocale>.Empty, cache.Load()); // Tampered entries are dropped
    }

    // Swift: "/geo(\\s|$)". The request line continues after the path, so the end of the text never decides here.
    [GeneratedRegex(@"/geo(\s|\z)", RegexOptions.CultureInvariant)]
    private static partial Regex GeoPath();
}
