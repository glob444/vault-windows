using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Vault.Core;

/// <summary>Swift's <c>JSONEncoder.DateEncodingStrategy</c> / <c>JSONDecoder.DateDecodingStrategy</c>.</summary>
public enum JsonDateStrategy
{
    /// <summary>Swift's default: a number, seconds since 2001-01-01T00:00:00Z.</summary>
    DeferredToDate,
    /// <summary><c>.iso8601</c>: "2026-01-02T03:04:05Z", whole seconds.</summary>
    Iso8601,
    SecondsSince1970,
    MillisecondsSince1970,
}

/// <summary>Order of object keys when <c>sortedKeys</c> is on.</summary>
public enum JsonKeyOrder
{
    /// <summary>By UTF-8 bytes: what current Foundation writes.</summary>
    Utf8,
    /// <summary>Numeric, case-insensitive, forced ordering: what Foundation wrote for apps built with older SDKs.</summary>
    LegacyFoundation,
}

/// <summary>An explicit Swift raw value, for <c>case foo = "bar"</c>. Without it the raw value is the member name with its first letter lower-cased.</summary>
[AttributeUsage(AttributeTargets.Field)]
public sealed class RawValueAttribute(string value) : Attribute
{
    public string Value => value;
}

/// <summary>Marks a C# enum that ports a Swift <c>enum X: Int, Codable</c>: it encodes as a number.</summary>
[AttributeUsage(AttributeTargets.Enum)]
public sealed class IntRawValueAttribute : Attribute;

/// <summary>
/// Marks a non-nullable property that a hand-written Swift <c>init(from:)</c> reads with
/// <c>decodeIfPresent(...) ?? default</c>: the key may be missing, and the property initializer supplies the default.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class SwiftDefaultAttribute : Attribute;

/// <summary>
/// JSON with Swift <c>Codable</c> semantics. All Vault JSON goes through here, never through
/// <see cref="JsonSerializer"/> directly, so files written on a Mac and on Windows stay interchangeable.
/// <list type="bullet">
/// <item>Every serialized property carries <c>[JsonPropertyName]</c> with the Swift key; computed properties carry <c>[JsonIgnore]</c>. Anything else throws.</item>
/// <item>A non-nullable property is required when decoding, as in Swift's synthesized <c>init(from:)</c>, unless marked <see cref="SwiftDefaultAttribute"/>.</item>
/// <item>Null properties are omitted when encoding; unknown keys are ignored when decoding.</item>
/// <item><c>Guid</c> is an upper-case UUID string, enums are their Swift raw values, bytes are base64.</item>
/// </list>
/// </summary>
public static class VaultJson
{
    private const int MaxDepth = 512;

    private static readonly JsonSerializerOptions[] Cached =
        [.. Enum.GetValues<JsonDateStrategy>().Select(CreateOptions)];

    /// <summary>The serializer options behind <see cref="Encode{T}"/> and <see cref="Decode{T}(ReadOnlySpan{byte}, JsonDateStrategy)"/>.</summary>
    public static JsonSerializerOptions Options(JsonDateStrategy dates = JsonDateStrategy.DeferredToDate) => Cached[(int)dates];

    /// <summary><c>JSONEncoder().encode(value)</c> with the given strategy and output formatting.</summary>
    public static byte[] Encode<T>(T value, JsonDateStrategy dates = JsonDateStrategy.DeferredToDate, bool sortedKeys = false,
        bool prettyPrinted = false, bool withoutEscapingSlashes = false, JsonKeyOrder keyOrder = JsonKeyOrder.Utf8) =>
        Serialize(JsonSerializer.SerializeToNode(value, Options(dates)), sortedKeys, prettyPrinted, withoutEscapingSlashes, keyOrder);

    public static string EncodeToString<T>(T value, JsonDateStrategy dates = JsonDateStrategy.DeferredToDate, bool sortedKeys = false,
        bool prettyPrinted = false, bool withoutEscapingSlashes = false, JsonKeyOrder keyOrder = JsonKeyOrder.Utf8) =>
        SerializeToString(JsonSerializer.SerializeToNode(value, Options(dates)), sortedKeys, prettyPrinted, withoutEscapingSlashes, keyOrder);

    /// <summary><c>JSONDecoder().decode(T.self, from: json)</c>. Throws <see cref="JsonException"/> where Swift throws <c>DecodingError</c>.</summary>
    public static T Decode<T>(ReadOnlySpan<byte> json, JsonDateStrategy dates = JsonDateStrategy.DeferredToDate)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(Utf8(json, out _), Options(dates)) ?? throw new JsonException("The JSON value is null.");
        }
        catch (Exception error) when (error is InvalidOperationException or FormatException)
        {
            throw new JsonException(error.Message, error);
        }
    }

    public static T Decode<T>(string json, JsonDateStrategy dates = JsonDateStrategy.DeferredToDate) =>
        Decode<T>(Encoding.UTF8.GetBytes(json), dates);

    /// <summary>Decodes a value that was already parsed, e.g. one member of a <see cref="Parse(ReadOnlySpan{byte}, bool)"/> result.</summary>
    public static T Decode<T>(JsonNode? node, JsonDateStrategy dates = JsonDateStrategy.DeferredToDate)
    {
        try
        {
            return node.Deserialize<T>(Options(dates)) ?? throw new JsonException("The JSON value is null.");
        }
        catch (Exception error) when (error is InvalidOperationException or FormatException)
        {
            throw new JsonException(error.Message, error);
        }
    }

    /// <summary>
    /// <c>JSONSerialization.jsonObject(with:)</c>. The top level must be an object or an array unless
    /// <paramref name="allowFragments"/> is set. A byte-order mark is accepted; a repeated key keeps its last value.
    /// </summary>
    public static JsonNode? Parse(ReadOnlySpan<byte> json, bool allowFragments = false)
    {
        var utf8 = Utf8(json, out var transcoded);
        using var document = JsonDocument.Parse(transcoded ?? utf8.ToArray(),
            new JsonDocumentOptions { MaxDepth = MaxDepth, AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow });
        var root = document.RootElement;
        if (!allowFragments && root.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
            throw new JsonException("JSON text did not start with array or object and option to allow fragments not set.");
        return ToNode(root);
    }

    public static JsonNode? Parse(string json, bool allowFragments = false) => Parse(Encoding.UTF8.GetBytes(json), allowFragments);

    /// <summary><c>try? JSONSerialization.jsonObject(with:) as? [String: Any]</c>: the object, or null for anything else.</summary>
    public static JsonObject? ParseObject(ReadOnlySpan<byte> json)
    {
        try { return Parse(json) as JsonObject; }
        catch (JsonException) { return null; }
    }

    public static JsonObject? ParseObject(string json) => ParseObject(Encoding.UTF8.GetBytes(json));

    /// <summary><c>JSONSerialization.data(withJSONObject:options:)</c>, in Swift's exact output format.</summary>
    public static byte[] Serialize(JsonNode? node, bool sortedKeys = false, bool prettyPrinted = false,
        bool withoutEscapingSlashes = false, JsonKeyOrder keyOrder = JsonKeyOrder.Utf8) =>
        Encoding.UTF8.GetBytes(SerializeToString(node, sortedKeys, prettyPrinted, withoutEscapingSlashes, keyOrder));

    public static string SerializeToString(JsonNode? node, bool sortedKeys = false, bool prettyPrinted = false,
        bool withoutEscapingSlashes = false, JsonKeyOrder keyOrder = JsonKeyOrder.Utf8)
    {
        var text = new StringBuilder(256);
        Comparison<string>? order = !sortedKeys ? null : keyOrder == JsonKeyOrder.Utf8 ? CompareUtf8 : CompareLegacyFoundation;
        Write(text, node, order, prettyPrinted, !withoutEscapingSlashes, 0);
        return text.ToString();
    }

    // MARK: Input encodings

    /// <summary>Foundation detects UTF-8, UTF-16 and UTF-32 with or without a byte-order mark; .NET's reader takes bare UTF-8 only.</summary>
    private static ReadOnlySpan<byte> Utf8(ReadOnlySpan<byte> json, out byte[]? transcoded)
    {
        transcoded = null;
        if (json.StartsWith<byte>([0xEF, 0xBB, 0xBF])) return json[3..];
        Encoding? encoding = null;
        var skip = 0;
        if (json.StartsWith<byte>([0xFF, 0xFE, 0x00, 0x00])) { encoding = new UTF32Encoding(false, false, true); skip = 4; }
        else if (json.StartsWith<byte>([0x00, 0x00, 0xFE, 0xFF])) { encoding = new UTF32Encoding(true, false, true); skip = 4; }
        else if (json.StartsWith<byte>([0xFF, 0xFE])) { encoding = new UnicodeEncoding(false, false, true); skip = 2; }
        else if (json.StartsWith<byte>([0xFE, 0xFF])) { encoding = new UnicodeEncoding(true, false, true); skip = 2; }
        else if (json.Length >= 4 && json[0] != 0 && json[1] == 0 && json[2] != 0 && json[3] == 0) encoding = new UnicodeEncoding(false, false, true);
        else if (json.Length >= 4 && json[0] == 0 && json[1] != 0 && json[2] == 0 && json[3] != 0) encoding = new UnicodeEncoding(true, false, true);
        if (encoding is null) return json;
        try { transcoded = Encoding.UTF8.GetBytes(encoding.GetString(json[skip..])); }
        catch (ArgumentException error) { throw new JsonException("The JSON text is not valid Unicode.", error); }
        return transcoded;
    }

    private static JsonNode? ToNode(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var result = new JsonObject();
                foreach (var property in element.EnumerateObject()) result[property.Name] = ToNode(property.Value);
                return result;
            case JsonValueKind.Array:
                var array = new JsonArray();
                foreach (var item in element.EnumerateArray()) array.Add(ToNode(item));
                return array;
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                return null;
            default:
                return JsonValue.Create(element.Clone());
        }
    }

    // MARK: Output

    private static void Write(StringBuilder text, JsonNode? node, Comparison<string>? order, bool pretty, bool escapeSlashes, int depth)
    {
        switch (node)
        {
            case null:
                _ = text.Append("null");
                break;
            case JsonObject value:
                var members = value.ToList();
                if (order is not null) members.Sort((a, b) => order(a.Key, b.Key));
                _ = text.Append('{');
                for (var i = 0; i < members.Count; i++)
                {
                    if (i > 0) _ = text.Append(',');
                    NewLine(text, pretty, depth + 1);
                    WriteString(text, members[i].Key, escapeSlashes);
                    _ = text.Append(pretty ? " : " : ":");
                    Write(text, members[i].Value, order, pretty, escapeSlashes, depth + 1);
                }
                // Foundation's pretty printer puts a blank line inside an empty container.
                if (pretty && members.Count == 0) _ = text.Append('\n');
                NewLine(text, pretty, depth);
                _ = text.Append('}');
                break;
            case JsonArray value:
                _ = text.Append('[');
                for (var i = 0; i < value.Count; i++)
                {
                    if (i > 0) _ = text.Append(',');
                    NewLine(text, pretty, depth + 1);
                    Write(text, value[i], order, pretty, escapeSlashes, depth + 1);
                }
                if (pretty && value.Count == 0) _ = text.Append('\n');
                NewLine(text, pretty, depth);
                _ = text.Append(']');
                break;
            default:
                if (node.GetValueKind() == JsonValueKind.String) WriteString(text, node.GetValue<string>(), escapeSlashes);
                else _ = text.Append(node.ToJsonString());
                break;
        }
    }

    private static void NewLine(StringBuilder text, bool pretty, int depth)
    {
        if (pretty) _ = text.Append('\n').Append(' ', depth * 2);
    }

    private static void WriteString(StringBuilder text, string value, bool escapeSlashes)
    {
        _ = text.Append('"');
        foreach (var c in value)
        {
            _ = c switch
            {
                '"' => text.Append("\\\""),
                '\\' => text.Append("\\\\"),
                '/' when escapeSlashes => text.Append("\\/"),
                '\b' => text.Append("\\b"),
                '\f' => text.Append("\\f"),
                '\n' => text.Append("\\n"),
                '\r' => text.Append("\\r"),
                '\t' => text.Append("\\t"),
                < ' ' or '\u007f' => text.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture)),
                _ => text.Append(c),
            };
        }
        _ = text.Append('"');
    }

    private static int CompareUtf8(string a, string b)
    {
        // UTF-16 ordinal order differs from UTF-8 byte order only for surrogates versus U+E000..U+FFFF.
        var result = string.CompareOrdinal(a, b);
        if (result == 0) return 0;
        return a.AsSpan().ContainsAnyInRange('\ud800', '￿') || b.AsSpan().ContainsAnyInRange('\ud800', '￿')
            ? Encoding.UTF8.GetBytes(a).AsSpan().SequenceCompareTo(Encoding.UTF8.GetBytes(b))
            : result;
    }

    internal static int CompareLegacyFoundation(string a, string b)
    {
        int i = 0, j = 0;
        while (i < a.Length && j < b.Length)
        {
            if (char.IsAsciiDigit(a[i]) && char.IsAsciiDigit(b[j]))
            {
                while (i < a.Length && a[i] == '0') i++;
                while (j < b.Length && b[j] == '0') j++;
                int startA = i, startB = j;
                while (i < a.Length && char.IsAsciiDigit(a[i])) i++;
                while (j < b.Length && char.IsAsciiDigit(b[j])) j++;
                int lengthA = i - startA, lengthB = j - startB;
                if (lengthA != lengthB) return lengthA < lengthB ? -1 : 1;
                var digits = string.CompareOrdinal(a, startA, b, startB, lengthA);
                if (digits != 0) return digits < 0 ? -1 : 1;
                continue;
            }
            char foldedA = char.ToLowerInvariant(a[i]), foldedB = char.ToLowerInvariant(b[j]);
            if (foldedA != foldedB) return foldedA < foldedB ? -1 : 1;
            i++; j++;
        }
        if (i < a.Length) return 1;
        if (j < b.Length) return -1;
        return Math.Sign(string.CompareOrdinal(a, b));
    }

    // MARK: Serializer configuration

    private static JsonSerializerOptions CreateOptions(JsonDateStrategy dates)
    {
        var options = new JsonSerializerOptions
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            RespectNullableAnnotations = true,
            PropertyNameCaseInsensitive = false,
            NumberHandling = JsonNumberHandling.Strict,
            AllowTrailingCommas = false,
            ReadCommentHandling = JsonCommentHandling.Disallow,
            IncludeFields = false,
            MaxDepth = MaxDepth,
            TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { ApplySwiftSemantics } },
        };
        options.Converters.Add(new GuidConverter());
        options.Converters.Add(new IntegerConverter<int>());
        options.Converters.Add(new IntegerConverter<long>());
        options.Converters.Add(new IntegerConverter<uint>());
        options.Converters.Add(new IntegerConverter<ulong>());
        options.Converters.Add(new IntegerConverter<short>());
        options.Converters.Add(new IntegerConverter<ushort>());
        options.Converters.Add(new IntegerConverter<byte>());
        options.Converters.Add(new IntegerConverter<sbyte>());
        options.Converters.Add(new DateConverter(dates));
        options.Converters.Add(new ValueBytesConverter());
        options.Converters.Add(new SwiftEnumConverterFactory());
        options.Converters.Add(new ValueListConverterFactory());
        options.Converters.Add(new ValueSetConverterFactory());
        options.Converters.Add(new ValueDictionaryConverterFactory());
        options.MakeReadOnly();
        return options;
    }

    private static void ApplySwiftSemantics(JsonTypeInfo info)
    {
        if (info.Kind != JsonTypeInfoKind.Object) return;
        if (info.Type.Namespace is not { } space || !space.StartsWith("Vault", StringComparison.Ordinal)) return;
        foreach (var property in info.Properties)
        {
            var attributes = property.AttributeProvider;
            if (attributes is not null && attributes.IsDefined(typeof(JsonIgnoreAttribute), inherit: true)) continue;
            if (attributes is null || !attributes.IsDefined(typeof(JsonPropertyNameAttribute), inherit: true))
            {
                throw new VaultJsonContractException(
                    $"{info.Type.FullName}.{property.Name} must carry [JsonPropertyName(\"swiftKey\")], or [JsonIgnore] if Swift does not encode it.");
            }
            if (attributes.IsDefined(typeof(SwiftDefaultAttribute), inherit: true))
            {
                // decodeIfPresent(...) ?? default: an explicit null counts as a missing key, so the default stays.
                if (property.Set is { } set)
                {
                    if (property.PropertyType.IsValueType && Nullable.GetUnderlyingType(property.PropertyType) is null)
                    {
                        property.CustomConverter = (JsonConverter)Activator.CreateInstance(typeof(NullAsMissingConverter<>).MakeGenericType(property.PropertyType))!;
                        property.Set = (target, value) => { if (!NullAsMissing.Consume()) set(target, value); };
                    }
                    else
                    {
                        property.IsSetNullable = true;
                        property.Set = (target, value) => { if (value is not null) set(target, value); };
                    }
                }
            }
            else if (property.Set is not null && !property.IsSetNullable)
            {
                property.IsRequired = true;
            }
        }
    }

    /// The value read for a [SwiftDefault] value-type property was null: the setter must leave the default alone.
    /// The converter and the setter run back to back on one thread, so a thread-static flag carries the fact across.
    private static class NullAsMissing
    {
        [ThreadStatic] private static bool wasNull;
        public static void Mark() => wasNull = true;
        public static bool Consume()
        {
            var value = wasNull;
            wasNull = false;
            return value;
        }
    }

    private sealed class NullAsMissingConverter<T> : JsonConverter<T> where T : struct
    {
        public override bool HandleNull => true;

        public override T Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.Null) return JsonSerializer.Deserialize<T>(ref reader, options);
            NullAsMissing.Mark();
            return default;
        }

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) => JsonSerializer.Serialize(writer, value, options);
    }

    /// Swift's JSONDecoder reads an integer from any JSON number whose value is a whole number in range:
    /// first as digits, and failing that through a Double (so 1.0 and 1e3 are accepted, 1.5 is not).
    private sealed class IntegerConverter<T> : JsonConverter<T> where T : struct, System.Numerics.IBinaryInteger<T>, System.Numerics.IMinMaxValue<T>
    {
        public override T Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.Number) throw new JsonException($"Expected to decode {typeof(T).Name} but found another type instead.");
            if (reader.TryGetInt64(out var signed))
            {
                try { return T.CreateChecked(signed); }
                catch (OverflowException) { throw NotRepresentable(); }
            }
            if (reader.TryGetUInt64(out var unsigned))
            {
                try { return T.CreateChecked(unsigned); }
                catch (OverflowException) { throw NotRepresentable(); }
            }
            if (!reader.TryGetDouble(out var number) || !double.IsFinite(number) || number != Math.Truncate(number)) throw NotRepresentable();
            // Compare in double: both bounds of every type here are exact or round outward, and the casts below are checked again.
            if (number < (double)(Int128)long.MinValue || number >= 18446744073709551616.0) throw NotRepresentable();
            try { return number < 0 ? T.CreateChecked((long)number) : T.CreateChecked((ulong)number); }
            catch (OverflowException) { throw NotRepresentable(); }
        }

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
        {
            if (T.IsNegative(value)) writer.WriteNumberValue(long.CreateChecked(value));
            else writer.WriteNumberValue(ulong.CreateChecked(value));
        }

        public override T ReadAsPropertyName(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            throw new NotSupportedException("Integer-keyed dictionaries are not encoded as JSON objects by Swift.");

        private static JsonException NotRepresentable() => new($"Number is not representable in Swift as {typeof(T).Name}.");
    }

    private sealed class GuidConverter : JsonConverter<Guid>
    {
        public override Guid Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            (reader.TokenType == JsonTokenType.String ? SwiftUuid.Parse(reader.GetString()) : null)
            ?? throw new JsonException("Attempted to decode UUID from invalid UUID string.");

        public override void Write(Utf8JsonWriter writer, Guid value, JsonSerializerOptions options) => writer.WriteStringValue(value.UuidString());

        public override Guid ReadAsPropertyName(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => throw UuidKeys();
        public override void WriteAsPropertyName(Utf8JsonWriter writer, Guid value, JsonSerializerOptions options) => throw UuidKeys();

        private static NotSupportedException UuidKeys() => new(
            "Swift encodes a [UUID: Value] dictionary as a flat array of alternating keys and values, not as an object. " +
            "Port it as the Swift code stores it (most Vault dictionaries are keyed by uuidString), or write a converter for the array form.");
    }

    private sealed class DateConverter(JsonDateStrategy strategy) : JsonConverter<DateTimeOffset>
    {
        // Swift's Date is a Double and survives its own JSON exactly. .NET counts 100 ns ticks, which a Double of
        // seconds cannot always hold, so numbers are read and written as decimals: a date written here reads back
        // equal, and a date written by Swift lands on the nearest tick.
        public override DateTimeOffset Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            switch (strategy)
            {
                case JsonDateStrategy.Iso8601:
                    return (reader.TokenType == JsonTokenType.String ? SwiftDate.ParseIso8601(reader.GetString()) : null)
                        ?? throw new JsonException("Expected date string to be ISO8601-formatted.");
                case JsonDateStrategy.SecondsSince1970:
                    return FromTicks(DateTimeOffset.UnixEpoch, Number(ref reader) * TimeSpan.TicksPerSecond);
                case JsonDateStrategy.MillisecondsSince1970:
                    return FromTicks(DateTimeOffset.UnixEpoch, Number(ref reader) * TimeSpan.TicksPerMillisecond);
                default:
                    return FromTicks(SwiftDate.ReferenceDate, Number(ref reader) * TimeSpan.TicksPerSecond);
            }
        }

        public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options)
        {
            switch (strategy)
            {
                case JsonDateStrategy.Iso8601: writer.WriteStringValue(SwiftDate.Iso8601(value)); break;
                case JsonDateStrategy.SecondsSince1970: writer.WriteNumberValue((decimal)(value.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) / TimeSpan.TicksPerSecond); break;
                case JsonDateStrategy.MillisecondsSince1970: writer.WriteNumberValue((decimal)(value.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) / TimeSpan.TicksPerMillisecond); break;
                default: writer.WriteNumberValue((decimal)(value.UtcTicks - SwiftDate.ReferenceDate.UtcTicks) / TimeSpan.TicksPerSecond); break;
            }
        }

        private static DateTimeOffset FromTicks(DateTimeOffset origin, decimal ticks)
        {
            try { return origin.AddTicks((long)Math.Round(ticks, MidpointRounding.AwayFromZero)); }
            catch (Exception error) when (error is OverflowException or ArgumentOutOfRangeException) { throw new JsonException("The date is out of range.", error); }
        }

        private static decimal Number(ref Utf8JsonReader reader)
        {
            if (reader.TokenType != JsonTokenType.Number) throw new JsonException("Expected a number for a date.");
            if (reader.TryGetDecimal(out var exact)) return exact;
            try { return (decimal)reader.GetDouble(); }
            catch (OverflowException error) { throw new JsonException("The date is out of range.", error); }
        }
    }

    private sealed class ValueBytesConverter : JsonConverter<ValueBytes>
    {
        public override ValueBytes Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            (reader.TokenType == JsonTokenType.String ? SwiftBase64.Decode(reader.GetString()) : null) is { } bytes
                ? new ValueBytes(bytes)
                : throw new JsonException("Encountered Data is not valid Base64.");

        public override void Write(Utf8JsonWriter writer, ValueBytes value, JsonSerializerOptions options) => writer.WriteStringValue(value.ToBase64());
    }

    private sealed class SwiftEnumConverterFactory : JsonConverterFactory
    {
        public override bool CanConvert(Type type) => type.IsEnum;
        public override JsonConverter CreateConverter(Type type, JsonSerializerOptions options) =>
            (JsonConverter)Activator.CreateInstance(typeof(SwiftEnumConverter<>).MakeGenericType(type))!;
    }

    private sealed class SwiftEnumConverter<T> : JsonConverter<T> where T : struct, Enum
    {
        private static readonly bool Numeric = typeof(T).IsDefined(typeof(IntRawValueAttribute), false);

        public override T Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            if (Numeric)
            {
                if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out var number) && SwiftEnum.FromIntRawValue<T>(number) is { } numbered) return numbered;
            }
            else if (reader.TokenType == JsonTokenType.String && SwiftEnum.FromRawValue<T>(reader.GetString()) is { } named) return named;
            throw new JsonException($"Cannot initialize {typeof(T).Name} from invalid raw value.");
        }

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
        {
            if (Numeric) writer.WriteNumberValue(Convert.ToInt64(value, CultureInfo.InvariantCulture));
            else writer.WriteStringValue(value.RawValue());
        }
    }

    private sealed class ValueListConverterFactory : JsonConverterFactory
    {
        public override bool CanConvert(Type type) => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ValueList<>);
        public override JsonConverter CreateConverter(Type type, JsonSerializerOptions options) =>
            (JsonConverter)Activator.CreateInstance(typeof(ValueListConverter<>).MakeGenericType(type.GetGenericArguments()))!;
    }

    private sealed class ValueListConverter<T> : JsonConverter<ValueList<T>>
    {
        public override ValueList<T> Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.StartArray) throw new JsonException("Expected to decode Array.");
            var items = new List<T>();
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                var item = JsonSerializer.Deserialize<T>(ref reader, options);
                // Swift arrays of optionals are not used in Vault's models: a null element is always an error there.
                if (item is null) throw new JsonException("Expected a value but found null instead.");
                items.Add(item);
            }
            return items.ToValueList();
        }

        public override void Write(Utf8JsonWriter writer, ValueList<T> value, JsonSerializerOptions options)
        {
            writer.WriteStartArray();
            foreach (var item in value) JsonSerializer.Serialize(writer, item, options);
            writer.WriteEndArray();
        }
    }

    private sealed class ValueSetConverterFactory : JsonConverterFactory
    {
        public override bool CanConvert(Type type) => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ValueSet<>);
        public override JsonConverter CreateConverter(Type type, JsonSerializerOptions options) =>
            (JsonConverter)Activator.CreateInstance(typeof(ValueSetConverter<>).MakeGenericType(type.GetGenericArguments()))!;
    }

    /// A Swift Set encodes as an array in no particular order, and decoding drops repeats.
    private sealed class ValueSetConverter<T> : JsonConverter<ValueSet<T>> where T : notnull
    {
        public override ValueSet<T> Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.StartArray) throw new JsonException("Expected to decode Array.");
            var items = new List<T>();
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                items.Add(JsonSerializer.Deserialize<T>(ref reader, options) ?? throw new JsonException("Expected a value but found null instead."));
            }
            return items.ToValueSet();
        }

        public override void Write(Utf8JsonWriter writer, ValueSet<T> value, JsonSerializerOptions options)
        {
            writer.WriteStartArray();
            foreach (var item in value) JsonSerializer.Serialize(writer, item, options);
            writer.WriteEndArray();
        }
    }

    private sealed class ValueDictionaryConverterFactory : JsonConverterFactory
    {
        public override bool CanConvert(Type type) => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ValueDictionary<,>);

        public override JsonConverter CreateConverter(Type type, JsonSerializerOptions options)
        {
            var arguments = type.GetGenericArguments();
            if (arguments[0] != typeof(string))
            {
                throw new NotSupportedException(
                    "Only string-keyed dictionaries encode as JSON objects in Swift. Other key types encode as a flat array of alternating keys and values.");
            }
            return (JsonConverter)Activator.CreateInstance(typeof(ValueDictionaryConverter<>).MakeGenericType(arguments[1]))!;
        }
    }

    private sealed class ValueDictionaryConverter<TValue> : JsonConverter<ValueDictionary<string, TValue>>
    {
        public override ValueDictionary<string, TValue> Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.StartObject) throw new JsonException("Expected to decode Dictionary.");
            var items = new Dictionary<string, TValue>(StringComparer.Ordinal);
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                var key = reader.GetString()!;
                _ = reader.Read();
                var item = JsonSerializer.Deserialize<TValue>(ref reader, options);
                if (item is null) throw new JsonException("Expected a value but found null instead.");
                items[key] = item;
            }
            return items.ToValueDictionary();
        }

        public override void Write(Utf8JsonWriter writer, ValueDictionary<string, TValue> value, JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            foreach (var pair in value)
            {
                writer.WritePropertyName(pair.Key);
                JsonSerializer.Serialize(writer, pair.Value, options);
            }
            writer.WriteEndObject();
        }
    }
}

/// <summary>A type is missing its JSON annotations. A programming error, never a decoding failure, so nothing catches it.</summary>
public sealed class VaultJsonContractException(string message) : Exception(message);

/// <summary>Swift raw values and <c>CaseIterable</c> for C# enums.</summary>
public static class SwiftEnum
{
    private static class Cache<T> where T : struct, Enum
    {
        public static readonly T[] Cases = Enum.GetValues<T>();
        public static readonly Dictionary<T, string> Names = Cases.Distinct().ToDictionary(value => value, Name);
        public static readonly Dictionary<string, T> Values = Names.ToDictionary(pair => pair.Value, pair => pair.Key, StringComparer.Ordinal);

        private static string Name(T value)
        {
            var member = Enum.GetName(value)!;
            var field = typeof(T).GetField(member, BindingFlags.Public | BindingFlags.Static)!;
            return field.GetCustomAttribute<RawValueAttribute>()?.Value ?? char.ToLowerInvariant(member[0]) + member[1..];
        }
    }

    /// <summary>Swift's <c>rawValue</c> for a string-backed enum.</summary>
    public static string RawValue<T>(this T value) where T : struct, Enum =>
        Cache<T>.Names.TryGetValue(value, out var name) ? name : throw new ArgumentOutOfRangeException(nameof(value), value, "Not a declared case.");

    /// <summary>Swift's <c>init?(rawValue:)</c> for a string-backed enum.</summary>
    public static T? FromRawValue<T>(string? rawValue) where T : struct, Enum =>
        rawValue is not null && Cache<T>.Values.TryGetValue(rawValue, out var value) ? value : null;

    /// <summary>Swift's <c>init?(rawValue:)</c> for an Int-backed enum.</summary>
    public static T? FromIntRawValue<T>(long rawValue) where T : struct, Enum
    {
        foreach (var value in Cache<T>.Cases) if (Convert.ToInt64(value, CultureInfo.InvariantCulture) == rawValue) return value;
        return null;
    }

    /// <summary>Swift's <c>allCases</c>, in declaration order (the enum must use default numbering).</summary>
    public static IReadOnlyList<T> AllCases<T>() where T : struct, Enum => Cache<T>.Cases;
}
