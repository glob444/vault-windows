namespace Vault.Core.Tests;

// Port of Tests/VaultCoreTests/SteamCaptureTests.swift. Swift's XCTAssertThrowsError names no error; each
// assertion here names the one the code throws.
public sealed class SteamCaptureTests
{
    [Fact]
    public void TestWalletCaptureIsLimitedToTheExactHTTPSStorePage()
    {
        var page = BrowserAction.RedeemWalletCode.Url().OriginalString;
        Assert.Equal("https://store.steampowered.com/account/redeemwalletcode", page);
        Assert.Equal("https://store.steampowered.com/buyitem/440/5050/1", BrowserAction.BackpackExpanders.Url().OriginalString);
        Assert.Equal(SteamDetail.WalletCode, SteamCapturePolicy.Detail(page + "?l=turkish"));
        Assert.Equal("AAAAA-BBBBB-CCCCC", SteamCapturePolicy.ValidatedValue(" aaaaa-bbbbb-ccccc ", SteamDetail.WalletCode, page, "76561198000000001"));
        foreach (var invalidPage in new[] { page.Replace("https:", "http:", StringComparison.Ordinal), page + "#fragment", page + "/other",
                     "https://steamcommunity.com/account/redeemwalletcode", "https://store.steampowered.com.evil.test/account/redeemwalletcode" })
        {
            Assert.Null(SteamCapturePolicy.Detail(invalidPage));
        }
        foreach (var value in new[] { "short", "AAAAA\nBBBBB\nCCCCC", "<script>alert(1)</script>", new string('A', 65) })
        {
            Assert.Equal(AssistError.Denied, Assert.Throws<AssistError>(() => SteamCapturePolicy.ValidatedValue(value, SteamDetail.WalletCode, page, "76561198000000001")));
        }
    }

    [Fact]
    public void TestExpanderQuantityPagesAreAClosedSetOfLaunchPages()
    {
        foreach (var quantity in BrowserActionExtensions.ExpanderQuantities)
        {
            var url = BrowserActionExtensions.BackpackExpandersURL(quantity).OriginalString;
            Assert.Equal($"https://store.steampowered.com/buyitem/440/5050/{quantity}", url);
            Assert.True(BrowserActionExtensions.IsLaunchPage(url), url);
        }
        Assert.Equal(Enumerable.Range(1, 10), BrowserActionExtensions.ExpanderQuantities);
        // Out-of-range quantities clamp instead of building a new page.
        Assert.Equal(BrowserActionExtensions.BackpackExpandersURL(1), BrowserActionExtensions.BackpackExpandersURL(0));
        Assert.Equal(BrowserActionExtensions.BackpackExpandersURL(10), BrowserActionExtensions.BackpackExpandersURL(99));
        foreach (var action in SwiftEnum.AllCases<BrowserAction>()) Assert.True(BrowserActionExtensions.IsLaunchPage(action.Url().OriginalString), action.RawValue());
        foreach (var bad in new[] { "https://store.steampowered.com/buyitem/440/5050/0", "https://store.steampowered.com/buyitem/440/5050/11",
                     "https://store.steampowered.com/buyitem/440/5050/5?x=1", "https://store.steampowered.com/buyitem/440/5051/5",
                     "http://store.steampowered.com/buyitem/440/5050/5", "https://store.steampowered.com/", "https://evil.test/" })
        {
            Assert.False(BrowserActionExtensions.IsLaunchPage(bad), bad);
        }
        var tokens = new BrowserCaptureTokens(new string('a', 32));
        var five = BrowserActionExtensions.BackpackExpandersURL(5).OriginalString;
        _ = tokens.Issue(new AssistBinding(Guid.NewGuid(), "account_one", "76561198000000001", five));
        Assert.Equal(AssistError.InvalidConfiguration, Assert.Throws<AssistError>(() =>
            tokens.Issue(new AssistBinding(Guid.NewGuid(), "account_one", "76561198000000001", "https://store.steampowered.com/buyitem/440/5050/11"))));
    }

    [Fact]
    public void TestGameKeyCaptureIsLimitedToTheExactHTTPSActivationPage()
    {
        var page = BrowserAction.ActivateGameKey.Url().OriginalString;
        Assert.Equal("https://store.steampowered.com/account/registerkey", page);
        Assert.Equal(SteamDetail.GameKey, SteamCapturePolicy.Detail(page + "?l=turkish"));
        Assert.Equal("AAAAA-BBBBB-CCCCC", SteamCapturePolicy.ValidatedValue(" aaaaa-bbbbb-ccccc ", SteamDetail.GameKey, page, "76561198000000001"));
        foreach (var invalidPage in new[] { page.Replace("https:", "http:", StringComparison.Ordinal), page + "#fragment", page + "/other",
                     "https://steamcommunity.com/account/registerkey", "https://store.steampowered.com.evil.test/account/registerkey" })
        {
            Assert.Null(SteamCapturePolicy.Detail(invalidPage));
        }
        foreach (var value in new[] { "short", "AAAAA\nBBBBB\nCCCCC", "<script>alert(1)</script>", new string('A', 65) })
        {
            Assert.Equal(AssistError.Denied, Assert.Throws<AssistError>(() => SteamCapturePolicy.ValidatedValue(value, SteamDetail.GameKey, page, "76561198000000001")));
        }
    }

    private const string SteamID = "76561198000000001";
    private const string ApiKey = "0123456789ABCDEF0123456789ABCDEF";
    private const string TradeURL = "https://steamcommunity.com/tradeoffer/new/?partner=39734273&token=Ab_c-123";
    private const string ApiPage = "https://steamcommunity.com/dev/apikey";
    private static AssistBinding Binding => new(Guid.NewGuid(), "example", SteamID, ApiPage);

    [Fact]
    public void TestPageAndValueValidation()
    {
        var tradePage = $"https://steamcommunity.com/profiles/{SteamID}/tradeoffers/privacy";
        Assert.Equal(ApiKey, SteamCapturePolicy.ValidatedValue(ApiKey, SteamDetail.ApiKey, ApiPage, SteamID));
        Assert.Equal(TradeURL, SteamCapturePolicy.ValidatedValue(TradeURL, SteamDetail.TradeURL, tradePage, SteamID));
        foreach (var page in new[] { "https://steamcommunity.com.evil.test/dev/apikey", "http://steamcommunity.com/dev/apikey", "https://user@steamcommunity.com/dev/apikey",
                     "https://steamcommunity.com:444/dev/apikey", "https://steamcommunity.com/market/", ApiPage + "#untrusted" })
        {
            Assert.Null(SteamCapturePolicy.Detail(page));
        }
        foreach (var value in new[] { TradeURL + "&extra=1", TradeURL + "#fragment", TradeURL.Replace("steamcommunity.com", "evil.test", StringComparison.Ordinal),
                     TradeURL.Replace("39734273", "39734274", StringComparison.Ordinal) })
        {
            Assert.Equal(AssistError.Denied, Assert.Throws<AssistError>(() => SteamCapturePolicy.ValidatedValue(value, SteamDetail.TradeURL, tradePage, SteamID)));
        }
        Assert.Equal(AssistError.Denied, Assert.Throws<AssistError>(() => SteamCapturePolicy.ValidatedValue(ApiKey, SteamDetail.ApiKey, tradePage, SteamID)));
        Assert.Equal(AssistError.Denied, Assert.Throws<AssistError>(() => SteamCapturePolicy.ValidatedValue("invalid-key", SteamDetail.ApiKey, ApiPage, SteamID)));
        Assert.Equal(AssistError.Denied, Assert.Throws<AssistError>(() =>
            SteamCapturePolicy.ValidatedValue(TradeURL, SteamDetail.TradeURL, tradePage.Replace(SteamID, "76561198000000002", StringComparison.Ordinal), SteamID)));
    }

    [Fact]
    public void TestProfileCaptureIsNormalizedAndNeverSavesAnotherNumericAccount()
    {
        var profile = $"https://steamcommunity.com/profiles/{SteamID}";
        Assert.Equal(profile, SteamCapturePolicy.ValidatedValue(profile + "/", SteamDetail.ProfileURL, profile, SteamID));
        Assert.Equal(AssistError.Denied, Assert.Throws<AssistError>(() =>
            SteamCapturePolicy.ValidatedValue(profile, SteamDetail.ProfileURL, "https://steamcommunity.com/profiles/76561198000000002", SteamID)));
        Assert.Equal(AssistError.Denied, Assert.Throws<AssistError>(() =>
            SteamCapturePolicy.ValidatedValue("https://steamcommunity.com/profiles/76561198000000002", SteamDetail.ProfileURL, profile, SteamID)));
    }

    [Fact]
    public void TestCaptureGrantHasIndependentIdentityExpiryAndRevocation()
    {
        double clock = 100;
        var tokens = new BrowserCaptureTokens(new string('a', 32), now: () => clock);
        var binding = Binding;
        var origin = tokens.ExtensionOrigin;
        var token = tokens.Issue(binding);
        void Check(string token, AssistBinding? b = null, string? o = null, string? observed = null, string? page = null) =>
            tokens.Validate(token, b ?? binding, o ?? origin, observed ?? SteamID, page ?? ApiPage);
        Check(token);
        Check(token); // Write-only captures can repeat when a page value changes
        Assert.Equal(AssistError.Denied, Assert.Throws<AssistError>(() => Check(token, new AssistBinding(Guid.NewGuid(), binding.AccountName, SteamID, ApiPage))));
        Assert.Equal(AssistError.Denied, Assert.Throws<AssistError>(() => Check(token, o: "https://steamcommunity.com")));
        Assert.Equal(AssistError.Denied, Assert.Throws<AssistError>(() => Check(token, observed: "76561198000000002")));
        Assert.Equal(AssistError.Denied, Assert.Throws<AssistError>(() => Check(token, page: "https://steamcommunity.com/login/")));
        var loginTokens = new LoginAssistTokens(new string('a', 32));
        var loginToken = loginTokens.Issue(binding, AssistPurpose.Bind);
        Assert.Equal(AssistError.Denied, Assert.Throws<AssistError>(() => Check(loginToken)));
        Assert.Equal(AssistError.Denied, Assert.Throws<AssistError>(() => loginTokens.Consume(token, binding, AssistPurpose.Bind, origin)));
        clock += BrowserCaptureTokens.Lifetime;
        Assert.Equal(AssistError.Denied, Assert.Throws<AssistError>(() => Check(token)));
        var next = tokens.Issue(binding);
        tokens.Revoke(binding.AccountID);
        Assert.Equal(AssistError.Denied, Assert.Throws<AssistError>(() => Check(next)));
        var last = tokens.Issue(binding);
        tokens.RevokeAll();
        Assert.Equal(AssistError.Denied, Assert.Throws<AssistError>(() => Check(last)));
    }

    [Fact]
    public void TestOldAccountsStayOptedOutAndAliasesAreRecognizedAsSecrets()
    {
        var old = new Account { DisplayName = "Example", Login = "example" };
        var data = VaultJson.Encode(old);
        Assert.DoesNotContain("steamDetailsOptions", System.Text.Encoding.UTF8.GetString(data), StringComparison.Ordinal);
        Assert.Null(VaultJson.Decode<Account>(data).SteamDetailsOptions);
        Assert.False(new SteamDetailsOptions().Enabled);
        Assert.True(SteamDetail.ApiKey.Matches(new Field { Label = "API key", Value = "" }));
        Assert.True(SteamDetail.TradeURL.Matches(new Field { Label = "Trade link", Value = "" }));
        Assert.Equal(FieldKind.Secret, Field.PresetKind("Steam API key"));
        var enabled = old with { SteamDetailsOptions = new SteamDetailsOptions() with { Enabled = true } };
        Assert.Equal(enabled, VaultJson.Decode<Account>(VaultJson.Encode(enabled)));
    }

    [Fact]
    public void TestOpeningAnotherTabKeepsEarlierCaptureGrantValidUntilExplicitRevocation()
    {
        var tokens = new BrowserCaptureTokens(new string('a', 32));
        var first = Binding;
        var second = new AssistBinding(first.AccountID, first.AccountName, SteamID, BrowserAction.TradePrivacy.Url().OriginalString);
        var a = tokens.Issue(first);
        var b = tokens.Issue(second);
        foreach (var (token, binding) in new[] { (a, first), (b, second) })
        {
            tokens.Validate(token, binding, tokens.ExtensionOrigin, SteamID, ApiPage);
        }
        tokens.Revoke(first.AccountID);
        foreach (var (token, binding) in new[] { (a, first), (b, second) })
        {
            Assert.Equal(AssistError.Denied, Assert.Throws<AssistError>(() => tokens.Validate(token, binding, tokens.ExtensionOrigin, SteamID, ApiPage)));
        }
    }

    [Fact]
    public void TestBackpackCaptureRequiresExactPageKindAndCredentialShape()
    {
        var page = BrowserAction.BackpackAPI.Url().OriginalString;
        var key = new string('a', 24);
        foreach (var detail in new[] { SteamDetail.BackpackAPIKey, SteamDetail.BackpackAccessToken })
        {
            Assert.Equal(key, SteamCapturePolicy.ValidatedValue(key, detail, page, "76561198000000001"));
            Assert.Equal(FieldKind.Secret, detail.Kind());
            foreach (var invalid in new[] { page + "?key=x", page + "#x", page + "/other", page.Replace("https:", "http:", StringComparison.Ordinal),
                         page.Replace("next.backpack.tf", "next.backpack.tf.evil.test", StringComparison.Ordinal), "https://steamcommunity.com/dev/apikey" })
            {
                Assert.Equal(AssistError.Denied, Assert.Throws<AssistError>(() => SteamCapturePolicy.ValidatedValue(key, detail, invalid, "76561198000000001")));
            }
            foreach (var invalid in new[] { "", key + "a", " " + key, key + "\n", new string('z', 24) })
            {
                Assert.Equal(AssistError.Denied, Assert.Throws<AssistError>(() => SteamCapturePolicy.ValidatedValue(invalid, detail, page, "76561198000000001")));
            }
        }
        Assert.False(SteamCapturePolicy.Allows(SteamDetail.ApiKey, page));
        Assert.False(SteamDetail.ApiKey.Matches(new Field { Label = SteamDetail.BackpackAPIKey.Label(), Value = key, Kind = FieldKind.Secret }));
        Assert.False(SteamDetail.BackpackAPIKey.Matches(new Field { Label = "Steam API key", Value = key, Kind = FieldKind.Secret }));
        Assert.False(BrowserPagePolicy.IsLoginPage(page));
    }
}
