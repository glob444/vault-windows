namespace Vault.Core.Tests;

/// <summary>Byte vectors for ProtobufWriter and ProtobufReader, worked out by hand from Protobuf.swift.</summary>
public sealed class ModelProtobufTests
{
    private static byte[] Bytes(params int[] values) => values.Select(value => (byte)value).ToArray();

    private static byte[] Varint(long field, ulong value)
    {
        var writer = new ProtobufWriter();
        writer.Varint(field, value);
        return writer.Data;
    }

    private static void AssertThrows(ProtobufError expected, byte[] data)
    {
        var error = Assert.Throws<ProtobufError>(() => new ProtobufReader(data));
        Assert.Equal(expected, error);
    }

    [Fact]
    public void VarintsAreWrittenAndReadBackAtEveryBoundary()
    {
        (ulong Value, byte[] Encoded)[] vectors =
        [
            (0, Bytes(0x08, 0x00)),
            (1, Bytes(0x08, 0x01)),
            (127, Bytes(0x08, 0x7F)),
            (128, Bytes(0x08, 0x80, 0x01)),
            (150, Bytes(0x08, 0x96, 0x01)),
            (16_383, Bytes(0x08, 0xFF, 0x7F)),
            (16_384, Bytes(0x08, 0x80, 0x80, 0x01)),
            (uint.MaxValue, Bytes(0x08, 0xFF, 0xFF, 0xFF, 0xFF, 0x0F)),
            (1UL << 32, Bytes(0x08, 0x80, 0x80, 0x80, 0x80, 0x10)),
            (1UL << 63, Bytes(0x08, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x01)),
            (ulong.MaxValue, Bytes(0x08, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x01)),
        ];
        foreach (var (value, encoded) in vectors)
        {
            Assert.Equal(encoded, Varint(1, value));
            var reader = new ProtobufReader(encoded);
            Assert.Equal(value, reader.UInt64(1));
            Assert.Equal(new ProtobufValue[] { new ProtobufValue.Varint(value) }, reader.Fields[1]);
        }
    }

    [Fact]
    public void VarintsKeepTheLow64BitsOfATenthByte()
    {
        // Swift's `<<` drops the bits shifted past 64, so a tenth byte above 1 does not fail.
        Assert.Equal(ulong.MaxValue, new ProtobufReader(Bytes(0x08, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x7F)).UInt64(1));
        Assert.Equal(1UL << 63, new ProtobufReader(Bytes(0x08, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x03)).UInt64(1));
        // Redundant continuation bytes are accepted.
        Assert.Equal(0UL, new ProtobufReader(Bytes(0x08, 0x80, 0x80, 0x00)).UInt64(1));
        // An eleventh byte would start at bit 70: truncated input.
        AssertThrows(ProtobufError.Truncated, Bytes(0x08, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x01));
    }

    [Fact]
    public void TruncatedInputIsReported()
    {
        AssertThrows(ProtobufError.Truncated, Bytes(0x80));                       // key without its last byte
        AssertThrows(ProtobufError.Truncated, Bytes(0x08));                       // key without a value
        AssertThrows(ProtobufError.Truncated, Bytes(0x08, 0x80));                 // value without its last byte
        AssertThrows(ProtobufError.Truncated, Bytes(0x09, 1, 2, 3, 4, 5, 6, 7));  // fixed64 needs 8 bytes
        AssertThrows(ProtobufError.Truncated, Bytes(0x0D, 1, 2, 3));              // fixed32 needs 4 bytes
        AssertThrows(ProtobufError.Truncated, Bytes(0x0A, 0x05, 0x01));           // length 5, one byte left
        AssertThrows(ProtobufError.Truncated, Bytes(0x0A));                       // length missing
        AssertThrows(ProtobufError.Truncated, Bytes(0x0A, 0x01, 0x41, 0x08));     // a later field cut short
        Assert.Equal("The operation couldn’t be completed. (VaultCore.ProtobufError error 1.)", ProtobufError.Truncated.Message);
    }

    [Fact]
    public void OversizedLengthsAreTruncatedInput()
    {
        // Int.max: Swift's guard fails.
        AssertThrows(ProtobufError.Truncated, Bytes(0x0A, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x7F, 0x41));
        // 2^31 and 2^32: past .NET's int, still truncated rather than wrapped.
        AssertThrows(ProtobufError.Truncated, Bytes(0x0A, 0x80, 0x80, 0x80, 0x80, 0x08, 0x41));
        AssertThrows(ProtobufError.Truncated, Bytes(0x0A, 0x80, 0x80, 0x80, 0x80, 0x10, 0x41));
        // 2^63 and 2^64 - 1: Swift's `Int(...)` traps; the port reports truncated input.
        AssertThrows(ProtobufError.Truncated, Bytes(0x0A, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x01));
        AssertThrows(ProtobufError.Truncated, Bytes(0x0A, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x01));
    }

    [Fact]
    public void UnknownWireTypesAreRejected()
    {
        foreach (var wire in new[] { 3, 4, 6, 7 })
        {
            AssertThrows(ProtobufError.BadWireType(wire), Bytes(0x08 | wire, 0x00));
            Assert.Equal(wire, Assert.Throws<ProtobufError>(() => new ProtobufReader(Bytes(0x08 | wire))).Wire);
        }
        // The largest key: field 2^61 - 1, wire type 7.
        AssertThrows(ProtobufError.BadWireType(7), Bytes(0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x01));
        Assert.NotEqual(ProtobufError.BadWireType(3), ProtobufError.BadWireType(4));
        Assert.NotEqual(ProtobufError.BadWireType(0), ProtobufError.Truncated);
        Assert.Equal("The operation couldn’t be completed. (VaultCore.ProtobufError error 0.)", ProtobufError.BadWireType(6).Message);
    }

    [Fact]
    public void LengthDelimitedFieldsRoundTrip()
    {
        var writer = new ProtobufWriter();
        writer.Bytes(1, []);
        writer.String(2, "héllo");
        writer.Bytes(3, Enumerable.Range(0, 300).Select(i => (byte)i).ToArray());
        var data = writer.Data;
        // Empty bytes, then 6 UTF-8 bytes, then a two-byte length (300 = AC 02).
        Assert.Equal(Bytes(0x0A, 0x00, 0x12, 0x06, 0x68, 0xC3, 0xA9, 0x6C, 0x6C, 0x6F, 0x1A, 0xAC, 0x02), data[..13]);
        Assert.Equal(13 + 300, data.Length);
        var reader = new ProtobufReader(data);
        Assert.Empty(reader.Data(1)!);
        Assert.Equal("", reader.String(1));
        Assert.Equal("héllo", reader.String(2));
        Assert.Equal(Enumerable.Range(0, 300).Select(i => (byte)i), reader.Data(3)!);
        Assert.Null(reader.UInt64(2));
        Assert.Null(reader.Float(2));
        Assert.Null(reader.Data(9));
        Assert.Null(reader.String(9));
        Assert.Null(reader.Bool(9));
        Assert.True(reader.Messages(9).IsEmpty);
        // Not UTF-8: no string, but the bytes are there.
        var latin = new ProtobufReader(Bytes(0x0A, 0x02, 0xC3, 0x28));
        Assert.Null(latin.String(1));
        Assert.Equal(Bytes(0xC3, 0x28), latin.Data(1)!);
    }

    [Fact]
    public void FixedWidthFieldsAndScalars()
    {
        var writer = new ProtobufWriter();
        writer.Fixed64(2, 76561198000000001);
        writer.Bool(3, true);
        writer.Bool(4, false);
        Assert.Equal(Bytes(0x11, 0x01, 0x4C, 0x5E, 0x02, 0x01, 0x00, 0x10, 0x01, 0x18, 0x01, 0x20, 0x00), writer.Data);
        var reader = new ProtobufReader(writer.Data);
        Assert.Equal(76561198000000001UL, reader.UInt64(2));
        Assert.Equal(new ProtobufValue[] { new ProtobufValue.Fixed64(76561198000000001) }, reader.Fields[2]);
        Assert.True(reader.Bool(3));
        Assert.False(reader.Bool(4));
        Assert.True(new ProtobufReader(Bytes(0x08, 0x02)).Bool(1));
        Assert.Equal(5.0f, new ProtobufReader(Bytes(0x1D, 0x00, 0x00, 0xA0, 0x40)).Float(3));
        Assert.Null(new ProtobufReader(Bytes(0x1D, 0x00, 0x00, 0xA0, 0x40)).UInt64(3));
        Assert.Null(new ProtobufReader(Bytes(0x1D, 0x00, 0x00, 0xA0, 0x40)).Bool(3));
        Assert.Null(new ProtobufReader(Bytes(0x18, 0x05)).Float(3));
    }

    [Fact]
    public void FieldNumbersFollowSwiftsShift()
    {
        // The largest field number protobuf allows, and one far past it: Swift's `Int` field numbers take both.
        foreach (var field in new[] { 536_870_911L, 1L << 40, (1L << 61) - 1 })
        {
            Assert.Equal(9UL, new ProtobufReader(Varint(field, 9)).UInt64(field));
        }
        // `UInt64(field) << 3` drops the top bits of a field of 2^61 or more, as Swift does.
        Assert.Equal(Bytes(0x00, 0x09), Varint(1L << 61, 9));
        Assert.Equal(9UL, new ProtobufReader(Varint(1L << 61, 9)).UInt64(0));
        // Swift's `UInt64(field)` traps on a negative field number.
        Assert.Throws<OverflowException>(() => Varint(-1, 0));
    }

    [Fact]
    public void RepeatedFieldsKeepEveryValueAndTheLastWins()
    {
        var reader = new ProtobufReader(Bytes(0x08, 0x01, 0x10, 0x07, 0x08, 0x02, 0x0A, 0x01, 0x41));
        Assert.Equal(new ProtobufValue[] { new ProtobufValue.Varint(1), new ProtobufValue.Varint(2), new ProtobufValue.Bytes(new ValueBytes([0x41])) }, reader.Fields[1]);
        Assert.Null(reader.UInt64(1));
        Assert.Equal("A", reader.String(1));
        Assert.Equal(7UL, reader.UInt64(2));
        Assert.Equal(2, reader.Fields.Count);
        Assert.True(new ProtobufReader([]).Fields.IsEmpty);
    }

    [Fact]
    public void MessagesSkipValuesThatAreNotMessages()
    {
        var nested = new ProtobufWriter();
        nested.Varint(1, 3);
        nested.String(2, "x");
        var writer = new ProtobufWriter();
        writer.Message(5, nested);
        writer.Bytes(5, Bytes(0x0A, 0x05));   // truncated inside
        writer.Varint(5, 1);                 // not length-delimited
        writer.Bytes(5, Bytes(0x0B));        // bad wire type inside
        writer.Bytes(5, []);                 // an empty message
        writer.Message(5, nested);
        var messages = new ProtobufReader(writer.Data).Messages(5);
        Assert.Equal(3, messages.Count);
        Assert.Equal(3UL, messages[0].UInt64(1));
        Assert.Equal("x", messages[0].String(2));
        Assert.True(messages[1].Fields.IsEmpty);
        Assert.Equal("x", messages[2].String(2));
    }

    [Fact]
    public void SteamWebRoundTrip()
    {
        // SteamWebTests.testProtobufRoundTrip, kept here because it lives in a file that is not part of this package.
        var w = new ProtobufWriter();
        w.Varint(1, 300);
        w.Fixed64(2, 76561198000000001);
        w.String(3, "héllo");
        w.Bytes(4, Bytes(1, 2, 3));
        var nested = new ProtobufWriter();
        nested.Varint(1, 3);
        nested.String(2, "x");
        w.Message(5, nested);
        w.Message(5, nested);
        w.Bool(6, true);
        var r = new ProtobufReader(w.Data);
        Assert.Equal(300UL, r.UInt64(1));
        Assert.Equal(76561198000000001UL, r.UInt64(2));
        Assert.Equal("héllo", r.String(3));
        Assert.Equal(Bytes(1, 2, 3), r.Data(4)!);
        Assert.Equal(2, r.Messages(5).Count);
        Assert.Equal("x", r.Messages(5)[1].String(2));
        Assert.True(r.Bool(6));
        var k = new ProtobufWriter();
        k.Varint(1, 150);
        Assert.Equal(Bytes(0x08, 0x96, 0x01), k.Data);
        // Data is a copy each time.
        var copy = r.Data(4)!;
        copy[0] = 99;
        Assert.Equal(Bytes(1, 2, 3), r.Data(4)!);
    }
}
