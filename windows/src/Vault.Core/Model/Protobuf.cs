using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace Vault.Core;

// Port of Sources/VaultCore/Protobuf.swift.

/// <summary>
/// Just enough protobuf to talk to Steam's IAuthenticationService: varints,
/// fixed64 and length-delimited fields, no schema.
/// <para>Swift's <c>struct</c> with <c>mutating</c> methods is used only as a local builder, so it is a class here
/// whose methods append in place. Field numbers are Swift <c>Int</c> (64-bit).</para>
/// </summary>
public sealed class ProtobufWriter
{
    private readonly List<byte> data = [];

    /// <summary>The bytes written so far, as a new array.</summary>
    public byte[] Data => [.. data];

    public void Varint(long field, ulong value)
    {
        Tag(field, wire: 0);
        WriteVarint(value);
    }

    public void Bool(long field, bool value) => Varint(field, value ? 1UL : 0UL);

    public void Fixed64(long field, ulong value)
    {
        Tag(field, wire: 1);
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, value);
        data.AddRange(bytes);
    }

    public void Bytes(long field, ReadOnlySpan<byte> value)
    {
        Tag(field, wire: 2);
        WriteVarint((ulong)value.Length);
        data.AddRange(value);
    }

    public void String(long field, string value) => Bytes(field, Encoding.UTF8.GetBytes(value));

    public void Message(long field, ProtobufWriter nested) => Bytes(field, nested.Data);

    // Swift's `UInt64(field)` traps on a negative field number; `checked` throws instead of wrapping. The shift
    // drops bits shifted out, as Swift's `<<` does.
    private void Tag(long field, ulong wire) => WriteVarint((checked((ulong)field) << 3) | wire);

    private void WriteVarint(ulong value)
    {
        var v = value;
        while (v >= 0x80)
        {
            data.Add((byte)((v & 0x7F) | 0x80));
            v >>= 7;
        }
        data.Add((byte)v);
    }
}

public abstract record ProtobufValue
{
    private ProtobufValue() { }

    public sealed record Varint(ulong Value) : ProtobufValue;
    public sealed record Fixed64(ulong Value) : ProtobufValue;
    public sealed record Fixed32(uint Value) : ProtobufValue;
    public sealed record Bytes(ValueBytes Value) : ProtobufValue;
}

public sealed class ProtobufReader
{
    /// <summary>Every value of every field, in the order read. Field numbers are Swift <c>Int</c> (64-bit).</summary>
    public ValueDictionary<long, ValueList<ProtobufValue>> Fields { get; }

    public ProtobufReader(ReadOnlySpan<byte> data)
    {
        var fields = new Dictionary<long, List<ProtobufValue>>();
        var i = 0;
        while (i < data.Length)
        {
            var key = ReadVarint(data, ref i);
            var field = (long)(key >> 3);
            var wire = key & 7;
            ProtobufValue value;
            switch (wire)
            {
                case 0:
                    value = new ProtobufValue.Varint(ReadVarint(data, ref i));
                    break;
                case 1:
                    if (data.Length - i < 8) throw ProtobufError.Truncated;
                    value = new ProtobufValue.Fixed64(BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(i, 8)));
                    i += 8;
                    break;
                case 2:
                    // Swift converts the length with `Int(...)`, which traps above Int.max. No such length can fit in
                    // the remaining bytes, so it is reported as truncated input here.
                    var length = ReadVarint(data, ref i);
                    if ((ulong)(data.Length - i) < length) throw ProtobufError.Truncated;
                    var n = (int)length;
                    value = new ProtobufValue.Bytes(new ValueBytes(data.Slice(i, n)));
                    i += n;
                    break;
                case 5:
                    if (data.Length - i < 4) throw ProtobufError.Truncated;
                    value = new ProtobufValue.Fixed32(BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i, 4)));
                    i += 4;
                    break;
                default:
                    throw ProtobufError.BadWireType((int)wire);
            }
            if (!fields.TryGetValue(field, out var list)) fields[field] = list = [];
            list.Add(value);
        }
        Fields = fields.ToValueDictionary(pair => pair.Key, pair => pair.Value.ToValueList());
    }

    /// <summary>At most ten bytes: a byte that would start at bit 64 is truncated input. Bits above 64 are dropped.</summary>
    private static ulong ReadVarint(ReadOnlySpan<byte> data, ref int i)
    {
        ulong result = 0;
        var shift = 0;
        while (true)
        {
            if (i >= data.Length || shift >= 64) throw ProtobufError.Truncated;
            var b = data[i];
            i += 1;
            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return result;
            shift += 7;
        }
    }

    private ProtobufValue? LastValue(long field) => Fields.Get(field)?.Last;

    public ulong? UInt64(long field) => LastValue(field) switch
    {
        ProtobufValue.Varint v => v.Value,
        ProtobufValue.Fixed64 v => v.Value,
        _ => null,
    };

    public bool? Bool(long field) => UInt64(field) is { } v ? v != 0 : null;

    public float? Float(long field) => LastValue(field) is ProtobufValue.Fixed32 v ? BitConverter.UInt32BitsToSingle(v.Value) : null;

    /// <summary>A new array on every call.</summary>
    public byte[]? Data(long field) => LastValue(field) is ProtobufValue.Bytes v ? v.Value.ToArray() : null;

    /// <summary><c>String(data:encoding: .utf8)</c>: null unless the bytes are valid UTF-8.</summary>
    public string? String(long field) => LastValue(field) is ProtobufValue.Bytes v ? ModelText.DecodeUtf8(v.Value.AsSpan()) : null;

    /// <summary>Each length-delimited value of the field that parses as a message; the others are skipped.</summary>
    public ValueList<ProtobufReader> Messages(long field)
    {
        var result = new List<ProtobufReader>();
        foreach (var value in Fields.Get(field) ?? ValueList<ProtobufValue>.Empty)
        {
            if (value is not ProtobufValue.Bytes bytes) continue;
            try { result.Add(new ProtobufReader(bytes.Value.AsSpan())); }
            catch (ProtobufError) { }
        }
        return result.ToValueList();
    }
}

public sealed class ProtobufError : Exception, IEquatable<ProtobufError>
{
    public enum Case { Truncated, BadWireType }

    public Case Kind { get; }
    /// <summary>The payload of <c>.badWireType(wire)</c>; 0 otherwise.</summary>
    public int Wire { get; }

    private ProtobufError(Case kind, int wire = 0) { Kind = kind; Wire = wire; }

    public static ProtobufError Truncated => new(Case.Truncated);
    public static ProtobufError BadWireType(int wire) => new(Case.BadWireType, wire);

    /// <summary>
    /// Swift's <c>localizedDescription</c> of an error that is not <c>LocalizedError</c>: Foundation's generic text
    /// with the enum's case tag as the code. Swift numbers the cases with a payload first, so
    /// <c>badWireType</c> is 0 and <c>truncated</c> is 1.
    /// </summary>
    public override string Message => string.Create(CultureInfo.InvariantCulture,
        $"The operation couldn’t be completed. (VaultCore.ProtobufError error {(Kind == Case.BadWireType ? 0 : 1)}.)");

    public bool Equals(ProtobufError? other) => other is not null && other.Kind == Kind && other.Wire == Wire;
    public override bool Equals(object? obj) => Equals(obj as ProtobufError);
    public override int GetHashCode() => HashCode.Combine(Kind, Wire);
    public static bool operator ==(ProtobufError? left, ProtobufError? right) => left is null ? right is null : left.Equals(right);
    public static bool operator !=(ProtobufError? left, ProtobufError? right) => !(left == right);
}
