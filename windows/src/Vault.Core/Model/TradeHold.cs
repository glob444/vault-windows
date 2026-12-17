using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vault.Core;

// Port of Sources/VaultCore/TradeHold.swift.

/// <summary>
/// Steam holds trades for a while after a new mobile authenticator. The hold
/// counts from the later of Vault's own activation stamp and the maFile's
/// <c>server_time</c> (its AddAuthenticator time), so a stale stamp cannot outlive a
/// replaced maFile. An unknown link time shows no hold.
/// </summary>
public static class TradeHold
{
    public const int Days = 15;
    public const double Duration = Days * 86_400;

    public static DateTimeOffset? Start(Account account, DateTimeOffset? now = null)
    {
        var current = now ?? DateTimeOffset.UtcNow;
        if (!account.HasGuard) return null;
        var linked = account.GuardSecrets?.MaFileJSON is { } json ? ServerTime(json, current) : null;
        return (account.GuardAddedAt, linked) switch
        {
            ({ } stamped, { } link) => stamped > link ? stamped : link,
            var (stamped, link) => stamped ?? link,
        };
    }

    /// <summary>Hold starts by account, for accounts whose link time is known.</summary>
    public static ValueDictionary<Guid, DateTimeOffset> Starts(IEnumerable<Account> accounts, DateTimeOffset? now = null)
    {
        var current = now ?? DateTimeOffset.UtcNow;
        var result = new Dictionary<Guid, DateTimeOffset>();
        foreach (var account in accounts)
        {
            if (Start(account, current) is { } date) result[account.Id] = date;
        }
        return result.ToValueDictionary();
    }

    /// <summary>
    /// SDA writes <c>server_time</c> as a number or a string. Out-of-range or
    /// future values are ignored rather than shown as a hold that never ends.
    /// </summary>
    public static DateTimeOffset? ServerTime(string maFileJSON, DateTimeOffset? now = null)
    {
        var current = now ?? DateTimeOffset.UtcNow;
        if (VaultJson.ParseObject(maFileJSON) is not { } json) return null;
        long? seconds = json["server_time"] switch
        {
            // `NSNumber` that is not a boolean: `int64Value` truncates a fraction.
            JsonValue number when number.GetValueKind() == JsonValueKind.Number => Int64Value(number),
            JsonValue text when text.GetValueKind() == JsonValueKind.String =>
                SwiftNumber.ParseInt64(ModelText.TrimmingWhitespaces(text.GetValue<string>())),
            _ => null,
        };
        if (seconds is not { } value || value is < 946_684_800 or > 4_102_444_800) return null;
        var date = SwiftDate.FromUnixSeconds(value);
        return date <= current.AddSeconds(86_400) ? date : null;
    }

    /// <summary>
    /// <c>NSNumber.int64Value</c> of a parsed JSON number. A number outside Int64 has no meaningful value there;
    /// it is out of the accepted range either way, so it reads as null.
    /// </summary>
    private static long? Int64Value(JsonValue number)
    {
        if (number.TryGetValue<long>(out var whole)) return whole;
        var real = double.Parse(number.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture);
        return double.IsFinite(real) && real > long.MinValue && real < long.MaxValue ? (long)Math.Truncate(real) : null;
    }

    /// <summary>Seconds left, or null once the hold is over.</summary>
    public static double? Remaining(DateTimeOffset start, DateTimeOffset now)
    {
        var left = (start.AddSeconds(Duration) - now).TotalSeconds;
        return left > 0 ? left : null;
    }

    /// <summary>"15d", "5h", "12m": rounded up so an active hold never reads zero.</summary>
    public static string ShortLabel(double remaining)
    {
        // Swift's `Int(x)` traps on a value it cannot hold; `checked` throws instead.
        if (remaining >= 86_400) return checked((long)Math.Ceiling(remaining / 86_400)).ToString(CultureInfo.InvariantCulture) + "d";
        if (remaining >= 3_600) return checked((long)Math.Ceiling(remaining / 3_600)).ToString(CultureInfo.InvariantCulture) + "h";
        return Math.Max(1, checked((long)Math.Ceiling(remaining / 60))).ToString(CultureInfo.InvariantCulture) + "m";
    }
}
