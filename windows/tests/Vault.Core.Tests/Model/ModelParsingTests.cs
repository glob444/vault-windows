using System.Text;

namespace Vault.Core.Tests;

/// <summary>SteamIdentity, NaturalOrder, GroupLogo, SwiftURLComponents and the page policies, including malformed input.</summary>
public sealed class ModelParsingTests
{
    private const ulong Example = 76561197960287930; // STEAM_0:0:11101 = [U:1:22202]

    // MARK: SteamIdentity

    [Fact]
    public void SteamIdentityReadsEveryFormAtItsLimits()
    {
        const ulong last = SteamIdentity.IndividualBase + uint.MaxValue;
        Assert.Equal(Example, SteamIdentity.Id64("  76561197960287930\n"));
        Assert.Equal(Example, SteamIdentity.Id64("profile: 76561197960287930."));
        Assert.Equal(Example, SteamIdentity.Id64("-76561197960287930-"));
        Assert.Equal(Example, SteamIdentity.Id64("HTTPS://STEAMCOMMUNITY.COM/TRADEOFFER/NEW/?PARTNER=22202&TOKEN=X"));
        Assert.Equal(Example, SteamIdentity.Id64("x?a=1&partner=22202"));
        Assert.Equal(last, SteamIdentity.Id64("?partner=4294967295"));
        Assert.Null(SteamIdentity.Id64("?partner=4294967296"));
        Assert.Null(SteamIdentity.Id64("?partner=0"));
        Assert.Null(SteamIdentity.Id64("?partner=12345678901"));
        Assert.Null(SteamIdentity.Id64("partner=22202"));
        Assert.Equal(last, SteamIdentity.Id64("STEAM_0:1:2147483647"));
        Assert.Null(SteamIdentity.Id64("STEAM_0:1:2147483648"));
        Assert.Null(SteamIdentity.Id64("STEAM_0:0:0"));
        Assert.Equal(SteamIdentity.IndividualBase + 1, SteamIdentity.Id64("STEAM_5:1:0"));
        Assert.Null(SteamIdentity.Id64("STEAM_6:1:0"));
        Assert.Null(SteamIdentity.Id64("xSTEAM_0:0:11101"));
        Assert.Equal(last, SteamIdentity.Id64("[U:1:4294967295]"));
        Assert.Null(SteamIdentity.Id64("[U:1:0]"));
        Assert.Null(SteamIdentity.Id64("[U:1:4294967296]"));
        Assert.Null(SteamIdentity.Id64("76561197960265728"));
        Assert.Equal(76561199999999999UL, SteamIdentity.Id64("76561199999999999"));
        Assert.Null(SteamIdentity.Id64("76561202255233023")); // individual, but not the 7656119 pattern
        Assert.Null(SteamIdentity.Id64("a76561197960287930"));
        Assert.Null(SteamIdentity.Id64("765611979602879301"));
    }

    [Fact]
    public void SteamIdentityBareAccountNumbers()
    {
        Assert.Equal(Example, SteamIdentity.Id64(" 22202 ", bareAccountNumber: true));
        Assert.Equal(SteamIdentity.IndividualBase + 1, SteamIdentity.Id64("0000000001", bareAccountNumber: true));
        Assert.Equal(SteamIdentity.IndividualBase + uint.MaxValue, SteamIdentity.Id64("4294967295", bareAccountNumber: true));
        foreach (var text in new[] { "0", "4294967296", "00000000001", "22 202", "+22202", "٢٢٢٠٢", "２２２０２", "22202x", "1́" })
        {
            Assert.Null(SteamIdentity.Id64(text, bareAccountNumber: true));
        }
        // A real ID found elsewhere in the text wins over reading it all as digits.
        Assert.Equal(Example, SteamIdentity.Id64("76561197960287930", bareAccountNumber: true));
    }

    [Fact]
    public void SteamIdentityMatchesCaseInsensitivelyAsICUDoes()
    {
        // ICU's case-insensitive [a-z] also holds ſ (U+017F) and the Kelvin sign (U+212A), so they count as
        // letters next to a number, and as part of a custom name.
        Assert.Null(SteamIdentity.Id64("ſ76561197960287930"));
        Assert.Null(SteamIdentity.Id64("76561197960287930K"));
        Assert.Equal(Example, SteamIdentity.Id64("ſteam_0:0:11101")); // ICU folds ſ to s
        Assert.Equal("ſamKate", SteamIdentity.Vanity("steamcommunity.com/id/ſamKate/"));
        Assert.Equal(new[] { "id:ſamkate" }.ToValueSet(), SteamIdentity.Keys("steamcommunity.com/id/ſamKate"));
        Assert.Equal("https://steamcommunity.com/id/%C5%BFam%E2%84%AAate", SteamIdentity.ProfileURL("steamcommunity.com/id/ſamKate")!.OriginalString);
        Assert.Null(SteamIdentity.Vanity("steamcommunity.com/id/é"));
        Assert.Equal("Some_Trader-1", SteamIdentity.Vanity("STEAMCOMMUNITY.COM/ID/Some_Trader-1é"));
    }

    [Fact]
    public void SteamIdentityKeysCollectEveryAccountOnce()
    {
        Assert.Equal(new[] { "64:76561197960287930", "64:76561197960287931", "id:trader" }.ToValueSet(),
            SteamIdentity.Keys("76561197960287930, STEAM_0:0:11101, [U:1:22203] and https://steamcommunity.com/id/Trader"));
        Assert.Equal(Example, SteamIdentity.Id64("[U:1:22203] then 76561197960287930")); // SteamID64s are looked for first
        Assert.Equal(Example, SteamIdentity.Id64("76561197960287930 then [U:1:22203]"));
        Assert.True(SteamIdentity.Keys("").IsEmpty);
        Assert.True(SteamIdentity.Keys("22202").IsEmpty);
        Assert.Equal(new[] { "64:76561197960287930" }.ToValueSet(), SteamIdentity.Keys("22202", bareAccountNumber: true));
        Assert.Equal("First", SteamIdentity.Vanity("steamcommunity.com/id/First steamcommunity.com/id/Second"));
    }

    [Fact]
    public void SteamIdentityProfileURLs()
    {
        Assert.Equal("https://steamcommunity.com/profiles/76561197960287930", SteamIdentity.ProfileURL("22202")!.OriginalString);
        Assert.Equal("https://steamcommunity.com/id/Trader", SteamIdentity.ProfileURL("  https://steamcommunity.com/id/Trader/home ")!.OriginalString);
        Assert.Equal("https://example.test/u", SteamIdentity.ProfileURL("  https://example.test/u \n")!.OriginalString);
        Assert.Equal("HTTP://Example.test", SteamIdentity.ProfileURL("HTTP://Example.test")!.OriginalString);
        Assert.Equal("https://steamcommunity.com/market/listings/440/Mann%20Co.%20Key", SteamIdentity.ProfileURL("https://steamcommunity.com/market/listings/440/Mann Co. Key")!.OriginalString);
        foreach (var text in new[] { "", "   ", "hello", "Trader", "ftp://example.test/u", "https://", "https:///path", "mailto:a@b.test", "https://exa mple.test:x/" })
        {
            Assert.Null(SteamIdentity.ProfileURL(text));
        }
    }

    [Fact]
    public void SteamIdentityFormats()
    {
        Assert.Equal(("STEAM_0:1:0", "[U:1:1]", 1UL), SteamIdentity.Formats(SteamIdentity.IndividualBase + 1));
        Assert.Equal(("STEAM_0:1:2147483647", "[U:1:4294967295]", (ulong)uint.MaxValue), SteamIdentity.Formats(SteamIdentity.IndividualBase + uint.MaxValue));
        Assert.Null(SteamIdentity.Formats(SteamIdentity.IndividualBase));
        Assert.Null(SteamIdentity.Formats(SteamIdentity.IndividualBase + uint.MaxValue + 1));
        Assert.Null(SteamIdentity.Formats(0));
        Assert.Null(SteamIdentity.Formats(ulong.MaxValue));
        var formats = SteamIdentity.Formats(Example)!.Value;
        Assert.Equal(Example, SteamIdentity.Id64(formats.Steam2));
        Assert.Equal(Example, SteamIdentity.Id64(formats.Steam3));
    }

    // MARK: NaturalOrder

    [Fact]
    public void NaturalOrderIgnoresCaseAndReadsNumbers()
    {
        Assert.True(NaturalOrder.Compare("Delta 9", "Delta 10") < 0);
        Assert.True(NaturalOrder.Compare("Delta 10", "Delta 9") > 0);
        Assert.True(NaturalOrder.Compare("file2", "file10") < 0);
        Assert.True(NaturalOrder.Compare("file02", "file1") > 0);
        Assert.True(NaturalOrder.Compare("x 99999999999999999999", "x 100000000000000000000") < 0);
        Assert.True(NaturalOrder.Compare("alpha", "Beta") < 0);
        Assert.True(NaturalOrder.Compare("ALPHA", "beta") < 0);
        Assert.True(NaturalOrder.Compare("Beta", "alpha") > 0);
        Assert.True(NaturalOrder.Compare("", "a") < 0);
        Assert.True(NaturalOrder.Compare("a", "ab") < 0);
        Assert.True(NaturalOrder.Compare("ａb", "ac") < 0);   // width-insensitive
        Assert.True(NaturalOrder.Compare("é", "f") < 0);      // accented letters sort beside their base letter
        Assert.True(NaturalOrder.Compare("e", "é") < 0);
    }

    [Fact]
    public void NaturalOrderBreaksTiesOrdinallySoSortsAreStable()
    {
        Assert.Equal(0, NaturalOrder.Compare("", ""));
        Assert.Equal(0, NaturalOrder.Compare("Delta 9", "Delta 9"));
        Assert.NotEqual(0, NaturalOrder.Compare("a01", "a1"));
        Assert.Equal(-NaturalOrder.Compare("a01", "a1"), NaturalOrder.Compare("a1", "a01"));
        foreach (var (a, b) in new[] { ("alpha", "Alpha"), ("a", "ａ"), ("Main", "MAIN") })
        {
            Assert.NotEqual(0, NaturalOrder.Compare(a, b));
            Assert.Equal(-NaturalOrder.Compare(a, b), NaturalOrder.Compare(b, a));
            Assert.Equal(Math.Sign(string.CompareOrdinal(a, b)), NaturalOrder.Compare(a, b));
        }
        string[] names = ["delta 10", "Alpha", "alpha", "Delta 9", "beta", "ALPHA", "delta 9", "Beta 2", "beta 10"];
        string[] expected = ["ALPHA", "Alpha", "alpha", "beta", "Beta 2", "beta 10", "Delta 9", "delta 9", "delta 10"];
        Assert.Equal(expected, names.Order(NaturalOrder.Comparer));
        Assert.Equal(expected, names.Reverse().Order(NaturalOrder.Comparer));
        Assert.Equal(1, NaturalOrder.Compare("b", "a"));
        Assert.Equal(-1, NaturalOrder.Compare("a", "b"));
    }

    // MARK: GroupLogo

    [Fact]
    public void GroupLogoAcceptsOnlySVGTextWithinTheLimit()
    {
        Assert.Equal("<svg/>", GroupLogo.Markup(Encoding.UTF8.GetBytes(" \n\t<svg/>\r\n ")));
        Assert.Equal("<?xml version=\"1.0\"?><SVG></SVG>", GroupLogo.Markup(Encoding.UTF8.GetBytes("<?xml version=\"1.0\"?><SVG></SVG>")));
        Assert.Equal("text <sVg", GroupLogo.Markup(Encoding.UTF8.GetBytes("text <sVg")));
        Assert.Equal("<ſvg/>", GroupLogo.Markup(Encoding.UTF8.GetBytes("<ſvg/>"))); // Foundation folds ſ to s
        Assert.Equal(GroupLogo.Clover, GroupLogo.Markup(Encoding.UTF8.GetBytes(GroupLogo.Clover)));
        Assert.StartsWith("<svg xmlns=\"http://www.w3.org/2000/svg\"", GroupLogo.Clover, StringComparison.Ordinal);
        Assert.EndsWith("</svg>", GroupLogo.Clover, StringComparison.Ordinal);

        Assert.Equal(GroupLogo.ImportError.NotSVG, Assert.Throws<GroupLogo.ImportError>(() => GroupLogo.Markup(Encoding.UTF8.GetBytes("hello"))));
        Assert.Equal(GroupLogo.ImportError.NotSVG, Assert.Throws<GroupLogo.ImportError>(() => GroupLogo.Markup([])));
        Assert.Equal(GroupLogo.ImportError.NotSVG, Assert.Throws<GroupLogo.ImportError>(() => GroupLogo.Markup(Encoding.UTF8.GetBytes("< svg"))));
        // Not UTF-8.
        Assert.Equal(GroupLogo.ImportError.NotSVG, Assert.Throws<GroupLogo.ImportError>(() => GroupLogo.Markup([.. "<svg>"u8, 0xFF])));
        Assert.Equal(GroupLogo.ImportError.NotSVG, Assert.Throws<GroupLogo.ImportError>(() => GroupLogo.Markup(Encoding.Unicode.GetBytes("<svg/>"))));

        var limit = new byte[GroupLogo.MaxBytes];
        Array.Fill(limit, (byte)' ');
        "<svg/>"u8.CopyTo(limit);
        Assert.Equal("<svg/>", GroupLogo.Markup(limit));
        var over = new byte[GroupLogo.MaxBytes + 1];
        "<svg/>"u8.CopyTo(over);
        var tooLarge = Assert.Throws<GroupLogo.ImportError>(() => GroupLogo.Markup(over));
        Assert.Equal(GroupLogo.ImportError.TooLarge, tooLarge);
        Assert.Equal("That SVG is larger than 512 KB.", tooLarge.Message);
        Assert.Equal("That file is not an SVG image.", GroupLogo.ImportError.NotSVG.Message);
        Assert.NotEqual(GroupLogo.ImportError.TooLarge, GroupLogo.ImportError.NotSVG);
    }

    // MARK: SwiftURLComponents

    [Fact]
    public void URLComponentsSplitsAValidReference()
    {
        var url = SwiftURLComponents.Parse("https://us%20er:p%40ss@Host.test:8080/a%20b/c?x=1&y&=z&+=%2B#frag%21")!;
        Assert.Equal("https", url.Scheme);
        Assert.Equal("us er", url.User);
        Assert.Equal("us%20er", url.PercentEncodedUser);
        Assert.Equal("p@ss", url.Password);
        Assert.Equal("Host.test", url.Host);
        Assert.Equal(8080, url.Port);
        Assert.Equal("/a%20b/c", url.PercentEncodedPath);
        Assert.Equal("/a b/c", url.Path);
        Assert.Equal("x=1&y&=z&+=%2B", url.PercentEncodedQuery);
        Assert.Equal("frag!", url.Fragment);
        Assert.Equal(new SwiftURLQueryItem[] { new("x", "1"), new("y", null), new("", "z"), new("+", "+") }, url.QueryItems!);

        var bare = SwiftURLComponents.Parse("")!;
        Assert.Null(bare.Scheme);
        Assert.Null(bare.Host);
        Assert.Equal("", bare.Path);
        Assert.Null(bare.QueryItems);
        var relative = SwiftURLComponents.Parse("/path?q")!;
        Assert.Null(relative.Scheme);
        Assert.Equal("/path", relative.Path);
        Assert.Equal(new SwiftURLQueryItem[] { new("q", null) }, relative.QueryItems!);
        Assert.Equal("", SwiftURLComponents.Parse("https://")!.Host);
        Assert.Null(SwiftURLComponents.Parse("https://h.test:/")!.Port);
        Assert.Equal(99999, SwiftURLComponents.Parse("https://h.test:99999/")!.Port);
    }

    [Fact]
    public void URLComponentsRejectsWhatRFC3986Rejects()
    {
        foreach (var text in new[]
                 {
                     "https://exa mple.test/", "https://h.test/a b", "https://h.test/?q=a b", "https://h.test/#a#b", "https://h.test/%zz",
                     "https://h.test/%2", "1http://h.test", "ht_tp://h.test", "https://h.test:8o/", "https://[::1/", "https://[::1]x/",
                     "https://bücher.test/", "https://h.test/é", "https://h<.test/", "https://h.test/\"",
                 })
        {
            Assert.Null(SwiftURLComponents.Parse(text));
        }
    }

    [Fact]
    public void URLStringEncodingMatchesMacOS14()
    {
        Assert.Equal("https://h.test/a%20b?q=%C3%BC#x%20y", SwiftURLComponents.EncodingInvalidCharacters("https://h.test/a b?q=ü#x y"));
        Assert.Equal("https://xn--bcher-kva.test/", SwiftURLComponents.EncodingInvalidCharacters("https://bücher.test/"));
        Assert.Equal("https://h.test/%41%25zz%25", SwiftURLComponents.EncodingInvalidCharacters("https://h.test/%41%zz%"));
        Assert.Equal("https://h.test/%F0%9F%98%80", SwiftURLComponents.EncodingInvalidCharacters("https://h.test/😀"));
        Assert.Equal("https://h.test/", SwiftURLComponents.EncodingInvalidCharacters("https://h.test/"));
        Assert.Null(SwiftURLComponents.EncodingInvalidCharacters("ht tp://h.test/"));
        Assert.Null(SwiftURLComponents.EncodingInvalidCharacters("https://h.test:8o/"));
        Assert.Null(SwiftURLComponents.EncodingInvalidCharacters("https://[zz]/"));
    }

    [Fact]
    public void PercentDecodingFailsOnMalformedEscapesAndBytes()
    {
        Assert.Equal("€ x", SwiftURLComponents.PercentDecode("%E2%82%AC x"));
        Assert.Equal("a+b", SwiftURLComponents.PercentDecode("a+b"));
        Assert.Equal("%", SwiftURLComponents.PercentDecode("%25"));
        Assert.Null(SwiftURLComponents.PercentDecode("%FF"));
        Assert.Null(SwiftURLComponents.PercentDecode("%E2%82"));
        Assert.Null(SwiftURLComponents.PercentDecode("%2"));
        Assert.Null(SwiftURLComponents.PercentDecode("100%"));
        Assert.Null(SwiftURLComponents.PercentDecode("%zz"));
    }

    // MARK: Page policies

    [Fact]
    public void ValidationPatternsDoNotAcceptATrailingNewline()
    {
        // BrowserTests: `validAccountName("a\n")` is false, which needs the end of the text, not ICU's `$`.
        Assert.True(BrowserPagePolicy.ValidAccountName("a"));
        Assert.False(BrowserPagePolicy.ValidAccountName("a\n"));
        Assert.True(BrowserPagePolicy.ValidSteamID("76561198000000001"));
        Assert.False(BrowserPagePolicy.ValidSteamID("76561198000000001\n"));
    }
}
