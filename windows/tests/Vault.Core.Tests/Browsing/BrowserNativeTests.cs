namespace Vault.Core.Tests;

// Port of Tests/VaultCoreTests/BrowserNativeTests.swift.
public sealed class BrowserNativeTests
{
    [Fact]
    public void TestShortLivedGrantsCanOnlyBeConsumedOnceByTheirAccount()
    {
        double now = 100;
        var grants = new BrowserCredentialGrants(() => now);
        Guid a = Guid.NewGuid(), b = Guid.NewGuid();
        var token = grants.Issue(a, lifetime: 120);
        Assert.Equal(AssistError.Denied, Assert.Throws<AssistError>(() => grants.Consume(token, b)));
        grants.Consume(token, a);
        Assert.Equal(AssistError.Denied, Assert.Throws<AssistError>(() => grants.AccountID(token)));
        var expired = grants.Issue(a, lifetime: 120);
        now += 120;
        Assert.Equal(AssistError.Denied, Assert.Throws<AssistError>(() => grants.Consume(expired, a)));
    }

    [Fact]
    public void TestAccountGrantsAreBoundRotatedExpiredAndRevoked()
    {
        double now = 100;
        var grants = new BrowserCredentialGrants(() => now);
        Guid a = Guid.NewGuid(), b = Guid.NewGuid();
        string first = grants.Issue(a), second = grants.Issue(b);
        Assert.Equal(a, grants.AccountID(first));
        Assert.Equal(b, grants.AccountID(second));
        var replacement = grants.Issue(a);
        Assert.Equal(AssistError.Denied, Assert.Throws<AssistError>(() => grants.AccountID(first)));
        grants.Revoke(b);
        Assert.Equal(AssistError.Denied, Assert.Throws<AssistError>(() => grants.AccountID(second)));
        Assert.Equal(a, grants.AccountID(replacement));
        now += BrowserCredentialGrants.Lifetime;
        Assert.Equal(AssistError.Denied, Assert.Throws<AssistError>(() => grants.AccountID(replacement)));
        var latest = grants.Issue(a);
        grants.RevokeAll();
        Assert.Equal(AssistError.Denied, Assert.Throws<AssistError>(() => grants.AccountID(latest)));
    }

    [Fact]
    public void TestFramesRejectOversizeTrailingAndEmptyMessages()
    {
        var body = "{\"action\":\"context\"}"u8.ToArray();
        var frame = BrowserNativeFrame.Encode(body);
        Assert.Equal(body, BrowserNativeFrame.Decode(frame));
        for (var count = 0; count < frame.Length; count++) Assert.Null(BrowserNativeFrame.Decode(frame.AsSpan(0, count)));
        Assert.Equal(AssistError.Denied, Assert.Throws<AssistError>(() => BrowserNativeFrame.Decode([.. frame, 0])));
        Assert.Equal(AssistError.Denied, Assert.Throws<AssistError>(() => BrowserNativeFrame.Decode([0, 0, 0, 0])));
        Assert.Equal(AssistError.Denied, Assert.Throws<AssistError>(() => BrowserNativeFrame.Decode([255, 255, 255, 255])));
        Assert.Equal(AssistError.Denied, Assert.Throws<AssistError>(() => BrowserNativeFrame.Encode(new byte[BrowserNativeFrame.MaximumBytes + 1])));
    }
}
