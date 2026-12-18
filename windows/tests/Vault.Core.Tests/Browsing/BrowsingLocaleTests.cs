using System.Text;

namespace Vault.Core.Tests;

/// <summary>What the port of BrowserLocale adds or has to decide for itself on Windows.</summary>
public sealed class BrowsingLocaleTests
{
    private static readonly string Key = new('a', 64);

    [Fact]
    public void TestSavedLocationsWithAnEmptyEntryAreRefusedWhole()
    {
        using var folder = new TempDirectory();
        var cache = new ProxyLocationCache(folder.File("locations.json"));
        var good = "\"" + Key + "\":{\"countryCode\":\"DE\",\"timeZone\":\"Europe/Berlin\",\"language\":\"de-DE\"}";
        File.WriteAllText(cache.File, "{" + good + "}", new UTF8Encoding(false));
        Assert.Equal("de-DE", Assert.Single(cache.Load()).Value.Language);
        // JSONDecoder on the Mac gives up on the whole file when one entry cannot be read; so does this.
        var other = new string('b', 64);
        foreach (var bad in new[]
        {
            "null",
            "{\"countryCode\":null,\"timeZone\":\"Europe/Berlin\",\"language\":\"de-DE\"}",
            "{\"countryCode\":\"DE\",\"timeZone\":null,\"language\":\"de-DE\"}",
            "{\"countryCode\":\"DE\",\"timeZone\":\"Europe/Berlin\",\"language\":null}",
            "{\"countryCode\":\"DE\",\"timeZone\":\"Europe/Berlin\"}",
            "{\"countryCode\":7,\"timeZone\":\"Europe/Berlin\",\"language\":\"de-DE\"}",
            "[]",
            "\"DE\"",
        })
        {
            File.WriteAllText(cache.File, "{" + good + ",\"" + other + "\":" + bad + "}", new UTF8Encoding(false));
            Assert.True(cache.Load().Count == 0, bad);
        }
        foreach (var whole in new[] { "null", "[]", "", "{", "7" })
        {
            File.WriteAllText(cache.File, whole, new UTF8Encoding(false));
            Assert.True(cache.Load().Count == 0, whole);
        }
        // An entry that is whole but not valid is only left out.
        File.WriteAllText(cache.File, "{" + good + ",\"" + other + "\":{\"countryCode\":\"Germany\",\"timeZone\":\"Europe/Berlin\",\"language\":\"de-DE\"}}", new UTF8Encoding(false));
        Assert.Equal(Key, Assert.Single(cache.Load()).Key);
    }

    [Fact]
    public void TestWindowsLaunchValuesCarryTheLanguageAndNeverTheTimeZoneVariable()
    {
        var locale = BrowserLocale.Create("jp", "Asia/Tokyo");
        Assert.NotNull(locale);
        Assert.Equal(["--lang=ja-JP", "--vault-locale=ja-JP@Asia/Tokyo"], locale.LaunchArguments);
        // Chrome on Windows ignores TZ; the C runtime of other programs would misread an IANA name in it.
        Assert.Empty(locale.Environment);
        Assert.Equal("ja-JP,ja,en-US,en", locale.AcceptLanguages);
        // Swift's uppercased() makes two letters of these single characters, and the country check then accepts them.
        Assert.Equal("SS", BrowserLocale.Create("ß", "Africa/Juba")?.CountryCode);
        Assert.Equal("FI", BrowserLocale.Create("ﬁ", "Europe/Helsinki")?.CountryCode);
        // A line end after the code is no part of a country code.
        Assert.Null(BrowserLocale.Create("DE\n", "Europe/Berlin"));
        Assert.Null(BrowserLocale.Create("DE", "Europe/Berlin\n"));
        // A zone this Windows may not know yet still counts when it is a regular zone name; anything else does not.
        Assert.NotNull(BrowserLocale.Create("UA", "Europe/Kyiv"));
        Assert.Null(BrowserLocale.Create("UA", "Nowhere/Kyiv"));
        Assert.Null(BrowserLocale.Create("UA", "Kyiv"));
    }
}
