using System.Globalization;
using System.Windows.Media;

namespace Vault.App.Design;

/// <summary>
/// Port of the Swift <c>Color(hex:)</c> initializer and <c>Color.hexString</c> (Sheets.swift), which group
/// colors go through. Screens must use this rather than <c>ColorConverter</c>: the parsing rules differ
/// (no alpha, gray for anything unreadable).
/// </summary>
public static class ColorHex
{
    /// <summary>NSColor.systemGray, the color of an unreadable hex string (Swift's <c>?? 0x8E8E93</c>).</summary>
    public const ulong Fallback = 0x8E8E93;

    /// <summary>
    /// <c>Color(hex:)</c>: trims spaces and tabs, drops one leading '#', reads the rest as a 64-bit
    /// hexadecimal number (Swift <c>UInt64(_, radix: 16)</c>) and takes its low 24 bits as RGB.
    /// Anything unreadable is <see cref="Fallback"/>.
    /// </summary>
    public static Color Parse(string? hex)
    {
        var text = TrimWhitespaces(hex ?? "");
        if (text.StartsWith('#')) text = text[1..];
        var value = ParseUInt64Hex(text) ?? Fallback;
        return Color.FromRgb((byte)((value >> 16) & 0xFF), (byte)((value >> 8) & 0xFF), (byte)(value & 0xFF));
    }

    /// <summary><c>hexString</c>: "#RRGGBB", upper case. Alpha is dropped, as the Swift sRGB components are.</summary>
    public static string Format(Color color) =>
        string.Create(CultureInfo.InvariantCulture, $"#{color.R:X2}{color.G:X2}{color.B:X2}");

    /// <summary>
    /// Swift <c>UInt64(text, radix: 16)</c>: an optional '+' (or '-' for zero), then one or more hex digits;
    /// nil on anything else or on overflow.
    /// </summary>
    internal static ulong? ParseUInt64Hex(string text)
    {
        var negative = false;
        var digits = text.AsSpan();
        if (digits.Length > 0 && (digits[0] == '+' || digits[0] == '-'))
        {
            negative = digits[0] == '-';
            digits = digits[1..];
        }
        if (digits.IsEmpty) return null;
        ulong value = 0;
        foreach (var c in digits)
        {
            int digit = c switch
            {
                >= '0' and <= '9' => c - '0',
                >= 'a' and <= 'f' => c - 'a' + 10,
                >= 'A' and <= 'F' => c - 'A' + 10,
                _ => -1,
            };
            if (digit < 0) return null;
            if (value > (ulong.MaxValue - (ulong)digit) / 16) return null;
            value = value * 16 + (ulong)digit;
        }
        // An unsigned type accepts "-0" and nothing else negative.
        if (negative && value != 0) return null;
        return value;
    }

    /// <summary><c>trimmingCharacters(in: .whitespaces)</c>: space separators (Unicode Zs) and tab, not newlines.</summary>
    private static string TrimWhitespaces(string text)
    {
        static bool IsWhitespace(char c) => c == '\t' || CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.SpaceSeparator;
        var start = 0;
        var end = text.Length;
        while (start < end && IsWhitespace(text[start])) start++;
        while (end > start && IsWhitespace(text[end - 1])) end--;
        return text[start..end];
    }
}
