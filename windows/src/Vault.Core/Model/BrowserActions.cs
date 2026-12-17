using System.Globalization;
using System.Text.RegularExpressions;

namespace Vault.Core;

// Port of Sources/VaultCore/BrowserActions.swift.

/// <summary>Only these destinations may be launched; arbitrary caller URLs are never accepted.</summary>
public enum BrowserAction
{
    Login, Profile, Inventory, TradeOffers, TradePrivacy, ApiKey, BackpackAPI, BackpackExpanders, RedeemWalletCode, ActivateGameKey,
    ProfileSettings, Groups, AccountDetails, Steam,
}

/// <summary>The computed properties and static members of Swift's <c>enum BrowserAction</c>.</summary>
public static class BrowserActionExtensions
{
    public static string Id(this BrowserAction action) => action.RawValue();

    public static string Title(this BrowserAction action) => action switch
    {
        BrowserAction.BackpackAPI => "backpack.tf API access",
        BrowserAction.Login => "Steam login",
        BrowserAction.Profile => "Profile",
        BrowserAction.Inventory => "Inventory",
        BrowserAction.TradeOffers => "Trade offers",
        BrowserAction.TradePrivacy => "Trade URL page",
        BrowserAction.ApiKey => "API key page",
        BrowserAction.BackpackExpanders => "Buy backpack expanders",
        BrowserAction.RedeemWalletCode => "Redeem wallet code",
        BrowserAction.ActivateGameKey => "Activate game key",
        BrowserAction.ProfileSettings => "Edit profile",
        BrowserAction.Groups => "Groups",
        BrowserAction.AccountDetails => "Account details",
        BrowserAction.Steam => "Steam Community",
        _ => throw new ArgumentOutOfRangeException(nameof(action), action, null),
    };

    /// <summary>Swift's <c>url</c>. Its <c>absoluteString</c> is <c>OriginalString</c>.</summary>
    public static Uri Url(this BrowserAction action)
    {
        var value = action switch
        {
            BrowserAction.BackpackAPI => "https://next.backpack.tf/account/api-access",
            BrowserAction.Login => "https://steamcommunity.com/login/home/",
            BrowserAction.Profile => "https://steamcommunity.com/my/",
            BrowserAction.Inventory => "https://steamcommunity.com/my/inventory/",
            BrowserAction.TradeOffers => "https://steamcommunity.com/my/tradeoffers/",
            BrowserAction.TradePrivacy => "https://steamcommunity.com/my/tradeoffers/privacy",
            BrowserAction.ApiKey => "https://steamcommunity.com/dev/apikey",
            BrowserAction.BackpackExpanders => null,
            BrowserAction.RedeemWalletCode => "https://store.steampowered.com/account/redeemwalletcode",
            BrowserAction.ActivateGameKey => "https://store.steampowered.com/account/registerkey",
            BrowserAction.ProfileSettings => "https://steamcommunity.com/my/edit",
            BrowserAction.Groups => "https://steamcommunity.com/my/groups/",
            BrowserAction.AccountDetails => "https://store.steampowered.com/account/",
            BrowserAction.Steam => "https://steamcommunity.com/",
            _ => throw new ArgumentOutOfRangeException(nameof(action), action, null),
        };
        return value is null ? BackpackExpandersURL(quantity: 1) : new Uri(value, UriKind.Absolute);
    }

    /// <summary>Steam's buy page takes the quantity as its last path component. Swift's <c>expanderQuantities = 1...10</c>.</summary>
    public static readonly ValueList<int> ExpanderQuantities = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10];

    public static Uri BackpackExpandersURL(int quantity)
    {
        var count = Math.Min(Math.Max(quantity, ExpanderQuantities[0]), ExpanderQuantities[^1]);
        return new Uri(string.Create(CultureInfo.InvariantCulture, $"https://store.steampowered.com/buyitem/440/5050/{count}"), UriKind.Absolute);
    }

    /// <summary>
    /// The closed set of pages Vault may launch and bind a browser grant to:
    /// every action, plus each backpack expander quantity.
    /// </summary>
    public static bool IsLaunchPage(string value) =>
        SwiftEnum.AllCases<BrowserAction>().Any(action => string.Equals(action.Url().OriginalString, value, StringComparison.Ordinal))
        || ExpanderQuantities.Any(quantity => string.Equals(BackpackExpandersURL(quantity).OriginalString, value, StringComparison.Ordinal));
}

public static partial class BrowserPagePolicy
{
    public static bool IsSteamPage(string value)
    {
        if (value.CharacterCount() > 2_000 || SwiftURLComponents.Parse(value) is not { } parts) return false;
        return parts.Scheme == "https" && parts.User is null && parts.Password is null && parts.Port is null
            && (parts.Host ?? "") is "steamcommunity.com" or "store.steampowered.com";
    }

    public static bool IsLoginPage(string value)
    {
        if (!IsSteamPage(value) || SwiftURLComponents.Parse(value) is not { } parts || parts.Fragment is not null) return false;
        return parts.Path == "/login" || parts.Path.StartsWith("/login/", StringComparison.Ordinal);
    }

    public static bool ValidAccountName(string value) => AccountName().IsMatch(value);

    public static bool ValidSteamID(string value) => SteamID().IsMatch(value);

    // Swift writes these patterns with `$`. In ICU (NSRegularExpression) and in .NET, `$` also matches before a
    // final "\n", so "a\n" would pass; BrowserTests asserts that `validAccountName("a\n")` is false. The test is
    // the specification, so the Model package anchors every validation pattern with `\z` (end of input only).
    [GeneratedRegex(@"^[A-Za-z0-9_]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex AccountName();

    [GeneratedRegex(@"^7656119[0-9]{10}\z", RegexOptions.CultureInvariant)]
    private static partial Regex SteamID();
}
