using Vault.App.Tests.Support;
using Vault.App.Views;
using Vault.Core;

namespace Vault.App.Tests.Services;

/// <summary>Port of Tests/VaultAppTests/BrowserAutofillOverlayTests.swift, test for test.</summary>
[Collection(WpfCollection.Name)]
public sealed class BrowserAutofillOverlayTests
{
    private static BrowserCaptureReceipt Saved(SteamDetail detail, string value) =>
        new(detail, SteamDetailCaptureResult.OutcomeKind.Saved, "Saved", value, null, null);

    [Fact]
    public void TestCodeRequiresMatchingPageAndExplicitClickAndIsConsumedOnce() => AppTest.Run(() =>
    {
        var state = new BrowserAutofillState();
        var account = new Account
        {
            DisplayName = "Fixture", Login = "fixture", Password = "fixture",
            GuardSecrets = new GuardSecrets { SharedSecret = "AAECAwQFBgcICQoLDA0ODxAREhM=", IdentitySecret = "" },
        };
        var page = new BrowserAutofillState.Page { TabID = 1, DocumentID = "doc", PageURL = "https://steamcommunity.com/login/home/", Screen = "guard" };
        state.Update(account, page);
        Assert.Null(state.TakeCommand());
        Assert.True(state.CanFill("guardCode"));
        Assert.False(state.CanFill("login"));
        state.Request("guardCode");
        Assert.True(state.Busy);
        var command = state.TakeCommand();
        Assert.Equal("guardCode", command?["kind"]?.GetValue<string>());
        Assert.Null(state.TakeCommand());
        state.Complete(Guid.NewGuid(), success: true);
        Assert.True(state.Busy);
        state.Complete(SwiftUuid.Parse(command!["id"]!.GetValue<string>())!.Value, success: true);
        Assert.False(state.Busy);
        Assert.Equal("Filled. Continue on Steam.", state.Status);
        state.LastSeen -= 10;
        Assert.False(state.CanFill("guardCode"));
    });

    [Fact]
    public void TestTabOrDocumentChangeCancelsPendingClick() => AppTest.Run(() =>
    {
        var state = new BrowserAutofillState();
        var account = new Account { DisplayName = "Fixture", Login = "fixture", Password = "fixture" };
        state.Update(account, new BrowserAutofillState.Page { TabID = 1, DocumentID = "doc", PageURL = "https://steamcommunity.com/login/", Screen = "login" });
        state.Request("login");
        state.Update(account, new BrowserAutofillState.Page { TabID = 1, DocumentID = "new-doc", PageURL = "https://steamcommunity.com/login/", Screen = "login" });
        Assert.Null(state.TakeCommand());
        Assert.False(state.Busy);
        state.Update(account, new BrowserAutofillState.Page { TabID = 2, DocumentID = null, PageURL = null, Screen = null });
        Assert.False(state.CanFill("login"));
        Assert.False(state.CanFill("guardCode"));
        Assert.Contains("Sign in through Steam", state.Hint, StringComparison.Ordinal);
    });

    [Fact]
    public void TestCardHasUsableSizeAndMinimizes() => AppTest.Run(() =>
    {
        var state = new BrowserAutofillState();
        state.Update(new Account { DisplayName = "Fixture account", Login = "fixture" },
            new BrowserAutofillState.Page { TabID = 1, DocumentID = null, PageURL = null, Screen = null });
        var view = new BrowserAutofillOverlayView(state);
        var expanded = BrowserReceiptOverlayTests.SizeThatFits(view);
        Assert.Equal(360, expanded.Width);
        Assert.True(expanded.Height > 150, $"height {expanded.Height}");
        Assert.True(expanded.Height < 300, $"height {expanded.Height}");
        // (Swift writes a preview picture here when VAULT_AUTOFILL_PREVIEW is set; BrowserViewsTests renders every state.)
        state.Collapsed = true;
        var collapsed = BrowserReceiptOverlayTests.SizeThatFits(view);
        Assert.True(collapsed.Height < 100, $"height {collapsed.Height}");
    });

    [Fact]
    public void TestReceiptSurvivesStaleAutofillWithoutAllowingStaleCommands() => AppTest.Run(() =>
    {
        // Swift sets lastSeen to -100, which is long ago on its clock. This clock counts from the start of
        // Windows, so "long ago" is a hundred seconds before now.
        var state = new BrowserAutofillState { LastSeen = Vault.App.Platform.MonotonicClock.UptimeSeconds - 100 };
        Assert.False(state.ShouldShow);
        state.Receipts = [Saved(SteamDetail.BackpackAPIKey, "fixture")];
        Assert.True(state.ShouldShow);
        Assert.False(state.CanFill("login"));
        Assert.False(state.CanFill("guardCode"));
        state.Receipts = [];
        Assert.False(state.ShouldShow);
    });

    /// <summary>
    /// backpack.tf shows the API key and the access token on one page and Vault
    /// saves them back to back. The second save must not hide the first.
    /// </summary>
    [Fact]
    public void TestBackpackKeyAndAccessTokenReceiptsBothStayVisible() => AppTest.Run(() =>
    {
        var key = Saved(SteamDetail.BackpackAPIKey, "fixture-key");
        var token = Saved(SteamDetail.BackpackAccessToken, "fixture-token");
        var list = BrowserCaptureReceipt.Merging(key, []);
        list = BrowserCaptureReceipt.Merging(token, list);
        Assert.Equal(new[] { SteamDetail.BackpackAccessToken, SteamDetail.BackpackAPIKey }, list.Select(receipt => receipt.Detail));
        var newerKey = Saved(SteamDetail.BackpackAPIKey, "fixture-key-2");
        list = BrowserCaptureReceipt.Merging(newerKey, list);
        Assert.Equal(new[] { newerKey.Id, token.Id }, list.Select(receipt => receipt.Id)); // a newer value replaces that detail's card only
        var codes = Enumerable.Range(0, 6).Select(index => Saved(SteamDetail.WalletCode, $"code-{index}")).ToList();
        var redeemed = codes.Aggregate(ValueList<BrowserCaptureReceipt>.Empty, (shown, code) => BrowserCaptureReceipt.Merging(code, shown));
        Assert.Equal(BrowserCaptureReceipt.VisibleLimit, redeemed.Count); // each redeemed code keeps a card, up to the limit

        var state = new BrowserAutofillState();
        state.Update(new Account { DisplayName = "Fixture account", Login = "fixture" },
            new BrowserAutofillState.Page { TabID = 1, DocumentID = null, PageURL = null, Screen = null });
        var view = new BrowserAutofillOverlayView(state);
        var empty = BrowserReceiptOverlayTests.SizeThatFits(view).Height;
        state.Receipts = [key];
        var one = BrowserReceiptOverlayTests.SizeThatFits(view).Height;
        state.Receipts = BrowserCaptureReceipt.Merging(token, state.Receipts);
        var two = BrowserReceiptOverlayTests.SizeThatFits(view).Height;
        Assert.True(one > empty, $"{one} > {empty}");
        Assert.True(two > one + 60, $"{two} > {one} + 60: the second card adds height instead of replacing the first");
    });
}
