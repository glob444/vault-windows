using System.Text;
using System.Text.Json.Nodes;

namespace Vault.Core.Tests;

/// <summary>Port of Tests/VaultCoreTests/ConfirmationDetailsTests.swift.</summary>
public class ConfirmationDetailsTests
{
    [Fact]
    public void TestDetailsRequestBindsAccountAndConfirmationWithCorrectTag()
    {
        var session = new WebSession { SteamID = "76561198000000001", AccessToken = "test-token", RefreshToken = "test-refresh" };
        var client = new SteamConfirmations(session, new byte[] { 1, 2, 3 }, deviceID: "android:test");
        var confirmation = new Confirmation { Id = "123456789", Nonce = "987", Type = 2 };
        var request = client.DetailsRequest(confirmation, time: 1700000000);
        var parts = SwiftURLComponents.Parse(request.Url.OriginalString);
        Assert.NotNull(parts);
        var query = parts.QueryItems!.ToDictionary(item => item.Name, item => item.Value!);
        Assert.Equal("steamcommunity.com", parts.Host);
        Assert.Equal("/mobileconf/detailspage/123456789", parts.Path);
        Assert.Equal(session.SteamID, query["a"]);
        Assert.Equal("details", query["tag"]);
        Assert.Equal(SteamGuard.ConfirmationKey(new byte[] { 1, 2, 3 }, time: 1700000000, tag: "details"), query["k"]);
        Assert.Equal(session.CookieHeader, request.Value(forHTTPHeaderField: "Cookie"));
        Assert.DoesNotContain("test-token", request.Url.OriginalString, StringComparison.Ordinal);
        _ = Assert.ThrowsAny<Exception>(() => client.DetailsRequest(new Confirmation { Id = "../ajaxop", Nonce = "1", Type = 2 }, time: 1));
    }

    [Fact]
    public void TestDetailPageAndLegacyJSONKeepFullTradeMarkup()
    {
        var html = """<div class="mobileconf_details"><div class="tradeoffer">You give: Key<br>You receive: Metal</div></div>""";
        var page = ConfirmationDetails.Parse(Encoding.UTF8.GetBytes(html), responseURL: null);
        Assert.Equal(html, page.Html);
        var json = VaultJson.Serialize(new JsonObject { ["success"] = true, ["html"] = html });
        Assert.Equal(page, ConfirmationDetails.Parse(json, responseURL: null));
        Assert.Contains(html, page.ReadOnlyHTML, StringComparison.Ordinal);
        Assert.Contains("script-src 'none'", page.ReadOnlyHTML, StringComparison.Ordinal);
        Assert.Contains("form-action 'none'", page.ReadOnlyHTML, StringComparison.Ordinal);
        Assert.Contains("connect-src 'none'", page.ReadOnlyHTML, StringComparison.Ordinal);
        Assert.True(page.ReadOnlyHTML.IndexOf("Content-Security-Policy", StringComparison.Ordinal) < page.ReadOnlyHTML.IndexOf("mobileconf_details", StringComparison.Ordinal));
    }

    [Fact]
    public void TestExpiredMissingAndInvalidResponsesAreNotRenderedAsDetails()
    {
        Assert.Equal(SteamWebError.SessionExpired,
            Assert.Throws<SteamWebError>(() => ConfirmationDetails.Parse("""{"success":false,"needauth":true}"""u8, responseURL: null)));
        Assert.Equal(SteamWebError.SessionExpired,
            Assert.Throws<SteamWebError>(() => ConfirmationDetails.Parse("<div>Sign in</div>"u8, responseURL: new Uri("https://steamcommunity.com/login/home/"))));
        foreach (var body in new[] { "", "<html>Steam error</html>", """{"success":false,"message":"Gone"}""" })
        {
            _ = Assert.ThrowsAny<Exception>(() => ConfirmationDetails.Parse(Encoding.UTF8.GetBytes(body), responseURL: null));
        }
    }
}
