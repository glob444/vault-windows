using System.Globalization;
using Vault.Core;

namespace Vault.App.Views;

/// <summary>
/// The Foundation date styles the account screens show, formatted with <see cref="UserCulture.Current"/> in the
/// local time zone. Windows has no direct equivalent of these styles, so each is built from the culture's
/// patterns as described below; in English they read as on the Mac.
/// </summary>
internal static class AccountDateText
{
    /// <summary><c>.formatted(date: .abbreviated, time: .omitted)</c>: "Dec 17, 2026" (the long date pattern without the weekday, month abbreviated).</summary>
    public static string Abbreviated(DateTimeOffset date) => Local(date).ToString(AbbreviatedPattern(Culture), Culture);

    /// <summary><c>.formatted(date: .abbreviated, time: .shortened)</c>: "Dec 17, 2026 at 3:04 PM".</summary>
    public static string AbbreviatedShortTime(DateTimeOffset date) => Abbreviated(date) + " at " + Local(date).ToString("t", Culture);

    /// <summary><c>.formatted(date: .long, time: .shortened)</c>: "December 17, 2026 at 3:04 PM".</summary>
    public static string LongShortTime(DateTimeOffset date) =>
        Local(date).ToString(WithoutWeekday(Culture.DateTimeFormat.LongDatePattern), Culture) + " at " + Local(date).ToString("t", Culture);

    /// <summary><c>.formatted(date: .complete, time: .standard)</c>: "Wednesday, December 17, 2026 at 3:04:05 PM".</summary>
    public static string CompleteStandardTime(DateTimeOffset date) => Local(date).ToString("D", Culture) + " at " + Local(date).ToString("T", Culture);

    /// <summary><c>.formatted(date: .omitted, time: .standard)</c>: "3:04:05 PM".</summary>
    public static string StandardTime(DateTimeOffset date) => Local(date).ToString("T", Culture);

    /// <summary>
    /// <c>.formatted(.relative(presentation: .named))</c> in English, as swift-foundation's
    /// <c>Date.RelativeFormatStyle</c> computes it: the calendar difference from now in years, months, weeks,
    /// days, hours, minutes and seconds; the largest unit that is not zero, rounded up when the next smaller unit
    /// is at least half of its range; "yesterday", "last week" and so on for one unit; "now" when nothing differs.
    /// </summary>
    public static string RelativeNamed(DateTimeOffset date, DateTimeOffset now)
    {
        var from = Local(now);
        var to = Local(date);
        var past = to < from;
        var (earlier, later) = past ? (to, from) : (from, to);

        // Calendar.dateComponents([.year, .month, .weekOfMonth, .day, .hour, .minute, .second], from:to:).
        var cursor = earlier;
        var years = 0;
        while (cursor.AddYears(years + 1) <= later) years++;
        cursor = cursor.AddYears(years);
        var months = 0;
        while (cursor.AddMonths(months + 1) <= later) months++;
        cursor = cursor.AddMonths(months);
        var remainder = later - cursor;
        var weeks = remainder.Days / 7;
        var days = remainder.Days % 7;
        int[] values = [years, months, weeks, days, remainder.Hours, remainder.Minutes, remainder.Seconds];
        // Half of the next smaller unit's range: months in a year, weeks in a month, days in a week, hours in a
        // day, minutes in an hour, seconds in a minute.
        int[] halves = [6, 2, 4, 12, 30, 30, 0];
        string[] units = ["year", "month", "week", "day", "hour", "minute", "second"];

        var index = Array.FindIndex(values, value => value != 0);
        if (index < 0) return "now";
        var count = values[index];
        if (index + 1 < values.Length && values[index + 1] >= halves[index]) count++;

        if (count == 1)
        {
            switch (units[index])
            {
                case "day": return past ? "yesterday" : "tomorrow";
                case "week": return past ? "last week" : "next week";
                case "month": return past ? "last month" : "next month";
                case "year": return past ? "last year" : "next year";
            }
        }
        var text = count.ToString(Culture) + " " + units[index] + (count == 1 ? "" : "s");
        return past ? text + " ago" : "in " + text;
    }

    private static CultureInfo Culture => UserCulture.Current;

    private static DateTime Local(DateTimeOffset date) => date.ToLocalTime().DateTime;

    private static string AbbreviatedPattern(CultureInfo culture) =>
        WithoutWeekday(culture.DateTimeFormat.LongDatePattern).Replace("MMMM", "MMM", StringComparison.Ordinal);

    /// <summary>The pattern without its weekday ("dddd, " in "dddd, MMMM d, yyyy").</summary>
    private static string WithoutWeekday(string pattern)
    {
        var start = pattern.IndexOf("dddd", StringComparison.Ordinal);
        if (start < 0) return pattern;
        var end = start + 4;
        while (end < pattern.Length && (pattern[end] == ',' || pattern[end] == ' ' || pattern[end] == '.')) end++;
        // A weekday at the end ("d MMMM yyyy, dddd"): drop the separator before it instead.
        if (end >= pattern.Length) return pattern[..start].TrimEnd(',', ' ');
        return pattern[..start] + pattern[end..];
    }
}
