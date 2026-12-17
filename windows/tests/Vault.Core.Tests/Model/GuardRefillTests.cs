namespace Vault.Core.Tests;

// Port of Tests/VaultCoreTests/GuardRefillTests.swift. Swift's XCTAssertThrowsError names no error; each
// assertion here names the one the code throws.
public sealed class GuardRefillTests
{
    [Fact]
    public void TestRefillIsBoundToAccountOriginExactLoginPageAndExpiry()
    {
        double time = 0;
        var tokens = new GuardRefillTokens(new string('a', 32), now: () => time);
        var binding = new AssistBinding(Guid.NewGuid(), "example", "76561198000000001", BrowserAction.Login.Url().OriginalString);
        var token = tokens.Issue(binding);
        const string page = "https://steamcommunity.com/login/home/?goto=tradeoffers";
        void Validate(string token, string? p = null, string? origin = null, string? observed = null) =>
            tokens.Validate(token, binding, origin ?? tokens.ExtensionOrigin, p ?? page, observed);
        Validate(token);
        time = 150;
        Validate(token); // Refill outlives the one-time automatic login grant
        Validate(token); // An explicit retry may request another current code
        Assert.Equal(AssistError.Denied, Assert.Throws<AssistError>(() => Validate(token, p: "https://steamcommunity.com/login/home/?changed=1")));
        Assert.Equal(AssistError.Denied, Assert.Throws<AssistError>(() => Validate(token, p: "https://steamcommunity.com/dev/apikey")));
        Assert.Equal(AssistError.Denied, Assert.Throws<AssistError>(() => Validate(token, origin: "https://steamcommunity.com")));
        Assert.Equal(AssistError.Denied, Assert.Throws<AssistError>(() => Validate(token, observed: "76561198000000002")));
        var different = new AssistBinding(Guid.NewGuid(), binding.AccountName, binding.SteamID, binding.PageURL);
        Assert.Equal(AssistError.Denied, Assert.Throws<AssistError>(() => tokens.Validate(token, different, tokens.ExtensionOrigin, page, null)));
        var passwordTokens = new LoginAssistTokens(new string('a', 32));
        Assert.Equal(AssistError.Denied, Assert.Throws<AssistError>(() => passwordTokens.Consume(token, binding, AssistPurpose.Bind, tokens.ExtensionOrigin)));
        var passwordToken = passwordTokens.Issue(binding, AssistPurpose.Bind);
        Assert.Equal(AssistError.Denied, Assert.Throws<AssistError>(() => Validate(passwordToken)));
        time = GuardRefillTokens.Lifetime;
        Assert.Equal(AssistError.Denied, Assert.Throws<AssistError>(() => Validate(token)));
        var next = tokens.Issue(binding);
        tokens.Revoke(binding.AccountID);
        Assert.Equal(AssistError.Denied, Assert.Throws<AssistError>(() => Validate(next)));
        var last = tokens.Issue(binding);
        tokens.RevokeAll();
        Assert.Equal(AssistError.Denied, Assert.Throws<AssistError>(() => Validate(last)));
    }
}
