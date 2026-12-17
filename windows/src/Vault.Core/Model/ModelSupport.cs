using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Vault.Core;

// Helpers for the Model package that have no Swift file of their own: step-by-step Codable
// decoding for the hand-written Swift `init(from:)` converters, and Swift's Character
// (grapheme cluster) and case-mapping semantics where the model depends on them.

/// <summary>
/// The pieces of Swift's <c>KeyedDecodingContainer</c> that the model converters use, with Swift's semantics:
/// <c>decode</c> fails on a missing key or a null; <c>decodeIfPresent</c> yields nil for a missing key or a null but
/// still fails on a value of the wrong type; <c>try? decode</c> yields nil for all three.
/// </summary>
internal static class ModelJson
{
    /// <summary><c>decoder.container(keyedBy:)</c>: the value must be a JSON object.</summary>
    public static JsonElement KeyedContainer(ref Utf8JsonReader reader, string type)
    {
        var element = JsonElement.ParseValue(ref reader);
        if (element.ValueKind != JsonValueKind.Object)
            throw new JsonException($"Expected to decode {type} from a dictionary but found {element.ValueKind} instead.");
        return element;
    }

    /// <summary><c>container.contains(key)</c> with a non-null value. A repeated key yields its last value, as in Foundation.</summary>
    private static bool Present(JsonElement container, string key, out JsonElement value) =>
        container.TryGetProperty(key, out value) && value.ValueKind != JsonValueKind.Null;

    /// <summary><c>try container.decode(T.self, forKey:)</c>.</summary>
    public static T Decode<T>(JsonElement container, string key, JsonSerializerOptions options) where T : notnull
    {
        if (!container.TryGetProperty(key, out var value)) throw new JsonException($"No value associated with key \"{key}\".");
        if (value.ValueKind == JsonValueKind.Null) throw new JsonException($"Expected {typeof(T).Name} value for key \"{key}\" but found null instead.");
        return JsonSerializer.Deserialize<T>(value, options) ?? throw new JsonException($"Expected {typeof(T).Name} value for key \"{key}\".");
    }

    /// <summary><c>try container.decodeIfPresent(T.self, forKey:)</c> for a reference type.</summary>
    public static T? DecodeIfPresent<T>(JsonElement container, string key, JsonSerializerOptions options) where T : class =>
        Present(container, key, out var value) ? JsonSerializer.Deserialize<T>(value, options) : null;

    /// <summary><c>try container.decodeIfPresent(T.self, forKey:)</c> for a value type.</summary>
    public static T? DecodeIfPresentValue<T>(JsonElement container, string key, JsonSerializerOptions options) where T : struct =>
        Present(container, key, out var value) ? JsonSerializer.Deserialize<T>(value, options) : null;

    /// <summary><c>try? container.decode(T.self, forKey:)</c> for a reference type: nil when missing, null or of the wrong type.</summary>
    public static T? TryDecode<T>(JsonElement container, string key, JsonSerializerOptions options) where T : class
    {
        if (!Present(container, key, out var value)) return null;
        try { return JsonSerializer.Deserialize<T>(value, options); }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException) { return null; }
    }

    /// <summary><c>try? container.decode(T.self, forKey:)</c> for a value type.</summary>
    public static T? TryDecodeValue<T>(JsonElement container, string key, JsonSerializerOptions options) where T : struct
    {
        if (!Present(container, key, out var value)) return null;
        try { return JsonSerializer.Deserialize<T>(value, options); }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException) { return null; }
    }

    /// <summary><c>try container.encode(value, forKey:)</c>.</summary>
    public static void Encode<T>(Utf8JsonWriter writer, string key, T value, JsonSerializerOptions options)
    {
        writer.WritePropertyName(key);
        JsonSerializer.Serialize(writer, value, options);
    }
}

/// <summary>
/// Swift <c>Character</c> semantics. A Swift <c>Character</c> is an extended grapheme cluster, which is what
/// <see cref="StringInfo"/> calls a text element. Swift's <c>Character</c> properties (<c>isNumber</c>,
/// <c>isLetter</c>, <c>isWhitespace</c>) look at the cluster's first Unicode scalar.
/// </summary>
internal static class ModelText
{
    /// <summary>The Characters of <paramref name="text"/>.</summary>
    public static List<string> Elements(string text)
    {
        var result = new List<string>();
        var enumerator = StringInfo.GetTextElementEnumerator(text);
        while (enumerator.MoveNext()) result.Add(enumerator.GetTextElement());
        return result;
    }

    /// <summary><c>split(separator: Character)</c>: splits on whole Characters equal to the separator and omits empty pieces.</summary>
    public static List<string> Split(string text, string separator)
    {
        var parts = new List<string>();
        var current = new StringBuilder();
        foreach (var element in Elements(text))
        {
            if (string.Equals(element, separator, StringComparison.Ordinal))
            {
                if (current.Length > 0) parts.Add(current.ToString());
                _ = current.Clear();
            }
            else
            {
                _ = current.Append(element);
            }
        }
        if (current.Length > 0) parts.Add(current.ToString());
        return parts;
    }

    private static Rune FirstScalar(string element) => Rune.GetRuneAt(element, 0);

    /// <summary>
    /// <c>Character.isNumber</c>: the first scalar has a Unicode numeric type. .NET knows the numeric values in
    /// UnicodeData.txt; Swift (through ICU) also counts the CJK ideographs that Unihan gives a numeric value. The
    /// common ones are listed here; rarer Unihan numerals (for example U+5EFF, U+5345) are not.
    /// </summary>
    public static bool IsNumber(string element)
    {
        if (element.Length == 0) return false;
        var scalar = FirstScalar(element);
        return Rune.GetNumericValue(scalar) != -1 || UnihanNumerals.Contains(scalar.Value);
    }

    private static readonly HashSet<int> UnihanNumerals =
    [
        0x96F6, 0x4E00, 0x4E8C, 0x4E09, 0x56DB, 0x4E94, 0x516D, 0x4E03, 0x516B, 0x4E5D, 0x5341, 0x767E, 0x5343,
        0x4E07, 0x842C, 0x5104, 0x4EBF, 0x5146,
        0x58F9, 0x8D30, 0x8CB3, 0x53C1, 0x53C3, 0x8086, 0x4F0D, 0x9646, 0x9678, 0x67D2, 0x634C, 0x7396, 0x62FE, 0x4F70, 0x4EDF,
    ];

    /// <summary>
    /// <c>Character.isLetter</c>: the first scalar is Alphabetic. That is every letter, every letter number, and
    /// the circled and squared Latin letters, which Unicode counts as Alphabetic although their category is So.
    /// (Alphabetic also covers some combining vowel signs, which can only start a Character after a break.)
    /// </summary>
    public static bool IsLetter(string element)
    {
        if (element.Length == 0) return false;
        var scalar = FirstScalar(element);
        var value = scalar.Value;
        return Rune.IsLetter(scalar) || Rune.GetUnicodeCategory(scalar) == UnicodeCategory.LetterNumber
            || value is (>= 0x24B6 and <= 0x24E9) or (>= 0x1F130 and <= 0x1F149) or (>= 0x1F150 and <= 0x1F169) or (>= 0x1F170 and <= 0x1F189);
    }

    /// <summary><c>Character.isWhitespace</c>: the first scalar has the White_Space property.</summary>
    public static bool IsWhitespace(string element) => element.Length != 0 && Rune.IsWhiteSpace(FirstScalar(element));

    /// <summary>
    /// <c>String.uppercased()</c>. Swift applies the full Unicode mapping; .NET's invariant mapping is the simple
    /// one. The special mappings that produce ASCII are applied here first (ß to SS and the Latin ligatures), so
    /// text that Swift would turn into ASCII comes out the same. Other special mappings (Greek with iota
    /// subscript, ǰ, ŉ, Armenian ligatures) keep their single-character form here.
    /// </summary>
    public static string Uppercased(string text)
    {
        if (text.AsSpan().IndexOfAny(SpecialUpper) < 0) return text.ToUpperInvariant();
        var expanded = new StringBuilder(text.Length + 8);
        foreach (var c in text)
        {
            _ = c switch
            {
                'ß' => expanded.Append("SS"),
                'ﬀ' => expanded.Append("FF"),
                'ﬁ' => expanded.Append("FI"),
                'ﬂ' => expanded.Append("FL"),
                'ﬃ' => expanded.Append("FFI"),
                'ﬄ' => expanded.Append("FFL"),
                'ﬅ' or 'ﬆ' => expanded.Append("ST"),
                _ => expanded.Append(c),
            };
        }
        return expanded.ToString().ToUpperInvariant();
    }

    private static readonly System.Buffers.SearchValues<char> SpecialUpper =
        System.Buffers.SearchValues.Create("ßﬀﬁﬂﬃﬄﬅﬆ");

    /// <summary>
    /// <c>String.lowercased()</c>. The only unconditional full lowercase mapping is U+0130 (İ), which Swift turns
    /// into "i" plus U+0307; otherwise .NET's invariant mapping is used. One context rule is not applied: Swift
    /// (ICU) lowercases a word-final Σ to ς, this gives σ. The callers (SteamIdentity, SteamDetail.Matches) only
    /// compare the result with ASCII text, so they cannot tell the difference.
    /// </summary>
    public static string Lowercased(string text) =>
        (text.Contains('İ', StringComparison.Ordinal) ? text.Replace("İ", "i̇", StringComparison.Ordinal) : text).ToLowerInvariant();

    /// <summary><c>trimmingCharacters(in: .whitespaces)</c>: general category Zs and the tab, but not newlines.</summary>
    public static string TrimmingWhitespaces(string text)
    {
        static bool Blank(char c) => c == '\t' || CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.SpaceSeparator;
        int start = 0, end = text.Length;
        while (start < end && Blank(text[start])) start++;
        while (end > start && Blank(text[end - 1])) end--;
        return text[start..end];
    }

    /// <summary><c>String(data:encoding: .utf8)</c>: null unless the bytes are valid UTF-8. A byte-order mark is kept as U+FEFF.</summary>
    public static string? DecodeUtf8(ReadOnlySpan<byte> bytes)
    {
        try { return StrictUtf8.GetString(bytes); }
        catch (DecoderFallbackException) { return null; }
    }

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
}
