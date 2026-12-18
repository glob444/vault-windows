using System.IO;
using System.Text;
using System.Text.Json;
using Vault.App.Tests.Support;
using Vault.Core;

namespace Vault.App.Tests.Model;

/// <summary>Port of Tests/VaultAppTests/SteamDetailsCaptureTests.swift, test for test.</summary>
[Collection(WpfCollection.Name)]
public sealed class SteamDetailsCaptureTests
{
    private const string SteamID = "76561198000000001";
    private const string ApiKey = "0123456789ABCDEF0123456789ABCDEF";
    private const string ApiPage = "https://steamcommunity.com/dev/apikey";

    private static void WithModel(Action<VaultModel, SymmetricKey> body)
    {
        using var root = new TempDirectory();
        // The model owns the key and erases it when it locks or is disposed; the test keeps its own copy.
        var key = SymmetricKey.Generate();
        using var testKey = new SymmetricKey(key.Span);
        var store = new VaultStore(Path.Combine(root.Path, "store"));
        var account = new Account { DisplayName = "Example account", Login = "example", SteamID = SteamID };
        account = account with { SteamDetailsOptions = new SteamDetailsOptions { Enabled = true } };
        var document = new VaultDocument { Accounts = [account] };
        store.Save(document, key);
        using var model = new VaultModel(store, key, document, Path.Combine(root.Path, "inbox"));
        try
        {
            body(model, testKey);
        }
        finally
        {
            _ = model.FlushAllHistory();
        }
    }

    private static bool Contains(byte[] data, string text) => data.AsSpan().IndexOf(Encoding.UTF8.GetBytes(text)) >= 0;

    [Fact]
    public void TestCaptureWithoutWebSessionEncryptsMasksAndRecordsHistory() => AppTest.Run(() => WithModel((model, key) =>
    {
        var id = model.Accounts[0].Id;
        List<BrowserCaptureReceipt> shownReceipts = [];
        model.BrowserReceiptDidCapture = (receipt, account) =>
        {
            Assert.Equal(id, account.Id);
            shownReceipts.Add(receipt);
        };
        Assert.Null(model.Accounts[0].WebSession);
        var message = model.CaptureSteamDetail(id, SteamID, ApiPage, SteamDetail.ApiKey, ApiKey);
        Assert.Contains("saved to Vault", message.Message, StringComparison.Ordinal);
        Assert.Equal(SteamDetailCaptureResult.OutcomeKind.Saved, message.Outcome);
        Assert.Equal(ApiKey, shownReceipts.FirstOrDefault()?.Value);
        Assert.Equal(SteamDetailCaptureResult.OutcomeKind.Saved, shownReceipts.FirstOrDefault()?.Outcome);
        var saved = model.Store.Load(key).Accounts[0];
        Assert.Equal(ApiKey, saved.Fields.FirstOrDefault()?.Value);
        Assert.Equal(FieldKind.Secret, saved.Fields.FirstOrDefault()?.Kind);
        Assert.NotNull(saved.SteamDetailsLastSavedAt);
        Assert.DoesNotContain(ApiKey, saved.SteamDetailsSummary!, StringComparison.Ordinal);
        Assert.False(Contains(File.ReadAllBytes(model.Store.DocumentURL), ApiKey));
        Assert.Equal(1, model.History?.Entries.Count);
        Assert.Equal(ValueList<Field>.Empty, model.History?.Entries.FirstOrDefault()?.Before?.Fields);
        Assert.DoesNotContain(ApiKey, model.History!.Entries[0].Summary, StringComparison.Ordinal);
        var ciphertext = File.ReadAllBytes(model.Store.DocumentURL);
        _ = model.CaptureSteamDetail(id, SteamID, ApiPage, SteamDetail.ApiKey, ApiKey);
        _ = Assert.Single(model.Accounts[0].Fields);
        Assert.Equal(1, model.History?.Entries.Count);
        Assert.Equal(ciphertext, File.ReadAllBytes(model.Store.DocumentURL));
    }));

    [Fact]
    public void TestExistingValuesPreservedUntilUpdateEnabledAndAliasesDoNotDuplicate() => AppTest.Run(() => WithModel((model, key) =>
    {
        var account = model.Accounts[0];
        account = account with { Fields = [new Field { Label = "API Key", Value = "manual", Kind = FieldKind.Secret }] };
        model.Update(account);
        var id = account.Id;
        var message = model.CaptureSteamDetail(id, SteamID, ApiPage, SteamDetail.ApiKey, ApiKey);
        Assert.Contains("Kept your saved", message.Message, StringComparison.Ordinal);
        Assert.Equal(SteamDetailCaptureResult.OutcomeKind.Kept, message.Outcome);
        Assert.Equal("manual", model.BrowserCaptureReceipts.Get(id)?.FirstOrDefault()?.Value);
        Assert.Equal(ApiKey, model.BrowserCaptureReceipts.Get(id)?.FirstOrDefault()?.ObservedValue);
        Assert.Equal("manual", model.Accounts[0].Fields[0].Value);
        var options = account.SteamDetailsOptions! with { UpdateExisting = true };
        model.SetSteamDetailsOptions(options, id);
        _ = model.CaptureSteamDetail(id, SteamID, ApiPage, SteamDetail.ApiKey, ApiKey);
        _ = Assert.Single(model.Accounts[0].Fields);
        Assert.Equal(ApiKey, model.Accounts[0].Fields[0].Value);
        Assert.Equal(account.Fields[0].Id, model.Accounts[0].Fields[0].Id);
        Assert.Equal(ApiKey, model.BrowserCaptureReceipts.Get(id)?.FirstOrDefault()?.Value);
        Assert.Null(model.BrowserCaptureReceipts.Get(id)?.FirstOrDefault()?.ObservedValue);
    }));

    [Fact]
    public void TestCaptureRejectsArchivedLockedAndOtherAccountsButNotTheOldOptOut() => AppTest.Run(() => WithModel((model, key) =>
    {
        var original = model.Accounts[0];
        var id = original.Id;
        SteamDetailCaptureResult Capture(string steamID) => model.CaptureSteamDetail(id, steamID, ApiPage, SteamDetail.ApiKey, ApiKey);
        _ = Assert.ThrowsAny<Exception>(() => Capture("76561198000000002"));
        // Autosave is always on: the old switch and per-detail choices,
        // still stored in older vaults, no longer stop a verified save.
        var edited = original with { SteamDetailsOptions = original.SteamDetailsOptions! with { Enabled = false, Selected = [SteamDetail.TradeURL] } };
        model.Update(edited);
        Assert.Equal(SteamDetailCaptureResult.OutcomeKind.Saved, Capture(SteamID).Outcome);
        Assert.Equal(new[] { ApiKey }, model.Accounts[0].Fields.Select(field => field.Value));
        edited = original with { SteamDetailsOptions = null };
        model.Update(edited);
        Assert.Equal(SteamDetailCaptureResult.OutcomeKind.Saved, Capture(SteamID).Outcome);
        edited = original with { Archived = true };
        model.Update(edited);
        _ = Assert.ThrowsAny<Exception>(() => Capture(SteamID));
        model.Update(original);
        model.Lock();
        _ = Assert.ThrowsAny<Exception>(() => Capture(SteamID));
    }));

    [Fact]
    public void TestFailedSaveDoesNotPublishSecretOrSuccess() => AppTest.Run(() => WithModel((model, key) =>
    {
        var id = model.Accounts[0].Id;
        model.BrowserReceiptDidCapture = (_, _) => Assert.Fail("A failed save must not show a save receipt");
        File.WriteAllBytes(model.Store.BackupsDirectory, Encoding.UTF8.GetBytes("blocked"));
        _ = Assert.ThrowsAny<Exception>(() => model.CaptureSteamDetail(id, SteamID, ApiPage, SteamDetail.ApiKey, ApiKey));
        Assert.True(model.Accounts[0].Fields.IsEmpty);
        Assert.True(model.Store.Load(key).Accounts[0].Fields.IsEmpty);
        Assert.Null(model.Accounts[0].SteamDetailsLastSavedAt);
        Assert.Equal(false, model.BrowserCaptureNotices.Get(id)?.Successful);
        Assert.True(model.BrowserCaptureNotices.Get(id)?.Message.Contains("retry", StringComparison.Ordinal) == true);
        Assert.Null(model.BrowserCaptureReceipts.Get(id));
    }));

    [Fact]
    public void TestNativeNoticesValidateIdentityAndDoNotReplaceSavedData() => AppTest.Run(() => WithModel((model, key) =>
    {
        var id = model.Accounts[0].Id;
        _ = Assert.ThrowsAny<Exception>(() => model.ReportBrowserCaptureStatus(BrowserCaptureStatus.Ready, id, SteamDetail.ApiKey, "76561198000000002"));
        model.ReportBrowserCaptureStatus(BrowserCaptureStatus.WrongAccount, id, SteamDetail.ApiKey, "76561198000000002");
        Assert.True(model.BrowserCaptureNotices.Get(id)?.Message.Contains("different Steam account", StringComparison.Ordinal) == true);
        Assert.True(model.Accounts[0].Fields.IsEmpty);
        model.ReportBrowserCaptureStatus(BrowserCaptureStatus.Ready, id, SteamDetail.ApiKey, SteamID);
        Assert.True(model.BrowserCaptureNotices.Get(id)?.Message.Contains("connected", StringComparison.Ordinal) == true);
        _ = model.CaptureSteamDetail(id, SteamID, ApiPage, SteamDetail.ApiKey, ApiKey);
        Assert.Equal(true, model.BrowserCaptureNotices.Get(id)?.Successful);
        Assert.DoesNotContain(ApiKey, model.BrowserCaptureNotices.Get(id)!.Message, StringComparison.Ordinal);
        var notice = model.BrowserCaptureNotices.Get(id)?.Message;
        model.ReportBrowserCaptureStatus(BrowserCaptureStatus.Ready, id, SteamDetail.ApiKey, SteamID);
        Assert.Equal(notice, model.BrowserCaptureNotices.Get(id)?.Message);
        model.ReportBrowserCaptureStatus(BrowserCaptureStatus.Unconfirmed, id, SteamDetail.GameKey, SteamID);
        Assert.Equal(false, model.BrowserCaptureNotices.Get(id)?.Successful);
        Assert.True(model.BrowserCaptureNotices.Get(id)?.Message.Contains("not been saved", StringComparison.Ordinal) == true);
        _ = Assert.Single(model.Accounts[0].Fields);
        _ = Assert.ThrowsAny<Exception>(() => model.ReportBrowserCaptureStatus(BrowserCaptureStatus.Unconfirmed, id, SteamDetail.ApiKey, SteamID));
        _ = Assert.Throws<JsonException>(() => VaultJson.Decode<BrowserCaptureStatus>("\"saved\""));
        model.Lock();
        Assert.True(model.BrowserCaptureNotices.IsEmpty);
        Assert.True(model.BrowserCaptureReceipts.IsEmpty);
    }));

    [Fact]
    public void TestWalletCodesRequireConfirmationAndAccumulateWithoutReplacingEarlierCodes() => AppTest.Run(() => WithModel((model, key) =>
    {
        var id = model.Accounts[0].Id;
        var page = BrowserAction.RedeemWalletCode.Url().OriginalString;
        const string first = "AAAAA-BBBBB-CCCCC", second = "DDDDD-EEEEE-FFFFF";
        _ = Assert.ThrowsAny<Exception>(() => model.CaptureSteamDetail(id, SteamID, page, SteamDetail.WalletCode, first));
        Assert.True(model.Accounts[0].Fields.IsEmpty);
        foreach (var code in new[] { first, second })
        {
            var result = model.CaptureSteamDetail(id, SteamID, page, SteamDetail.WalletCode, code, redemptionConfirmed: true);
            Assert.Equal(SteamDetailCaptureResult.OutcomeKind.Saved, result.Outcome);
            Assert.Contains("future reference", result.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(code, result.Message, StringComparison.Ordinal);
        }
        var saved = model.Store.Load(key).Accounts[0];
        Assert.Equal(new[] { first, second }, saved.Fields.Select(field => field.Value));
        Assert.True(saved.Fields.All(field => field.Kind == FieldKind.Secret && field.Label.StartsWith("Wallet code redeemed ", StringComparison.Ordinal)));
        var ciphertext = File.ReadAllBytes(model.Store.DocumentURL);
        Assert.False(Contains(ciphertext, first));
        var duplicate = model.CaptureSteamDetail(id, SteamID, page, SteamDetail.WalletCode, "aaaaabbbbbccccc", redemptionConfirmed: true);
        Assert.Equal(SteamDetailCaptureResult.OutcomeKind.AlreadySaved, duplicate.Outcome);
        Assert.Equal(2, model.BrowserCaptureReceipts.Get(id)?.Count);
        Assert.Equal(second, model.BrowserCaptureReceipts.Get(id)?.FirstOrDefault()?.Value);
        Assert.Equal(ciphertext, File.ReadAllBytes(model.Store.DocumentURL));
        Assert.DoesNotContain(model.History!.Entries, entry => entry.Summary.Contains(first, StringComparison.Ordinal) || entry.Summary.Contains(second, StringComparison.Ordinal));
        // Unselecting a detail no longer stops autosave; the same code is still recognised.
        var options = model.Accounts[0].SteamDetailsOptions!;
        options = options with { Selected = options.Selected.Remove(SteamDetail.WalletCode) };
        model.SetSteamDetailsOptions(options, id);
        Assert.Equal(SteamDetailCaptureResult.OutcomeKind.AlreadySaved,
            model.CaptureSteamDetail(id, SteamID, page, SteamDetail.WalletCode, first, redemptionConfirmed: true).Outcome);
    }));

    [Fact]
    public void TestGameKeysRequireConfirmationAndPersistEveryActivationEncrypted() => AppTest.Run(() => WithModel((model, key) =>
    {
        var id = model.Accounts[0].Id;
        var page = BrowserAction.ActivateGameKey.Url().OriginalString;
        const string first = "AAAAA-BBBBB-CCCCC", second = "DDDDD-EEEEE-FFFFF";
        _ = Assert.ThrowsAny<Exception>(() => model.CaptureSteamDetail(id, SteamID, page, SteamDetail.GameKey, first));
        Assert.True(model.Accounts[0].Fields.IsEmpty);
        foreach (var code in new[] { first, second })
        {
            var result = model.CaptureSteamDetail(id, SteamID, page, SteamDetail.GameKey, code, redemptionConfirmed: true);
            Assert.Equal(SteamDetailCaptureResult.OutcomeKind.Saved, result.Outcome);
            Assert.Contains("future reference", result.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(code, result.Message, StringComparison.Ordinal);
        }
        var saved = model.Store.Load(key).Accounts[0];
        Assert.Equal(new[] { first, second }, saved.Fields.Select(field => field.Value));
        Assert.True(saved.Fields.All(field => field.Kind == FieldKind.Secret && field.Label.StartsWith("Game key activated ", StringComparison.Ordinal)));
        var ciphertext = File.ReadAllBytes(model.Store.DocumentURL);
        Assert.False(Contains(ciphertext, first));
        var duplicate = model.CaptureSteamDetail(id, SteamID, page, SteamDetail.GameKey, "aaaaabbbbbccccc", redemptionConfirmed: true);
        Assert.Equal(SteamDetailCaptureResult.OutcomeKind.AlreadySaved, duplicate.Outcome);
        Assert.Equal(ciphertext, File.ReadAllBytes(model.Store.DocumentURL));
        Assert.DoesNotContain(model.History!.Entries, entry => entry.Summary.Contains(first, StringComparison.Ordinal) || entry.Summary.Contains(second, StringComparison.Ordinal));
        // Unselecting a detail no longer stops autosave; the same code is still recognised.
        var options = model.Accounts[0].SteamDetailsOptions!;
        options = options with { Selected = options.Selected.Remove(SteamDetail.GameKey) };
        model.SetSteamDetailsOptions(options, id);
        Assert.Equal(SteamDetailCaptureResult.OutcomeKind.AlreadySaved,
            model.CaptureSteamDetail(id, SteamID, page, SteamDetail.GameKey, first, redemptionConfirmed: true).Outcome);
    }));

    [Fact]
    public void TestConfirmedWalletCodePromotesExistingFieldWithoutDuplicatingIt() => AppTest.Run(() => WithModel((model, key) =>
    {
        var account = model.Accounts[0];
        var field = new Field { Label = "Wallet code", Value = "AAAAA-BBBBB-CCCCC" };
        account = account with { Fields = [field] };
        model.Update(account);
        _ = model.CaptureSteamDetail(account.Id, SteamID, BrowserAction.RedeemWalletCode.Url().OriginalString,
            SteamDetail.WalletCode, field.Value, redemptionConfirmed: true);
        _ = Assert.Single(model.Accounts[0].Fields);
        Assert.Equal(field.Id, model.Accounts[0].Fields[0].Id);
        Assert.Equal(FieldKind.Secret, model.Accounts[0].Fields[0].Kind);
        Assert.StartsWith("Wallet code redeemed ", model.Accounts[0].Fields[0].Label, StringComparison.Ordinal);
    }));

    [Fact]
    public void TestBrowserCaptureAcceptsValidProxyPolicyAndRejectsInvalidPolicy() => AppTest.Run(() => WithModel((model, key) =>
    {
        var doc = model.Document!;
        var settings = new ProxySettings { Enabled = true };
        settings = settings with { Endpoint = settings.Endpoint with { Host = "proxy.test", Port = "8080" } };
        doc = doc with { ProxySettings = settings };
        model.ReplaceDocument(doc);
        _ = model.CaptureSteamDetail(model.Accounts[0].Id, SteamID, ApiPage, SteamDetail.ApiKey, ApiKey);
        settings = settings with { Endpoint = settings.Endpoint with { Port = "0" } };
        doc = doc with { ProxySettings = settings };
        model.ReplaceDocument(doc);
        _ = Assert.ThrowsAny<Exception>(() => model.CaptureSteamDetail(model.Accounts[0].Id, SteamID, ApiPage, SteamDetail.ApiKey, ApiKey));
    }));

    [Fact]
    public void TestBackpackBothSecretsSaveSeparatelyAndRejectWrongAccount() => AppTest.Run(() => WithModel((model, key) =>
    {
        var id = model.Accounts[0].Id;
        var page = BrowserAction.BackpackAPI.Url().OriginalString;
        var api = new string('a', 24);
        var token = new string('b', 24);
        _ = model.CaptureSteamDetail(id, SteamID, ApiPage, SteamDetail.ApiKey, ApiKey);
        foreach (var (detail, value) in new[] { (SteamDetail.BackpackAPIKey, api), (SteamDetail.BackpackAccessToken, token) })
        {
            _ = Assert.ThrowsAny<Exception>(() => model.CaptureSteamDetail(id, "76561198000000002", page, detail, value));
            Assert.Equal(SteamDetailCaptureResult.OutcomeKind.Saved, model.CaptureSteamDetail(id, SteamID, page, detail, value).Outcome);
            Assert.Equal(SteamDetailCaptureResult.OutcomeKind.AlreadySaved, model.CaptureSteamDetail(id, SteamID, page, detail, value).Outcome);
            Assert.Equal(SteamDetailCaptureResult.OutcomeKind.Kept, model.CaptureSteamDetail(id, SteamID, page, detail, new string('c', 24)).Outcome);
            var saved = model.Store.Load(key).Accounts[0].Fields.Where(field => detail.Matches(field)).ToList();
            _ = Assert.Single(saved);
            Assert.Equal(value, saved[0].Value);
            Assert.Equal(FieldKind.Secret, saved[0].Kind);
            Assert.False(Contains(File.ReadAllBytes(model.Store.DocumentURL), value));
        }
        Assert.Equal(3, model.Accounts[0].Fields.Count);
        Assert.Equal(ApiKey, model.Accounts[0].Fields.FirstOrDefault(field => SteamDetail.ApiKey.Matches(field))?.Value);
    }));
}
