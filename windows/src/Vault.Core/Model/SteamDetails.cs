using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Vault.Core;

// Port of Sources/VaultCore/SteamDetails.swift.

public enum SteamDetail { TradeURL, ApiKey, ProfileURL, WalletCode, GameKey, BackpackAPIKey, BackpackAccessToken }

public static class SteamDetailExtensions
{
    public static string Id(this SteamDetail detail) => detail.RawValue();

    public static string Label(this SteamDetail detail) => detail switch
    {
        SteamDetail.TradeURL => "Trade URL",
        SteamDetail.ApiKey => "Steam API key",
        SteamDetail.ProfileURL => "Profile URL",
        SteamDetail.WalletCode => "Wallet code",
        SteamDetail.GameKey => "Game key",
        SteamDetail.BackpackAPIKey => "backpack.tf API key",
        SteamDetail.BackpackAccessToken => "backpack.tf access token",
        _ => throw new ArgumentOutOfRangeException(nameof(detail), detail, null),
    };

    public static bool IsRedemption(this SteamDetail detail) => detail is SteamDetail.WalletCode or SteamDetail.GameKey;

    public static string RedeemedLabel(this SteamDetail detail) => detail == SteamDetail.GameKey ? "Game key activated " : "Wallet code redeemed ";

    public static FieldKind Kind(this SteamDetail detail) =>
        detail is SteamDetail.ApiKey or SteamDetail.BackpackAPIKey or SteamDetail.BackpackAccessToken || detail.IsRedemption() ? FieldKind.Secret : FieldKind.Text;

    public static bool Matches(this SteamDetail detail, Field field)
    {
        // `field.label.lowercased().filter { $0.isLetter || $0.isNumber }`, Character by Character.
        var label = new StringBuilder();
        foreach (var character in ModelText.Elements(ModelText.Lowercased(field.Label)))
        {
            if (ModelText.IsLetter(character) || ModelText.IsNumber(character)) _ = label.Append(character);
        }
        var text = label.ToString();
        return detail switch
        {
            SteamDetail.BackpackAPIKey => text is "backpacktfapikey" or "backpackapikey" or "bptfapikey",
            SteamDetail.BackpackAccessToken => text is "backpacktfaccesstoken" or "backpackaccesstoken" or "bptfaccesstoken" or "backpacktftoken" or "bptftoken",
            SteamDetail.TradeURL => text is "tradeurl" or "tradelink" or "tradeofferurl",
            SteamDetail.ApiKey => text is "apikey" or "steamapikey" or "webapikey" or "steamwebapikey" or "api",
            SteamDetail.ProfileURL => text is "profile" or "profileurl" or "steamprofile" or "steamprofileurl" or "profilelink",
            SteamDetail.WalletCode => text is "walletcode" or "steamwalletcode" or "redeemedwalletcode" || text.StartsWith("walletcoderedeemed", StringComparison.Ordinal),
            SteamDetail.GameKey => text is "gamekey" or "steamgamekey" or "productkey" or "activationkey" || text.StartsWith("gamekeyactivated", StringComparison.Ordinal),
            _ => throw new ArgumentOutOfRangeException(nameof(detail), detail, null),
        };
    }
}

public sealed record SteamDetailsOptions
{
    [JsonPropertyName("enabled")] public bool Enabled { get; init; }
    [JsonPropertyName("selected")] public ValueSet<SteamDetail> Selected { get; init; } = SwiftEnum.AllCases<SteamDetail>().ToValueSet();
    [JsonPropertyName("updateExisting")] public bool UpdateExisting { get; init; }
}

public static partial class SteamCapturePolicy
{
    public static bool IsBackpackPage(string page)
    {
        if (page.CharacterCount() > 2000 || SwiftURLComponents.Parse(page) is not { } url) return false;
        return url.Scheme == "https" && (url.Host ?? "") is "backpack.tf" or "next.backpack.tf"
            && url.Port is null && url.User is null && url.Password is null && url.Query is null && url.Fragment is null
            && url.Path is "/account/api-access" or "/account/api-access/";
    }

    public static bool Allows(SteamDetail detail, string page)
    {
        if (IsBackpackPage(page)) return detail is SteamDetail.BackpackAPIKey or SteamDetail.BackpackAccessToken;
        return Detail(page) == detail;
    }

    public static SteamDetail? Detail(string page)
    {
        if (BrowserPagePolicy.IsSteamPage(page) && SwiftURLComponents.Parse(page) is { } store
            && store.Host == "store.steampowered.com" && store.Fragment is null)
        {
            if (store.Path is "/account/redeemwalletcode" or "/account/redeemwalletcode/") return SteamDetail.WalletCode;
            if (store.Path is "/account/registerkey" or "/account/registerkey/") return SteamDetail.GameKey;
        }
        if (CommunityURL(page) is not { } url || url.Fragment is not null) return null;
        var path = url.Path;
        if (path is "/dev/apikey" or "/dev/apikey/") return SteamDetail.ApiKey;
        if (TradePrivacyPath().IsMatch(path)) return SteamDetail.TradeURL;
        if (ProfilePath().IsMatch(path)) return SteamDetail.ProfileURL;
        return null;
    }

    public static string ValidatedValue(string value, SteamDetail detail, string page, string steamID)
    {
        if (value.CharacterCount() > 1000 || !BrowserPagePolicy.ValidSteamID(steamID) || !Allows(detail, page)) throw AssistError.Denied;
        switch (detail)
        {
            case SteamDetail.BackpackAPIKey:
            case SteamDetail.BackpackAccessToken:
                if (value.CharacterCount() != 24 || !BackpackCredential().IsMatch(value)) throw AssistError.Denied;
                return value;
            case SteamDetail.WalletCode:
            case SteamDetail.GameKey:
                return WalletCode.Normalized(value) ?? throw AssistError.Denied;
            case SteamDetail.ApiKey:
                if (!SteamApiKey().IsMatch(value)) throw AssistError.Denied;
                return value;
            case SteamDetail.TradeURL:
            {
                if (CommunityURL(value) is not { } url || url.Fragment is not null
                    || url.Path is not ("/tradeoffer/new" or "/tradeoffer/new/")
                    || url.QueryItems is not { Count: 2 } items
                    || items.FirstOrDefault(item => item.Name == "partner") is not { Value: { } partner }
                    || items.FirstOrDefault(item => item.Name == "token") is not { Value: { } token }
                    || !TradeToken().IsMatch(token)
                    || SwiftNumber.ParseUInt64(steamID) is not { } number || number <= 76561197960265728UL
                    || SwiftNumber.ParseUInt64(partner) != number - 76561197960265728UL)
                {
                    throw AssistError.Denied;
                }
                // A numeric profile URL in the source must also belong to this account.
                if (CommunityURL(page) is { } source && source.Path.StartsWith("/profiles/", StringComparison.Ordinal)
                    && !source.Path.StartsWith($"/profiles/{steamID}/", StringComparison.Ordinal))
                {
                    throw AssistError.Denied;
                }
                return $"https://steamcommunity.com/tradeoffer/new/?partner={partner}&token={token}";
            }
            case SteamDetail.ProfileURL:
            {
                if (CommunityURL(value) is not { } url || url.Query is not null || url.Fragment is not null
                    || !(url.Path == $"/profiles/{steamID}" || url.Path == $"/profiles/{steamID}/"))
                {
                    throw AssistError.Denied;
                }
                if (CommunityURL(page) is { } source && source.Path.StartsWith("/profiles/", StringComparison.Ordinal)
                    && !(source.Path == $"/profiles/{steamID}" || source.Path == $"/profiles/{steamID}/"))
                {
                    throw AssistError.Denied;
                }
                return $"https://steamcommunity.com/profiles/{steamID}";
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(detail), detail, null);
        }
    }

    private static SwiftURLComponents? CommunityURL(string value)
    {
        if (value.CharacterCount() > 2000 || SwiftURLComponents.Parse(value) is not { } url || url.Scheme != "https"
            || url.Host != "steamcommunity.com" || url.Port is not null || url.User is not null || url.Password is not null)
        {
            return null;
        }
        return url;
    }

    // `\z` where Swift wrote `$`: see BrowserPagePolicy.
    [GeneratedRegex(@"^/(my|profiles/[0-9]{17}|id/[A-Za-z0-9_-]+)/tradeoffers/privacy/?\z", RegexOptions.CultureInvariant)]
    private static partial Regex TradePrivacyPath();

    [GeneratedRegex(@"^/(my|profiles/[0-9]{17}|id/[A-Za-z0-9_-]+)/?\z", RegexOptions.CultureInvariant)]
    private static partial Regex ProfilePath();

    [GeneratedRegex(@"^[A-Fa-f0-9]{24}\z", RegexOptions.CultureInvariant)]
    private static partial Regex BackpackCredential();

    [GeneratedRegex(@"^[A-Fa-f0-9]{32}\z", RegexOptions.CultureInvariant)]
    private static partial Regex SteamApiKey();

    [GeneratedRegex(@"^[A-Za-z0-9_-]{6,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex TradeToken();
}

public static partial class WalletCode
{
    public static string? Normalized(string value)
    {
        var code = ModelText.Uppercased(value.TrimmingWhitespaceAndNewlines());
        if (!Code().IsMatch(code) || Fingerprint(code).CharacterCount() is < 10 or > 50) return null;
        return code;
    }

    public static string Fingerprint(string value)
    {
        // `value.uppercased().filter { $0 != "-" && !$0.isWhitespace }`, Character by Character.
        var result = new StringBuilder();
        foreach (var character in ModelText.Elements(ModelText.Uppercased(value)))
        {
            if (character != "-" && !ModelText.IsWhitespace(character)) _ = result.Append(character);
        }
        return result.ToString();
    }

    [GeneratedRegex(@"^[A-Z0-9][A-Z0-9 -]{8,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Code();
}

/// <summary>
/// A separate write-only capability for one isolated browser profile. It cannot
/// obtain passwords or Guard codes, and is revoked on lock/account changes.
/// <para>Swift relies on main-actor callers; a lock makes every call atomic here as well.</para>
/// </summary>
public sealed class BrowserCaptureTokens
{
    public const double Lifetime = 8 * 3600;

    private sealed record Record(AssistBinding Binding, double ExpiresAt);

    private readonly Lock gate = new();
    private Dictionary<string, Record> records = new(StringComparer.Ordinal);
    private readonly byte[] pepper;
    private readonly Func<double> now;

    public string ExtensionOrigin { get; }

    /// <param name="now">Seconds on a monotonic clock; system uptime when null.</param>
    public BrowserCaptureTokens(string extensionID, Func<double>? now = null)
    {
        if (!AssistTokenSupport.ValidExtensionID(extensionID)) throw AssistError.InvalidConfiguration;
        ExtensionOrigin = "chrome-extension://" + extensionID;
        this.now = now ?? AssistTokenSupport.SystemUptime;
        pepper = AssistTokenSupport.Random();
    }

    public string Issue(AssistBinding binding)
    {
        if (!BrowserPagePolicy.ValidAccountName(binding.AccountName) || !BrowserPagePolicy.ValidSteamID(binding.SteamID)
            || !BrowserActionExtensions.IsLaunchPage(binding.PageURL))
        {
            throw AssistError.InvalidConfiguration;
        }
        lock (gate)
        {
            // Swift's filter closure reads the clock once per record.
            records = records.Where(pair => pair.Value.ExpiresAt > now()).ToDictionary(StringComparer.Ordinal);
            if (records.Count >= 256) throw AssistError.Unavailable;
            var token = AssistTokenSupport.NewToken();
            records[AssistTokenSupport.Digest(pepper, token)] = new Record(binding, now() + Lifetime);
            return token;
        }
    }

    public void Validate(string token, AssistBinding binding, string origin, string observedSteamID, string page)
    {
        if (!AssistTokenSupport.ValidTokenFormat(token)) throw AssistError.Denied;
        lock (gate)
        {
            if (!records.TryGetValue(AssistTokenSupport.Digest(pepper, token), out var record) || !(record.ExpiresAt > now())
                || record.Binding != binding || origin != ExtensionOrigin || observedSteamID != binding.SteamID
                || !(SteamCapturePolicy.Detail(page) is not null || SteamCapturePolicy.IsBackpackPage(page)))
            {
                throw AssistError.Denied;
            }
        }
    }

    public void Revoke(Guid accountID)
    {
        lock (gate) records = records.Where(pair => pair.Value.Binding.AccountID != accountID).ToDictionary(StringComparer.Ordinal);
    }

    public void RevokeAll()
    {
        lock (gate) records.Clear();
    }
}
