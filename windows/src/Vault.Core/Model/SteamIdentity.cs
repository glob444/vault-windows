using System.Globalization;
using System.Text.RegularExpressions;

namespace Vault.Core;

// Port of Sources/VaultCore/SteamIdentity.swift.

/// <summary>
/// Reads a Steam account out of whatever gets pasted: a SteamID64, a profile or
/// trade link, STEAM_0:Y:Z, [U:1:W], or a bare account number. All of them come
/// down to one SteamID64, so a customer saved in one form is found by any other.
/// Custom /id/ links cannot be turned into a number without asking Steam, so they
/// stay a key of their own.
/// </summary>
public static partial class SteamIdentity
{
    /// <summary>SteamID64 of account number 0 for an individual account.</summary>
    public const ulong IndividualBase = 76561197960265728;

    /// <summary>
    /// The first Steam account the text names. <paramref name="bareAccountNumber"/> lets plain digits
    /// count as an account number: only for a field or query that is meant to be a Steam ID.
    /// </summary>
    public static ulong? Id64(string text, bool bareAccountNumber = false)
    {
        var found = Id64s(text, bareAccountNumber);
        return found.Count > 0 ? found[0] : null;
    }

    /// <summary>Keys to compare accounts by: "64:&lt;SteamID64&gt;" or "id:&lt;custom url, lowercased&gt;".</summary>
    public static ValueSet<string> Keys(string text, bool bareAccountNumber = false)
    {
        var keys = new List<string>();
        foreach (var id in Id64s(text, bareAccountNumber)) keys.Add("64:" + id.ToString(CultureInfo.InvariantCulture));
        foreach (var name in Vanities(text)) keys.Add("id:" + ModelText.Lowercased(name));
        return keys.ToValueSet();
    }

    /// <summary>The custom name in a steamcommunity.com/id/&lt;name&gt; link, as typed.</summary>
    public static string? Vanity(string text) => Vanities(text) is { Count: > 0 } names ? names[0] : null;

    /// <summary>
    /// The profile page for what was typed, or null when it names no Steam account. Its <c>absoluteString</c> is
    /// <c>OriginalString</c>. Other links are kept as macOS 14's <c>URL(string:)</c> builds them (invalid characters
    /// percent-encoded); one that .NET's <see cref="Uri"/> cannot hold (for example a port above 65535) yields null.
    /// </summary>
    public static Uri? ProfileURL(string text)
    {
        if (Id64(text, bareAccountNumber: true) is { } id)
            return new Uri("https://steamcommunity.com/profiles/" + id.ToString(CultureInfo.InvariantCulture), UriKind.Absolute);
        // The name is ASCII except for ſ and the Kelvin sign (see VanityPattern), which URL(string:) percent-encodes.
        if (Vanity(text) is { } name)
        {
            return SwiftURLComponents.EncodingInvalidCharacters("https://steamcommunity.com/id/" + name) is { } link
                && Uri.TryCreate(link, UriKind.Absolute, out var profile) ? profile : null;
        }
        var s = text.TrimmingWhitespaceAndNewlines();
        if (SwiftURLComponents.EncodingInvalidCharacters(s) is not { } encoded || SwiftURLComponents.Parse(encoded) is not { } url
            || url.Scheme is not { } scheme || ModelText.Lowercased(scheme) is not ("https" or "http") || string.IsNullOrEmpty(url.Host))
        {
            return null;
        }
        return Uri.TryCreate(encoded, UriKind.Absolute, out var result) ? result : null;
    }

    /// <summary>The same account written the other common ways.</summary>
    public static (string Steam2, string Steam3, ulong AccountNumber)? Formats(ulong id64)
    {
        if (!IsIndividual(id64)) return null;
        var account = id64 - IndividualBase;
        return (string.Create(CultureInfo.InvariantCulture, $"STEAM_0:{account % 2}:{account / 2}"),
                string.Create(CultureInfo.InvariantCulture, $"[U:1:{account}]"), account);
    }

    // MARK: Parsing

    private static List<ulong> Id64s(string text, bool bareAccountNumber)
    {
        var s = ModelText.Lowercased(text.TrimmingWhitespaceAndNewlines());
        var found = new List<ulong>();
        if (s.Length == 0) return found;
        void Add(ulong? id) { if (id is { } value && !found.Contains(value)) found.Add(value); }

        foreach (var groups in Matches(Id64Pattern(), s)) Add(SwiftNumber.ParseUInt64(groups[0]) is { } id && IsIndividual(id) ? id : null);
        foreach (var groups in Matches(PartnerPattern(), s)) Add(FromAccount(groups[0]));
        foreach (var groups in Matches(Steam2Pattern(), s))
        {
            if (SwiftNumber.ParseUInt64(groups[0]) is not { } y || SwiftNumber.ParseUInt64(groups[1]) is not { } z || z > uint.MaxValue / 2) continue;
            Add(FromAccount((z * 2 + y).ToString(CultureInfo.InvariantCulture)));
        }
        foreach (var groups in Matches(Steam3Pattern(), s)) Add(FromAccount(groups[0]));
        if (bareAccountNumber && found.Count == 0 && s.CharacterCount() is >= 1 and <= 10 && s.All(char.IsAsciiDigit))
        {
            Add(FromAccount(s));
        }
        return found;
    }

    private static List<string> Vanities(string text) =>
        Matches(VanityPattern(), text.TrimmingWhitespaceAndNewlines()).Select(groups => groups[0]).ToList();

    private static bool IsIndividual(ulong id) => id > IndividualBase && id - IndividualBase <= uint.MaxValue;

    private static ulong? FromAccount(string digits)
    {
        if (SwiftNumber.ParseUInt64(digits) is not { } account || account == 0 || account > uint.MaxValue) return null;
        return IndividualBase + account;
    }

    /// <summary>The capture groups of every match.</summary>
    private static IEnumerable<List<string>> Matches(Regex regex, string s) =>
        regex.Matches(s).Select(match => match.Groups.Cast<System.Text.RegularExpressions.Group>().Skip(1)
            .Where(group => group.Success).Select(group => group.Value).ToList());

    // The patterns are Swift's, compiled with `.caseInsensitive` as NSRegularExpression (ICU) is. ICU's
    // case-insensitive classes also hold U+017F (ſ, folds to s) and U+212A (Kelvin sign, folds to k); the
    // classes name them explicitly, and so do the literal s's, so the result does not depend on .NET's case table.
    // Letters around a number rule out hex strings such as wallet addresses.
    [GeneratedRegex(@"(?<![0-9a-zſK])(7656119[0-9]{10})(?![0-9a-zſK])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Id64Pattern();

    [GeneratedRegex(@"[?&]partner=([0-9]{1,10})(?![0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PartnerPattern();

    [GeneratedRegex(@"(?<![0-9a-zſK])[sſ]team_[0-5]:([01]):([0-9]{1,10})(?![0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Steam2Pattern();

    [GeneratedRegex(@"(?<![0-9a-zſK])u:1:([0-9]{1,10})(?![0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Steam3Pattern();

    [GeneratedRegex(@"[sſ]teamcommunity\.com/id/([A-Za-z0-9_ſK-]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VanityPattern();
}
