using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

namespace Vault.Core;

/// <summary>
/// Vault's file formats and protocols must not depend on the PC's language, so every thread's
/// default culture is invariant. Text shown to the user formats with <see cref="UserCulture"/>.
/// </summary>
public static class UserCulture
{
    /// <summary>The culture Windows gave the process, for dates and numbers shown on screen.</summary>
    public static CultureInfo Current { get; private set; } = CultureInfo.CurrentCulture;

#pragma warning disable CA2255 // Deliberate: must run before any Vault code formats or parses.
    [ModuleInitializer]
    internal static void MakeInvariantTheDefault()
    {
        if (!ReferenceEquals(CultureInfo.CurrentCulture, CultureInfo.InvariantCulture)) Current = CultureInfo.CurrentCulture;
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
    }
#pragma warning restore CA2255
}

/// <summary><c>UUID</c> the way Swift reads and writes it.</summary>
public static class SwiftUuid
{
    /// <summary>Swift's <c>uuidString</c>: upper-case, hyphenated.</summary>
    public static string UuidString(this Guid id) => id.ToString("D").ToUpperInvariant();

    /// <summary>Swift's <c>UUID(uuidString:)</c>: exactly 8-4-4-4-12 hex digits, either case. Null otherwise.</summary>
    public static Guid? Parse(string? text)
    {
        if (text is null || text.Length != 36) return null;
        for (var i = 0; i < 36; i++)
        {
            var c = text[i];
            if (i is 8 or 13 or 18 or 23) { if (c != '-') return null; }
            else if (!char.IsAsciiHexDigit(c)) return null;
        }
        return Guid.ParseExact(text, "D");
    }
}

/// <summary>Number parsing with Swift's strictness.</summary>
public static class SwiftNumber
{
    /// <summary>Swift's <c>Int(text)</c>: an optional sign then ASCII digits. No spaces, no separators. Null otherwise.</summary>
    public static int? ParseInt(string? text)
    {
        var value = ParseInt64(text);
        return value is >= int.MinValue and <= int.MaxValue ? (int)value.Value : null;
    }

    /// <summary>Swift's <c>Int64(text)</c> (and <c>Int(text)</c> where the Swift code needs 64 bits).</summary>
    public static long? ParseInt64(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var start = text[0] is '+' or '-' ? 1 : 0;
        if (start == text.Length) return null;
        for (var i = start; i < text.Length; i++) if (!char.IsAsciiDigit(text[i])) return null;
        return long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    /// <summary>Swift's <c>UInt64(text)</c>: ASCII digits with an optional leading plus.</summary>
    public static ulong? ParseUInt64(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var start = text[0] == '+' ? 1 : 0;
        if (start == text.Length) return null;
        for (var i = start; i < text.Length; i++) if (!char.IsAsciiDigit(text[i])) return null;
        return ulong.TryParse(text.AsSpan(start), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;
    }
}

/// <summary><c>Data(base64Encoded:)</c> with Swift's default strictness.</summary>
public static class SwiftBase64
{
    /// <summary>
    /// Null unless the text is canonical base64: standard alphabet, padded to a multiple of four,
    /// no whitespace. .NET's own decoder skips whitespace, which Swift rejects.
    /// </summary>
    public static byte[]? Decode(string? text)
    {
        if (text is null || text.Length % 4 != 0) return null;
        foreach (var c in text)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '+' or '/' or '=')) return null;
        }
        var buffer = new byte[text.Length / 4 * 3];
        return Convert.TryFromBase64String(text, buffer, out var written) ? buffer[..written] : null;
    }

    /// <summary>The same check for base64 held as UTF-8 bytes, so a secret never becomes a string.</summary>
    public static byte[]? Decode(ReadOnlySpan<byte> utf8)
    {
        if (utf8.Length % 4 != 0) return null;
        foreach (var b in utf8)
        {
            if (!(char.IsAsciiLetterOrDigit((char)b) || b is (byte)'+' or (byte)'/' or (byte)'=')) return null;
        }
        var buffer = new byte[utf8.Length / 4 * 3];
        return System.Buffers.Text.Base64.DecodeFromUtf8(utf8, buffer, out var consumed, out var written) == System.Buffers.OperationStatus.Done
            && consumed == utf8.Length ? buffer[..written] : null;
    }
}

/// <summary>Dates the way Swift's formatters and coders read and write them.</summary>
public static class SwiftDate
{
    /// <summary><c>Date.distantPast</c>. Subtracting from it overflows in .NET; compare, don't subtract.</summary>
    public static readonly DateTimeOffset DistantPast = new(1, 1, 1, 0, 0, 0, TimeSpan.Zero);
    /// <summary><c>Date.distantFuture</c>.</summary>
    public static readonly DateTimeOffset DistantFuture = new(4001, 1, 1, 0, 0, 0, TimeSpan.Zero);
    /// <summary>Swift's reference date, 2001-01-01T00:00:00Z.</summary>
    public static readonly DateTimeOffset ReferenceDate = new(2001, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary><c>Date(timeIntervalSince1970:)</c>.</summary>
    public static DateTimeOffset FromUnixSeconds(double seconds) => DateTimeOffset.UnixEpoch.AddTicks(checked((long)Math.Round(seconds * TimeSpan.TicksPerSecond)));

    /// <summary><c>timeIntervalSince1970</c>.</summary>
    public static double ToUnixSeconds(this DateTimeOffset date) => (double)(date.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) / TimeSpan.TicksPerSecond;

    /// <summary><c>ISO8601DateFormatter</c> with <c>.withInternetDateTime</c>: whole seconds, UTC, "Z".</summary>
    public static string Iso8601(DateTimeOffset date) => Floor(date, TimeSpan.TicksPerSecond).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    /// <summary><c>ISO8601DateFormatter</c> with <c>[.withInternetDateTime, .withFractionalSeconds]</c>: milliseconds, UTC, "Z".</summary>
    public static string Iso8601Fractional(DateTimeOffset date) => Floor(date, TimeSpan.TicksPerMillisecond).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    /// <summary>Parses what <see cref="Iso8601"/> writes (a numeric offset is accepted in place of "Z"). Null otherwise; fractional seconds are rejected, as Swift does.</summary>
    public static DateTimeOffset? ParseIso8601(string? text) => Parse(text, fractional: false);

    /// <summary>Parses what <see cref="Iso8601Fractional"/> writes. Null otherwise; the fraction is required, as Swift does.</summary>
    public static DateTimeOffset? ParseIso8601Fractional(string? text) => Parse(text, fractional: true);

    private static DateTimeOffset Floor(DateTimeOffset date, long ticks)
    {
        var utc = date.UtcTicks;
        var remainder = utc % ticks;
        if (remainder < 0) remainder += ticks;
        return new DateTimeOffset(utc - remainder, TimeSpan.Zero);
    }

    private static readonly string[] WholeFormats = ["yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:sszzz"];
    private static readonly string[] FractionalFormats = ["yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz"];

    private static DateTimeOffset? Parse(string? text, bool fractional)
    {
        if (text is null) return null;
        // "FFFFFFF" also matches an absent fraction; Swift requires one when asked for it and forbids it otherwise.
        if (fractional != text.Contains('.', StringComparison.Ordinal)) return null;
        // Swift also takes "+0000"; .NET's zzz needs the colon.
        if (text.Length >= 5 && text[^5] is '+' or '-' && text[^3] != ':') text = text.Insert(text.Length - 2, ":");
        return DateTimeOffset.TryParseExact(text, fractional ? FractionalFormats : WholeFormats, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var value) ? value : null;
    }
}

/// <summary>String helpers whose Swift behaviour differs from the nearest .NET call.</summary>
public static class SwiftString
{
    /// <summary>
    /// <c>addingPercentEncoding(withAllowedCharacters:)</c>: UTF-8 bytes of every character outside
    /// <paramref name="allowed"/> become upper-case %XX.
    /// </summary>
    public static string AddingPercentEncoding(string text, Func<char, bool> allowed)
    {
        var result = new StringBuilder(text.Length + 16);
        Span<byte> utf8 = stackalloc byte[4];
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.IsBmp && allowed((char)rune.Value)) { _ = result.Append((char)rune.Value); continue; }
            var count = rune.EncodeToUtf8(utf8);
            for (var i = 0; i < count; i++) _ = result.Append('%').Append(utf8[i].ToString("X2", CultureInfo.InvariantCulture));
        }
        return result.ToString();
    }

    /// <summary><c>CharacterSet.alphanumerics</c> plus "-._~" restricted to ASCII: RFC 3986 unreserved.</summary>
    public static bool IsUrlUnreserved(char c) => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '~';

    /// <summary>Lower-case hex of bytes, e.g. for digests.</summary>
    public static string Hex(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(bytes);

    /// <summary>
    /// <c>trimmingCharacters(in: .whitespacesAndNewlines)</c>: Unicode separators (Zs, Zl, Zp), U+0009 to U+000D
    /// and U+0085. Unlike <see cref="string.Trim()"/>, it keeps the control characters U+001C to U+001F.
    /// </summary>
    public static string TrimmingWhitespaceAndNewlines(this string text)
    {
        static bool Blank(char c) => c is (>= '\u0009' and <= '\u000D') or '\u0085' ||
            CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.SpaceSeparator or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;
        int start = 0, end = text.Length;
        while (start < end && Blank(text[start])) start++;
        while (end > start && Blank(text[end - 1])) end--;
        return start == 0 && end == text.Length ? text : text[start..end];
    }

    /// <summary>Swift's <c>String.count</c>: user-perceived characters, not UTF-16 units.</summary>
    public static int CharacterCount(this string text) => new StringInfo(text).LengthInTextElements;

    /// <summary>Swift's <c>utf8.count</c>.</summary>
    public static int Utf8Count(this string text) => Encoding.UTF8.GetByteCount(text);
}
