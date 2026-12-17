using System.Collections;
using System.Collections.Concurrent;
using System.Globalization;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vault.Core;

// Port of Sources/VaultCore/CredentialJSONDecoder.swift.
//
// DESIGN. The Swift file has two halves, and so does this one.
//
// 1. ByteJSONParser is a line-for-line port of Swift's strict parser. It reads a private pinned copy of the
//    input and builds a tree in which every JSON string is a CredentialBytes (pinned, erasable): escapes are
//    decoded straight into a pinned buffer, and no string value ever becomes a .NET string. It gives the
//    same CredentialJSONError for the same malformed input, with the same limits (input size, nesting
//    depth counted on every value, 1024-byte numbers) and the same duplicate-key rule. Utf8JsonReader and
//    JsonSerializer were not used for this half: they count depth differently, reject or accept different
//    inputs (lone surrogate escapes, duplicate keys of ignored members) and cannot report Swift's error cases.
//    The tree and the parser's copy are erased before Decode returns, on success and on failure.
//
// 2. CredentialDecoder and its containers are Swift's Decoder protocol over that tree, with the same
//    answers as Swift's ByteValueDecoder: typeMismatch for a value of the wrong kind, missingValue for a
//    missing key or the end of an array, numbers checked against the target type's range. Types decode
//    the way Swift's Decodable conformances do:
//    - CredentialBytes and any type implementing ICredentialDecodable<T> (Swift's hand-written init(from:)) call
//      their FromDecoder with a CredentialDecoder.
//    - string, bool and the numeric types are Swift's unbox: a string is UTF-8 public metadata.
//    - Guid, DateTimeOffset, ValueBytes and Swift raw-value enums decode as their Swift conformances do
//      (UUID from a string, Date from a Double since 2001, Data from an array of UInt8, an enum from its raw
//      value). Their invalid values throw JsonException, which is Swift's DecodingError.
//    - Arrays, lists, sets and string-keyed dictionaries decode as Swift's Array, Set and Dictionary do.
//    - Every other class or record decodes as Swift's synthesized init(from:): its [JsonPropertyName]
//      properties in declaration order, a nullable property with decodeIfPresent, a [SwiftDefault] property with
//      decodeIfPresent ?? its initializer, every other property with decode (missing -> missingValue).
//      Nullability comes from the property's annotations, including nested ones (ValueList<CredentialBytes?>).
//      Where C# has no annotation to read (the type argument of Decode<T> itself), the outer type is required and
//      reference types nested inside it accept null, as System.Text.Json does; DecodeOptional<T> is Swift's
//      decode(T?.self).
//    Every CredentialBytes the decoder creates is erased if the decode fails, as Swift's ARC erases the
//    partially built value; on success the caller owns them.
//
// Swift compares dictionary keys as Strings, that is by canonical equivalence: "é" and "é" are the same
// key, and a document holding both has a duplicate key. The object nodes here compare keys the same way (NFC).

/// <summary>Fixed errors never interpolate response bytes, keys, values or credentials.</summary>
public sealed class CredentialJSONError : Exception, IEquatable<CredentialJSONError>
{
    public enum Case { Malformed, DuplicateKey, LimitExceeded, TypeMismatch, MissingValue, RequiresByteDecoder }

    public Case Kind { get; }

    private CredentialJSONError(Case kind) => Kind = kind;

    public static CredentialJSONError Malformed => new(Case.Malformed);
    public static CredentialJSONError DuplicateKey => new(Case.DuplicateKey);
    public static CredentialJSONError LimitExceeded => new(Case.LimitExceeded);
    public static CredentialJSONError TypeMismatch => new(Case.TypeMismatch);
    public static CredentialJSONError MissingValue => new(Case.MissingValue);
    public static CredentialJSONError RequiresByteDecoder => new(Case.RequiresByteDecoder);

    /// <summary>
    /// The Swift enum is not a <c>LocalizedError</c>, so its <c>localizedDescription</c> is Foundation's generic
    /// text with the case number: never any input.
    /// </summary>
    public override string Message =>
        string.Create(CultureInfo.InvariantCulture, $"The operation couldn’t be completed. (VaultCore.CredentialJSONError error {(int)Kind}.)");

    public bool Equals(CredentialJSONError? other) => other is not null && other.Kind == Kind;
    public override bool Equals(object? obj) => Equals(obj as CredentialJSONError);
    public override int GetHashCode() => Kind.GetHashCode();
    public static bool operator ==(CredentialJSONError? left, CredentialJSONError? right) => left is null ? right is null : left.Equals(right);
    public static bool operator !=(CredentialJSONError? left, CredentialJSONError? right) => !(left == right);
}

/// <summary>
/// Swift's <c>Decodable</c> with a hand-written <c>init(from decoder: Decoder)</c>, for <see cref="CredentialJSONDecoder"/>.
/// Types without one need nothing: records decode as Swift's synthesized initializer does.
/// </summary>
public interface ICredentialDecodable<TSelf> where TSelf : ICredentialDecodable<TSelf>
{
    static abstract TSelf FromDecoder(CredentialDecoder decoder);
}

/// <summary>
/// Strict Decodable without first turning every JSON string into a .NET string.
/// Use CredentialBytes for secret fields; string is only for public metadata.
/// </summary>
public sealed class CredentialJSONDecoder
{
    public int MaximumBytes { get; }
    public int MaximumDepth { get; }

    public CredentialJSONDecoder(int maximumBytes = 8 * 1024 * 1024, int maximumDepth = 64)
    {
        MaximumBytes = maximumBytes; MaximumDepth = maximumDepth;
    }

    /// <summary>Swift's <c>decode(T.self, from: data)</c>. A value type may be <c>Nullable</c>; for an optional reference type use <see cref="DecodeOptional{T}"/>.</summary>
    public T Decode<T>(ReadOnlySpan<byte> from) => (T)Decode(from, TypeShape.Required(typeof(T)))!;

    /// <summary>Swift's <c>decode(T?.self, from: data)</c> for a reference type: JSON <c>null</c> gives null.</summary>
    public T? DecodeOptional<T>(ReadOnlySpan<byte> from) where T : class => (T?)Decode(from, TypeShape.Optional(typeof(T)));

    private object? Decode(ReadOnlySpan<byte> data, TypeShape shape)
    {
        if (MaximumBytes <= 0 || MaximumDepth <= 0 || data.Length > MaximumBytes) throw CredentialJSONError.LimitExceeded;
        var parser = new ByteJSONParser(data, MaximumDepth);
        try
        {
            var value = parser.Parse();
            try
            {
                var context = new DecodingContext();
                try { return new CredentialDecoder(value, [], context).Unbox(shape); }
                catch
                {
                    // Swift releases, and so erases, everything a failed decode had built.
                    context.EraseAdopted();
                    throw;
                }
            }
            finally { value.Erase(); }
        }
        finally { parser.Erase(); }
    }
}

// MARK: - Parsed values

internal abstract class ByteJSONValue
{
    internal virtual void Erase() { }

    internal sealed class Null : ByteJSONValue
    {
        internal static readonly Null Instance = new();
    }

    internal sealed class Boolean(bool value) : ByteJSONValue
    {
        internal bool Value => value;
    }

    internal sealed class Number(byte[] text) : ByteJSONValue
    {
        internal byte[] Text => text;
        // Swift leaves number bytes to ARC; erasing them as well changes nothing that can be observed.
        internal override void Erase() => CryptographicOperations.ZeroMemory(text);
    }

    internal sealed class String(CredentialBytes bytes) : ByteJSONValue
    {
        internal CredentialBytes Bytes => bytes;
        internal override void Erase() => bytes.Zeroize();
    }

    internal sealed class Array(List<ByteJSONValue> values) : ByteJSONValue
    {
        internal List<ByteJSONValue> Values => values;
        internal override void Erase() => values.ForEach(value => value.Erase());
    }

    internal sealed class Object(Dictionary<string, ByteJSONValue> values) : ByteJSONValue
    {
        internal Dictionary<string, ByteJSONValue> Values => values;
        internal override void Erase() { foreach (var value in values.Values) value.Erase(); }
    }
}

/// <summary>Swift <c>String</c> equality for keys: canonical equivalence, which is equality of the NFC forms.</summary>
internal sealed class CanonicalKeyComparer : IEqualityComparer<string>
{
    internal static readonly CanonicalKeyComparer Instance = new();

    private static string Canonical(string key) => key.IsNormalized(NormalizationForm.FormC) ? key : key.Normalize(NormalizationForm.FormC);

    public bool Equals(string? x, string? y) =>
        x is null || y is null ? ReferenceEquals(x, y) : string.Equals(Canonical(x), Canonical(y), StringComparison.Ordinal);

    public int GetHashCode(string obj) => Canonical(obj).GetHashCode(StringComparison.Ordinal);
}

internal sealed class ByteJSONParser
{
    private byte[] data;
    private int index;
    private readonly int maximumDepth;

    internal ByteJSONParser(ReadOnlySpan<byte> data, int maximumDepth)
    {
        this.data = CredentialBytes.Allocate(data.Length);
        data.CopyTo(this.data);
        this.maximumDepth = maximumDepth;
    }

    internal void Erase()
    {
        CryptographicOperations.ZeroMemory(data);
        data = [];
    }

    internal ByteJSONValue Parse()
    {
        var result = Value(0);
        Whitespace();
        if (index != data.Length) { result.Erase(); throw CredentialJSONError.Malformed; }
        return result;
    }

    private void Whitespace()
    {
        while (index < data.Length && data[index] is 9 or 10 or 13 or 32) index++;
    }

    private bool Take(byte b)
    {
        if (index >= data.Length || data[index] != b) return false;
        index++;
        return true;
    }

    private void Literal(ReadOnlySpan<byte> bytes)
    {
        foreach (var b in bytes) if (!Take(b)) throw CredentialJSONError.Malformed;
    }

    private ByteJSONValue Value(int depth)
    {
        if (depth > maximumDepth) throw CredentialJSONError.LimitExceeded;
        // Swift would exhaust its stack on a depth limit far above the default; .NET cannot catch that, so a
        // nesting the stack cannot hold is a limit as well.
        if (!RuntimeHelpers.TryEnsureSufficientExecutionStack()) throw CredentialJSONError.LimitExceeded;
        Whitespace();
        if (index >= data.Length) throw CredentialJSONError.Malformed;
        switch (data[index])
        {
            case 110: Literal("null"u8); return ByteJSONValue.Null.Instance;
            case 116: Literal("true"u8); return new ByteJSONValue.Boolean(true);
            case 102: Literal("false"u8); return new ByteJSONValue.Boolean(false);
            case 34: return new ByteJSONValue.String(String());
            case 91:
            {
                index++; Whitespace();
                List<ByteJSONValue> values = [];
                try
                {
                    if (Take(93)) return new ByteJSONValue.Array(values);
                    while (true)
                    {
                        values.Add(Value(depth + 1)); Whitespace();
                        if (Take(93)) return new ByteJSONValue.Array(values);
                        if (!Take(44)) throw CredentialJSONError.Malformed;
                    }
                }
                catch (CredentialJSONError)
                {
                    values.ForEach(value => value.Erase());
                    throw;
                }
            }
            case 123:
            {
                index++; Whitespace();
                var values = new Dictionary<string, ByteJSONValue>(CanonicalKeyComparer.Instance);
                try
                {
                    if (Take(125)) return new ByteJSONValue.Object(values);
                    while (true)
                    {
                        Whitespace();
                        var keyBytes = String();
                        // JSON property names are schema metadata, never credential values.
                        var key = keyBytes.WithBytes(bytes => Encoding.UTF8.GetString(bytes));
                        keyBytes.Zeroize();
                        if (values.ContainsKey(key)) throw CredentialJSONError.DuplicateKey;
                        Whitespace(); if (!Take(58)) throw CredentialJSONError.Malformed;
                        values[key] = Value(depth + 1); Whitespace();
                        if (Take(125)) return new ByteJSONValue.Object(values);
                        if (!Take(44)) throw CredentialJSONError.Malformed;
                    }
                }
                catch (CredentialJSONError)
                {
                    foreach (var value in values.Values) value.Erase();
                    throw;
                }
            }
            case 45 or (>= 48 and <= 57): return new ByteJSONValue.Number(Number());
            default: throw CredentialJSONError.Malformed;
        }
    }

    private byte[] Number()
    {
        var start = index;
        _ = Take(45);
        if (!Take(48))
        {
            if (!(index < data.Length && data[index] is >= 49 and <= 57)) throw CredentialJSONError.Malformed;
            Digits();
        }
        if (Take(46))
        {
            var fraction = index; Digits(); if (index <= fraction) throw CredentialJSONError.Malformed;
        }
        if (Take(101) || Take(69))
        {
            if (!Take(43)) _ = Take(45);
            var exponent = index; Digits(); if (index <= exponent) throw CredentialJSONError.Malformed;
        }
        if (index - start > 1024) throw CredentialJSONError.LimitExceeded;
        return data[start..index];
    }

    private void Digits()
    {
        while (index < data.Length && data[index] is >= 48 and <= 57) index++;
    }

    private uint Hex4()
    {
        uint result = 0;
        for (var i = 0; i < 4; i++)
        {
            if (index >= data.Length) throw CredentialJSONError.Malformed;
            var b = data[index]; index++;
            uint digit = b switch
            {
                >= 48 and <= 57 => (uint)(b - 48),
                >= 65 and <= 70 => (uint)(b - 55),
                >= 97 and <= 102 => (uint)(b - 87),
                _ => throw CredentialJSONError.Malformed,
            };
            result = result << 4 | digit;
        }
        return result;
    }

    private CredentialBytes String()
    {
        if (!Take(34)) throw CredentialJSONError.Malformed;
        var start = index;
        var end = index;
        // Allocate once; decoded UTF-8 cannot exceed this raw JSON string length.
        while (end < data.Length)
        {
            if (data[end] == 34) break;
            if (data[end] == 92) end++;
            end++;
        }
        if (end >= data.Length) throw CredentialJSONError.Malformed;
        var decoded = CredentialBytes.Allocate(end - start);
        try
        {
            var count = 0;
            void Append(byte b) { decoded[count] = b; count++; }
            void Scalar(uint value)
            {
                if (value <= 0x7f) Append((byte)value);
                else if (value <= 0x7ff) { Append((byte)(0xc0 | value >> 6)); Append((byte)(0x80 | value & 63)); }
                else if (value <= 0xffff) { Append((byte)(0xe0 | value >> 12)); Append((byte)(0x80 | value >> 6 & 63)); Append((byte)(0x80 | value & 63)); }
                else { Append((byte)(0xf0 | value >> 18)); Append((byte)(0x80 | value >> 12 & 63)); Append((byte)(0x80 | value >> 6 & 63)); Append((byte)(0x80 | value & 63)); }
            }
            while (index < end)
            {
                var b = data[index]; index++;
                if (b < 32) throw CredentialJSONError.Malformed;
                if (b != 92) { Append(b); continue; }
                if (index >= end) throw CredentialJSONError.Malformed;
                var escape = data[index]; index++;
                switch (escape)
                {
                    case 34 or 47 or 92: Append(escape); break;
                    case 98: Append(8); break;
                    case 102: Append(12); break;
                    case 110: Append(10); break;
                    case 114: Append(13); break;
                    case 116: Append(9); break;
                    case 117:
                        var value = Hex4();
                        if (value is >= 0xd800 and <= 0xdbff)
                        {
                            if (!(Take(92) && Take(117))) throw CredentialJSONError.Malformed;
                            var low = Hex4();
                            if (low is not (>= 0xdc00 and <= 0xdfff)) throw CredentialJSONError.Malformed;
                            value = 0x10000 + ((value - 0xd800) << 10) + low - 0xdc00;
                        }
                        else if (value is >= 0xdc00 and <= 0xdfff) throw CredentialJSONError.Malformed;
                        Scalar(value);
                        break;
                    default: throw CredentialJSONError.Malformed;
                }
                if (index > end) throw CredentialJSONError.Malformed;
            }
            if (!ValidUTF8(decoded.AsSpan(0, count))) throw CredentialJSONError.Malformed;
            index = end + 1;
            return new CredentialBytes(decoded.AsSpan(0, count));
        }
        finally { CryptographicOperations.ZeroMemory(decoded); }
    }

    private static bool ValidUTF8(ReadOnlySpan<byte> bytes)
    {
        var index = 0;
        while (index < bytes.Length)
        {
            var first = bytes[index]; index++;
            if (first < 128) continue;
            int length;
            uint minimum, scalar;
            switch (first)
            {
                case >= 0xc2 and <= 0xdf: length = 1; minimum = 0x80; scalar = (uint)(first & 31); break;
                case >= 0xe0 and <= 0xef: length = 2; minimum = 0x800; scalar = (uint)(first & 15); break;
                case >= 0xf0 and <= 0xf4: length = 3; minimum = 0x10000; scalar = (uint)(first & 7); break;
                default: return false;
            }
            for (var i = 0; i < length; i++)
            {
                if (!(index < bytes.Length && bytes[index] is >= 0x80 and <= 0xbf)) return false;
                scalar = scalar << 6 | (uint)(bytes[index] & 63); index++;
            }
            if (scalar < minimum || scalar > 0x10ffff || scalar is >= 0xd800 and <= 0xdfff) return false;
        }
        return true;
    }
}

// MARK: - Decoder

/// <summary>State shared by every decoder of one <see cref="CredentialJSONDecoder"/> call.</summary>
internal sealed class DecodingContext
{
    private readonly List<CredentialBytes> adopted = [];

    internal void Adopt(CredentialBytes bytes) => adopted.Add(bytes);

    internal void EraseAdopted() => adopted.ForEach(bytes => bytes.Zeroize());
}

/// <summary>
/// What C# knows about a type to decode: Swift's metatype carries optionality (<c>String?</c>), a C# type
/// argument does not, so the decoder carries it alongside, read from nullable annotations where they exist.
/// </summary>
internal sealed class TypeShape
{
    internal Type Type { get; }
    /// <summary>Swift's <c>Optional</c>: null is a value. Always true for <see cref="Nullable{T}"/>.</summary>
    internal bool IsOptional { get; }
    /// <summary>The element type of an array, else the generic type arguments.</summary>
    internal TypeShape[] Arguments { get; }

    private TypeShape(Type type, bool isOptional, TypeShape[] arguments)
    {
        Type = type; IsOptional = isOptional || Nullable.GetUnderlyingType(type) is not null; Arguments = arguments;
    }

    /// <summary>A type argument without annotations: required itself, reference types nested in it accept null.</summary>
    internal static TypeShape Required(Type type) => new(type, false, NestedOblivious(type));

    internal static TypeShape Optional(Type type) => new(type, true, NestedOblivious(type));

    private static TypeShape[] NestedOblivious(Type type) =>
        type.IsArray ? [Oblivious(type.GetElementType()!)]
        : type.IsGenericType ? [.. type.GetGenericArguments().Select(Oblivious)]
        : [];

    private static TypeShape Oblivious(Type type) => new(type, !type.IsValueType, NestedOblivious(type));

    internal static TypeShape From(NullabilityInfo info, bool isWrite)
    {
        var state = isWrite ? info.WriteState : info.ReadState;
        var arguments = info.ElementType is { } element ? [From(element, false)] : info.GenericTypeArguments.Select(argument => From(argument, false)).ToArray();
        // Unknown (no annotation) accepts null, as System.Text.Json does.
        return new(info.Type, !info.Type.IsValueType && state != NullabilityState.NotNull, arguments);
    }

    /// <summary>The non-optional value of an optional: <c>Wrapped</c>.</summary>
    internal TypeShape Wrapped()
    {
        if (Nullable.GetUnderlyingType(Type) is not null) return Arguments.Length == 1 ? Arguments[0] : Required(Nullable.GetUnderlyingType(Type)!);
        return new TypeShape(Type, false, Arguments);
    }
}

/// <summary>
/// Swift's <c>Decoder</c> as <see cref="CredentialJSONDecoder"/> hands it to <see cref="ICredentialDecodable{TSelf}.FromDecoder"/>:
/// one parsed value and the containers to read it.
/// </summary>
public sealed class CredentialDecoder
{
    internal ByteJSONValue Value { get; }
    public IReadOnlyList<string> CodingPath { get; }
    private readonly DecodingContext context;

    internal CredentialDecoder(ByteJSONValue value, IReadOnlyList<string> codingPath, DecodingContext context)
    {
        Value = value; CodingPath = codingPath; this.context = context;
    }

    /// <summary>Swift's <c>credentialData()</c>: a pinned copy of a string value. The caller erases it.</summary>
    internal byte[] CredentialData()
    {
        if (Value is not ByteJSONValue.String text) throw CredentialJSONError.TypeMismatch;
        return text.Bytes.WithBytes(bytes =>
        {
            var copy = CredentialBytes.Allocate(bytes.Length);
            bytes.CopyTo(copy);
            return copy;
        });
    }

    /// <summary>Records a CredentialBytes made from this decode, so a failure later in the same decode erases it.</summary>
    internal void Adopt(CredentialBytes bytes) => context.Adopt(bytes);

    internal CredentialDecoder Child(ByteJSONValue value, string key) => new(value, [.. CodingPath, key], context);

    /// <summary>Swift's <c>container(keyedBy:)</c>.</summary>
    public CredentialKeyedContainer Container()
    {
        if (Value is not ByteJSONValue.Object values) throw CredentialJSONError.TypeMismatch;
        return new CredentialKeyedContainer(this, values.Values);
    }

    /// <summary>Swift's <c>unkeyedContainer()</c>.</summary>
    public CredentialUnkeyedContainer UnkeyedContainer()
    {
        if (Value is not ByteJSONValue.Array values) throw CredentialJSONError.TypeMismatch;
        return new CredentialUnkeyedContainer(this, values.Values);
    }

    /// <summary>Swift's <c>singleValueContainer()</c>.</summary>
    public CredentialSingleValueContainer SingleValueContainer() => new(this);

    /// <summary>Swift's <c>unbox</c>: strings, booleans and numbers directly, everything else through its Decodable conformance.</summary>
    internal object? Unbox(TypeShape shape)
    {
        // Optional<Wrapped> is none of the types below, so Swift decodes it through Optional.init(from:).
        if (shape.IsOptional) return OptionalValue(shape);
        var type = shape.Type;
        if (type == typeof(string))
        {
            if (Value is not ByteJSONValue.String text) throw CredentialJSONError.TypeMismatch;
            return text.Bytes.WithBytes(bytes => Encoding.UTF8.GetString(bytes));
        }
        if (type == typeof(bool))
        {
            if (Value is not ByteJSONValue.Boolean flag) throw CredentialJSONError.TypeMismatch;
            return flag.Value;
        }
        if (JsonNumbers.IsNumber(type))
        {
            if (Value is not ByteJSONValue.Number number) throw CredentialJSONError.TypeMismatch;
            // This input is already restricted to JSON number grammar: no secret string reaches the
            // conversion, and integer range/exponent semantics follow Foundation's JSONDecoder.
            return JsonNumbers.Convert(number.Text, type) ?? throw CredentialJSONError.TypeMismatch;
        }
        return Conformances.Decode(this, shape);
    }

    /// <summary><c>Optional.init(from:)</c>: <c>singleValueContainer().decodeNil() ? nil : decode(Wrapped.self)</c>.</summary>
    private object? OptionalValue(TypeShape shape) => Value is ByteJSONValue.Null ? null : Unbox(shape.Wrapped());
}

/// <summary>Swift's <c>KeyedDecodingContainer</c> over a JSON object.</summary>
public sealed class CredentialKeyedContainer
{
    private readonly CredentialDecoder decoder;
    private readonly Dictionary<string, ByteJSONValue> values;

    internal CredentialKeyedContainer(CredentialDecoder decoder, Dictionary<string, ByteJSONValue> values)
    {
        this.decoder = decoder; this.values = values;
    }

    public IReadOnlyList<string> CodingPath => decoder.CodingPath;
    public IReadOnlyList<string> AllKeys => [.. values.Keys];
    public bool Contains(string key) => values.ContainsKey(key);

    private CredentialDecoder Child(string key) =>
        values.TryGetValue(key, out var value) ? decoder.Child(value, key) : throw CredentialJSONError.MissingValue;

    public bool DecodeNil(string key) => Child(key).Value is ByteJSONValue.Null;

    public T Decode<T>(string key) => (T)Child(key).Unbox(TypeShape.Required(typeof(T)))!;

    /// <summary>The default <c>decodeIfPresent</c>: nil when the key is missing or null, otherwise <c>decode</c>.</summary>
    public T? DecodeIfPresent<T>(string key) where T : class =>
        Contains(key) && !DecodeNil(key) ? Decode<T>(key) : null;

    /// <summary><see cref="DecodeIfPresent{T}"/> for a value type.</summary>
    public T? DecodeValueIfPresent<T>(string key) where T : struct =>
        Contains(key) && !DecodeNil(key) ? Decode<T>(key) : null;

    internal object? DecodeCore(string key, TypeShape shape) => Child(key).Unbox(shape);

    internal object? DecodeIfPresentCore(string key, TypeShape wrapped) =>
        Contains(key) && !DecodeNil(key) ? DecodeCore(key, wrapped) : null;

    public CredentialKeyedContainer NestedContainer(string key) => Child(key).Container();
    public CredentialUnkeyedContainer NestedUnkeyedContainer(string key) => Child(key).UnkeyedContainer();
    public CredentialDecoder SuperDecoder() => decoder.Child(values.GetValueOrDefault("super") ?? ByteJSONValue.Null.Instance, "super");
    public CredentialDecoder SuperDecoder(string key) => Child(key);
}

/// <summary>Swift's <c>UnkeyedDecodingContainer</c> over a JSON array.</summary>
public sealed class CredentialUnkeyedContainer
{
    private readonly CredentialDecoder decoder;
    private readonly List<ByteJSONValue> values;

    internal CredentialUnkeyedContainer(CredentialDecoder decoder, List<ByteJSONValue> values)
    {
        this.decoder = decoder; this.values = values;
    }

    public IReadOnlyList<string> CodingPath => decoder.CodingPath;
    public int CurrentIndex { get; private set; }
    public int Count => values.Count;
    public bool IsAtEnd => CurrentIndex == values.Count;

    private CredentialDecoder Child()
    {
        if (IsAtEnd) throw CredentialJSONError.MissingValue;
        return decoder.Child(values[CurrentIndex], "Index " + CurrentIndex.ToString(CultureInfo.InvariantCulture));
    }

    public bool DecodeNil()
    {
        if (Child().Value is ByteJSONValue.Null) { CurrentIndex++; return true; }
        return false;
    }

    public T Decode<T>() => (T)DecodeCore(TypeShape.Required(typeof(T)))!;

    /// <summary>The default <c>decodeIfPresent</c>: nil at the end or for null (which it consumes), otherwise <c>decode</c>.</summary>
    public T? DecodeIfPresent<T>() where T : class => !IsAtEnd && !DecodeNil() ? Decode<T>() : null;

    /// <summary><see cref="DecodeIfPresent{T}"/> for a value type.</summary>
    public T? DecodeValueIfPresent<T>() where T : struct => !IsAtEnd && !DecodeNil() ? Decode<T>() : null;

    internal object? DecodeCore(TypeShape shape)
    {
        var result = Child().Unbox(shape);
        CurrentIndex++;
        return result;
    }

    public CredentialKeyedContainer NestedContainer()
    {
        var result = Child().Container(); CurrentIndex++; return result;
    }

    public CredentialUnkeyedContainer NestedUnkeyedContainer()
    {
        var result = Child().UnkeyedContainer(); CurrentIndex++; return result;
    }

    public CredentialDecoder SuperDecoder()
    {
        var result = Child(); CurrentIndex++; return result;
    }
}

/// <summary>Swift's <c>SingleValueDecodingContainer</c>.</summary>
public sealed class CredentialSingleValueContainer
{
    private readonly CredentialDecoder decoder;

    internal CredentialSingleValueContainer(CredentialDecoder decoder) => this.decoder = decoder;

    public IReadOnlyList<string> CodingPath => decoder.CodingPath;
    public bool DecodeNil() => decoder.Value is ByteJSONValue.Null;
    public T Decode<T>() => (T)decoder.Unbox(TypeShape.Required(typeof(T)))!;
}

// MARK: - Numbers

/// <summary>Swift's numeric unbox: <c>JSONDecoder().decode(type, from: numberBytes)</c>, failures as typeMismatch.</summary>
internal static class JsonNumbers
{
    private static readonly Dictionary<Type, (BigInteger Min, BigInteger Max)> Integers = new()
    {
        [typeof(sbyte)] = (sbyte.MinValue, sbyte.MaxValue),
        [typeof(short)] = (short.MinValue, short.MaxValue),
        [typeof(int)] = (int.MinValue, int.MaxValue),
        [typeof(long)] = (long.MinValue, long.MaxValue),
        [typeof(byte)] = (byte.MinValue, byte.MaxValue),
        [typeof(ushort)] = (ushort.MinValue, ushort.MaxValue),
        [typeof(uint)] = (uint.MinValue, uint.MaxValue),
        [typeof(ulong)] = (ulong.MinValue, ulong.MaxValue),
    };

    internal static bool IsNumber(Type type) => type == typeof(double) || type == typeof(float) || Integers.ContainsKey(type);

    /// <summary>The value as <paramref name="type"/>, or null when Foundation's JSONDecoder would refuse it.</summary>
    internal static object? Convert(ReadOnlySpan<byte> text, Type type)
    {
        if (type == typeof(double))
        {
            // Foundation parses the digits as the target type and refuses a result that is not finite.
            var value = double.Parse(Encoding.ASCII.GetString(text), NumberStyles.Float, CultureInfo.InvariantCulture);
            return double.IsFinite(value) ? value : null;
        }
        if (type == typeof(float))
        {
            var value = float.Parse(Encoding.ASCII.GetString(text), NumberStyles.Float, CultureInfo.InvariantCulture);
            return float.IsFinite(value) ? value : null;
        }
        var (min, max) = Integers[type];
        if (Integer(text) is not { } exact || exact < min || exact > max) return null;
        return type == typeof(sbyte) ? (sbyte)exact
            : type == typeof(short) ? (short)exact
            : type == typeof(int) ? (int)exact
            : type == typeof(long) ? (long)exact
            : type == typeof(byte) ? (byte)exact
            : type == typeof(ushort) ? (ushort)exact
            : type == typeof(uint) ? (uint)exact
            : (object)(ulong)exact;
    }

    /// <summary>
    /// The exact integer a JSON number denotes ("1.0", "1e2", "-0" included), or null when it has a fractional
    /// part. Foundation accepts the same spellings; it reaches the value of a fraction or exponent through
    /// Double/Decimal, which agrees with this exact value for every integer up to 2^53 in magnitude.
    /// </summary>
    internal static BigInteger? Integer(ReadOnlySpan<byte> text)
    {
        var index = 0;
        var negative = text[0] == (byte)'-';
        if (negative) index++;
        var integerStart = index;
        while (index < text.Length && char.IsAsciiDigit((char)text[index])) index++;
        var integerDigits = text[integerStart..index];
        var fractionDigits = ReadOnlySpan<byte>.Empty;
        if (index < text.Length && text[index] == (byte)'.')
        {
            var start = ++index;
            while (index < text.Length && char.IsAsciiDigit((char)text[index])) index++;
            fractionDigits = text[start..index];
        }
        long exponent = 0;
        if (index < text.Length && text[index] is (byte)'e' or (byte)'E')
        {
            index++;
            var exponentNegative = false;
            if (text[index] is (byte)'+' or (byte)'-') { exponentNegative = text[index] == (byte)'-'; index++; }
            for (; index < text.Length; index++) exponent = Math.Min(exponent * 10 + (text[index] - (byte)'0'), 1_000_000);
            if (exponentNegative) exponent = -exponent;
        }
        var mantissa = BigInteger.Parse(Encoding.ASCII.GetString(integerDigits) + Encoding.ASCII.GetString(fractionDigits), NumberStyles.None, CultureInfo.InvariantCulture);
        if (mantissa.IsZero) return BigInteger.Zero;
        var scale = exponent - fractionDigits.Length;
        BigInteger value;
        if (scale >= 0)
        {
            // A non-zero mantissa times 10^50 exceeds every supported integer type.
            if (scale > 50) return null;
            value = mantissa * BigInteger.Pow(10, (int)scale);
        }
        else
        {
            // The mantissa has at most 1024 digits, so it cannot be a multiple of a larger power of ten.
            if (-scale > 1100) return null;
            var quotient = BigInteger.DivRem(mantissa, BigInteger.Pow(10, (int)-scale), out var remainder);
            if (!remainder.IsZero) return null;
            value = quotient;
        }
        return negative ? -value : value;
    }
}

// MARK: - Decodable conformances

/// <summary>How each kind of C# type decodes: the Swift <c>Decodable</c> conformance it stands for.</summary>
internal static class Conformances
{
    private static readonly ConcurrentDictionary<Type, Func<CredentialDecoder, object?>> Custom = new();
    private static readonly ConcurrentDictionary<Type, ObjectContract> Objects = new();
    private static readonly ConcurrentDictionary<(Type, Type), Func<List<object?>, object>> Lists = new();
    private static readonly ConcurrentDictionary<(Type, Type), Func<List<KeyValuePair<string, object?>>, object>> Maps = new();

    internal static object? Decode(CredentialDecoder decoder, TypeShape shape)
    {
        var type = shape.Type;
        if (type.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(ICredentialDecodable<>) && i.GetGenericArguments()[0] == type))
            return Custom.GetOrAdd(type, CreateCustom)(decoder);
        if (type == typeof(Guid))
        {
            // UUID.init(from:): a string, then UUID(uuidString:).
            var text = (string)decoder.Unbox(TypeShape.Required(typeof(string)))!;
            return SwiftUuid.Parse(text) ?? throw new JsonException("Attempted to decode UUID from invalid UUID string.");
        }
        if (type == typeof(DateTimeOffset)) return DecodeDate(decoder);
        if (type == typeof(ValueBytes))
        {
            // Data.init(from:) outside JSONDecoder: an array of UInt8.
            var container = decoder.UnkeyedContainer();
            var bytes = new byte[container.Count];
            for (var i = 0; !container.IsAtEnd; i++) bytes[i] = container.Decode<byte>();
            return new ValueBytes(bytes);
        }
        if (type.IsEnum) return DecodeEnum(decoder, type);
        if (type.IsArray || (type.IsGenericType && SequenceKind(type.GetGenericTypeDefinition()) is not null))
            return DecodeSequence(decoder, shape);
        if (type.IsGenericType && IsMap(type.GetGenericTypeDefinition())) return DecodeMap(decoder, shape);
        if (type.IsPrimitive || type == typeof(decimal) || type == typeof(object) || type.IsAbstract || type.IsInterface || typeof(Delegate).IsAssignableFrom(type))
            throw new NotSupportedException($"CredentialJSONDecoder cannot decode {type.FullName}.");
        return Objects.GetOrAdd(type, ObjectContract.Create).Decode(decoder);
    }

    private static Func<CredentialDecoder, object?> CreateCustom(Type type) =>
        typeof(Conformances).GetMethod(nameof(DecodeCustom), BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(type).CreateDelegate<Func<CredentialDecoder, object?>>();

    private static object? DecodeCustom<T>(CredentialDecoder decoder) where T : ICredentialDecodable<T> => T.FromDecoder(decoder);

    /// <summary><c>Date.init(from:)</c>: a Double, seconds since 2001-01-01.</summary>
    private static DateTimeOffset DecodeDate(CredentialDecoder decoder)
    {
        var seconds = (double)decoder.Unbox(TypeShape.Required(typeof(double)))!;
        // Read the digits as a decimal where they fit, as VaultJson does, so a date lands on the nearest tick.
        var text = ((ByteJSONValue.Number)decoder.Value).Text;
        var exact = decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : (decimal?)null;
        try
        {
            var ticks = exact is { } precise ? precise * TimeSpan.TicksPerSecond : (decimal)seconds * TimeSpan.TicksPerSecond;
            return SwiftDate.ReferenceDate.AddTicks((long)Math.Round(ticks, MidpointRounding.AwayFromZero));
        }
        catch (Exception error) when (error is OverflowException or ArgumentOutOfRangeException)
        {
            throw new JsonException("The date is out of range.", error);
        }
    }

    /// <summary>A raw-value enum's <c>init(from:)</c>: decode the raw value, then <c>init?(rawValue:)</c>.</summary>
    private static object DecodeEnum(CredentialDecoder decoder, Type type)
    {
        if (type.IsDefined(typeof(IntRawValueAttribute), false))
        {
            // Swift's `enum X: Int`: the raw value is an Int, 64 bits.
            var raw = (long)decoder.Unbox(TypeShape.Required(typeof(long)))!;
            foreach (var value in Enum.GetValues(type))
                if (System.Convert.ToInt64(value, CultureInfo.InvariantCulture) == raw) return value;
        }
        else
        {
            var raw = (string)decoder.Unbox(TypeShape.Required(typeof(string)))!;
            var parsed = typeof(SwiftEnum).GetMethod(nameof(SwiftEnum.FromRawValue))!.MakeGenericMethod(type)
                .Invoke(null, BindingFlags.DoNotWrapExceptions, null, [raw], null);
            if (parsed is not null) return parsed;
        }
        throw new JsonException($"Cannot initialize {type.Name} from invalid raw value.");
    }

    private static Type? SequenceKind(Type definition) =>
        definition == typeof(ValueList<>) || definition == typeof(List<>) || definition == typeof(IReadOnlyList<>)
        || definition == typeof(IList<>) || definition == typeof(ICollection<>) || definition == typeof(IReadOnlyCollection<>)
        || definition == typeof(IEnumerable<>) || definition == typeof(ValueSet<>) || definition == typeof(HashSet<>)
        || definition == typeof(ISet<>) || definition == typeof(IReadOnlySet<>)
            ? definition : null;

    private static bool IsMap(Type definition) =>
        definition == typeof(ValueDictionary<,>) || definition == typeof(Dictionary<,>)
        || definition == typeof(IReadOnlyDictionary<,>) || definition == typeof(IDictionary<,>);

    /// <summary><c>Array.init(from:)</c> and <c>Set.init(from:)</c>: decode every element of an unkeyed container.</summary>
    private static object DecodeSequence(CredentialDecoder decoder, TypeShape shape)
    {
        var element = shape.Arguments[0];
        var container = decoder.UnkeyedContainer();
        List<object?> items = new(container.Count);
        while (!container.IsAtEnd) items.Add(container.DecodeCore(element));
        var definition = shape.Type.IsArray ? typeof(Array) : shape.Type.GetGenericTypeDefinition();
        return Lists.GetOrAdd((definition, element.Type), CreateList)(items);
    }

    private static Func<List<object?>, object> CreateList((Type Definition, Type Element) key)
    {
        var name = key.Definition == typeof(ValueList<>) ? nameof(MakeValueList)
            : key.Definition == typeof(ValueSet<>) ? nameof(MakeValueSet)
            : key.Definition == typeof(HashSet<>) || key.Definition == typeof(ISet<>) || key.Definition == typeof(IReadOnlySet<>) ? nameof(MakeHashSet)
            : key.Definition == typeof(Array) ? nameof(MakeArray)
            : nameof(MakeList);
        return typeof(Conformances).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(key.Element).CreateDelegate<Func<List<object?>, object>>();
    }

    private static object MakeArray<T>(List<object?> items) => items.Select(item => (T)item!).ToArray();
    private static object MakeList<T>(List<object?> items) => items.Select(item => (T)item!).ToList();
    private static object MakeValueList<T>(List<object?> items) => items.Select(item => (T)item!).ToValueList();
    private static object MakeValueSet<T>(List<object?> items) where T : notnull => items.Select(item => (T)item!).ToValueSet();
    private static object MakeHashSet<T>(List<object?> items) => items.Select(item => (T)item!).ToHashSet();

    /// <summary>
    /// <c>Dictionary&lt;String, Value&gt;.init(from:)</c>: every key of a keyed container, decoded as Value. Swift encodes a
    /// dictionary with any other key type as an array, which no Vault credential response uses.
    /// </summary>
    private static object DecodeMap(CredentialDecoder decoder, TypeShape shape)
    {
        if (shape.Type.GetGenericArguments()[0] != typeof(string))
            throw new NotSupportedException("CredentialJSONDecoder decodes only String-keyed dictionaries.");
        var valueShape = shape.Arguments[1];
        var container = decoder.Container();
        List<KeyValuePair<string, object?>> items = [];
        foreach (var key in container.AllKeys) items.Add(new(key, container.DecodeCore(key, valueShape)));
        return Maps.GetOrAdd((shape.Type.GetGenericTypeDefinition(), valueShape.Type), CreateMap)(items);
    }

    private static Func<List<KeyValuePair<string, object?>>, object> CreateMap((Type Definition, Type Value) key) =>
        typeof(Conformances).GetMethod(key.Definition == typeof(ValueDictionary<,>) ? nameof(MakeValueDictionary) : nameof(MakeDictionary),
                BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(key.Value).CreateDelegate<Func<List<KeyValuePair<string, object?>>, object>>();

    private static Dictionary<string, TValue> Typed<TValue>(List<KeyValuePair<string, object?>> items)
    {
        var result = new Dictionary<string, TValue>(StringComparer.Ordinal);
        foreach (var item in items) result[item.Key] = (TValue)item.Value!;
        return result;
    }

    private static object MakeDictionary<TValue>(List<KeyValuePair<string, object?>> items) => Typed<TValue>(items);
    private static object MakeValueDictionary<TValue>(List<KeyValuePair<string, object?>> items) => Typed<TValue>(items).ToValueDictionary();
}

/// <summary>Swift's synthesized <c>init(from:)</c> for a record or class with <c>[JsonPropertyName]</c> properties.</summary>
internal sealed class ObjectContract
{
    private sealed record Member(string Key, PropertyInfo Property, TypeShape Shape, bool IfPresent, bool KeepDefault);

    private readonly Type type;
    private readonly Member[] members;

    private ObjectContract(Type type, Member[] members) { this.type = type; this.members = members; }

    internal static ObjectContract Create(Type type)
    {
        if (type.GetConstructor(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, Type.EmptyTypes) is null && !type.IsValueType)
            throw new VaultJsonContractException($"{type.FullName} needs a parameterless constructor to be decoded (use init properties, not a positional record).");
        var nullability = new NullabilityInfoContext();
        List<Member> members = [];
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.GetIndexParameters().Length > 0 || property.IsDefined(typeof(JsonIgnoreAttribute), inherit: true)) continue;
            if (property.GetCustomAttribute<JsonPropertyNameAttribute>(inherit: true) is not { } name)
            {
                throw new VaultJsonContractException(
                    $"{type.FullName}.{property.Name} must carry [JsonPropertyName(\"swiftKey\")], or [JsonIgnore] if Swift does not decode it.");
            }
            if (property.SetMethod is null) continue; // A `let` with a value: Swift does not decode it either.
            var shape = TypeShape.From(nullability.Create(property), isWrite: true);
            var keepDefault = property.IsDefined(typeof(SwiftDefaultAttribute), inherit: true);
            members.Add(new Member(name.Name, property, shape, shape.IsOptional || keepDefault, keepDefault && !shape.IsOptional));
        }
        return new ObjectContract(type, [.. members]);
    }

    internal object Decode(CredentialDecoder decoder)
    {
        var container = decoder.Container();
        var instance = Activator.CreateInstance(type, nonPublic: true)!;
        foreach (var member in members)
        {
            object? value;
            if (member.IfPresent)
            {
                value = container.DecodeIfPresentCore(member.Key, member.Shape.IsOptional ? member.Shape.Wrapped() : member.Shape);
                // decodeIfPresent(...) ?? default: the initializer's value stays.
                if (value is null && member.KeepDefault) continue;
            }
            else
            {
                value = container.DecodeCore(member.Key, member.Shape);
            }
            member.Property.SetValue(instance, value);
        }
        return instance;
    }
}
