using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Serialization;

namespace Vault.Core.Tests;

// Port of Tests/VaultCoreTests/CredentialJSONTests.swift.

public class CredentialJSONTests
{
    public sealed record Account
    {
        [JsonPropertyName("label")] public required string Label { get; init; }
        [JsonPropertyName("token")] public required CredentialBytes Token { get; init; }
        [JsonPropertyName("enabled")] public required bool Enabled { get; init; }
        [JsonPropertyName("count")] public required int Count { get; init; }
        [JsonPropertyName("optional")] public CredentialBytes? Optional { get; init; }
    }

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    [Fact]
    public void TestOwnedCopiesEraseBeforeReleaseAndNeverDescribeBytes()
    {
        var source = Utf8("SYNTHETIC-CREDENTIAL-CANARY");
        var erasures = 0;
        var erasedToZero = true;
        CredentialBytes? bytes = new CredentialBytes(source, afterErasure: span =>
        {
            erasedToZero &= !span.ContainsAnyExcept((byte)0); erasures++;
        });
        Array.Clear(source);
        Assert.Equal(Utf8("SYNTHETIC-CREDENTIAL-CANARY"), bytes.WithBytes(span => span.ToArray()));
        Assert.DoesNotContain("CANARY", bytes.ToString());
        Assert.DoesNotContain("CANARY", NetglueRedaction.Reflecting(bytes));
        Assert.True(NetglueRedaction.MirrorIsEmpty(bytes));
        bytes.Zeroize(); bytes.Zeroize(); Assert.Equal(1, erasures);
        Assert.Equal(0, bytes.Count); bytes = null; Collect(); Assert.Equal(1, erasures);
        Assert.True(erasedToZero);
        // Swift's `deinitialized = nil` runs deinit at once; .NET erases in the finalizer, after a collection.
        var released = new StrongBox<bool>(false);
        var releasedToZero = new StrongBox<bool>(false);
        Assert.Equal(64, MakeUnreferenced(released, releasedToZero));
        Collect(); Assert.True(released.Value);
        Assert.True(releasedToZero.Value);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int MakeUnreferenced(StrongBox<bool> released, StrongBox<bool> releasedToZero)
    {
        var deinitialized = new CredentialBytes(Enumerable.Repeat((byte)4, 64).ToArray(), afterErasure: span =>
        {
            releasedToZero.Value = !span.ContainsAnyExcept((byte)0); released.Value = true;
        });
        return deinitialized.Count;
    }

    private static void Collect()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    [Fact]
    public void TestSecretEscapesStayBytesAndPublicMetadataDecodesNormally()
    {
        var input = Utf8("""{"label":"café 🚀","token":"CANARY-TOKEN\/\"\\\b\f\n\r\t\u0000🚀","enabled":true,"count":3,"optional":null,"unknown":{"secret":"IGNORED-CANARY"}}""");
        var value = new CredentialJSONDecoder().Decode<Account>(input);
        try
        {
            Assert.Equal("café 🚀", value.Label); Assert.True(value.Enabled);
            Assert.Equal(3, value.Count); Assert.Null(value.Optional);
            Assert.Equal(Utf8("CANARY-TOKEN/\"\\\b\f\n\r\t\0🚀"), value.Token.WithBytes(span => span.ToArray()));
            Assert.True(input[0] == 123, "Decoding must not mutate its caller's input");
            Assert.Equal(CredentialJSONError.RequiresByteDecoder, Assert.Throws<CredentialJSONError>(() => VaultJson.Decode<Account>(input)));
        }
        finally { value.Token.Zeroize(); }
    }

    [Fact]
    public void TestTopLevelNestedOptionalArrayAndDictionaryValues()
    {
        var decoder = new CredentialJSONDecoder();
        var token = decoder.Decode<CredentialBytes>(Utf8("\"CANARY\""));
        try { Assert.Equal(Utf8("CANARY"), token.WithBytes(span => span.ToArray())); }
        finally { token.Zeroize(); }
        var values = decoder.Decode<ValueList<CredentialBytes?>>(Utf8("""["A",null,"B",""]"""));
        try { Assert.Equal(new int?[] { 1, null, 1, 0 }, values.Select(value => value?.Count)); }
        finally { foreach (var value in values) value?.Zeroize(); }
        var dictionary = decoder.Decode<ValueDictionary<string, ValueList<int?>>>(Utf8("""{"a":[1,null,2],"b":[]}"""));
        Assert.Equal(new Dictionary<string, ValueList<int?>> { ["a"] = [1, null, 2], ["b"] = [] }.ToValueDictionary(), dictionary);
        Assert.Null(decoder.DecodeOptional<string>(Utf8("null")));
    }

    [Fact]
    public void TestMalformedJSONAndDuplicateKeysNeverEchoInput()
    {
        string[] invalid = ["", " ", "{}x", "[1,]", "{\"a\":1,}", "{\"a\":1,\"a\":2}",
            """{"a":1,"a":2}""", "[01]", "[-]", "[1.]", "[1e+]", "[+1]", "[NaN]", "[Infinity]",
            "\"CANARY\\q\"", "\"CANARY\\uD800\"", "\"CANARY\\uDC00\"", "\"CANARY\\uD800\\u1234\"",
            "\"CANARY\\u12\"", "\"CANARY\n\"", "\"unfinished"];
        foreach (var input in invalid)
        {
            var error = Assert.ThrowsAny<Exception>(() => new CredentialJSONDecoder().Decode<Ignored>(Utf8(input)));
            Assert.IsType<CredentialJSONError>(error);
            Assert.DoesNotContain("CANARY", error.ToString());
            Assert.DoesNotContain("CANARY", error.Message);
        }
        byte[][] malformed = [[34, 0xc0, 0x80, 34], [34, 0xed, 0xa0, 0x80, 34], [34, 0xf4, 0x90, 0x80, 0x80, 34], [34, 0x80, 34], [34, 0xe2, 0x82, 34]];
        foreach (var bytes in malformed)
        {
            _ = Assert.ThrowsAny<Exception>(() => new CredentialJSONDecoder().Decode<CredentialBytes>(bytes));
        }
    }

    [Fact]
    public void TestTypeMismatchOverflowAndMissingValuesAreBounded()
    {
        var decoder = new CredentialJSONDecoder();
        foreach (var input in new[] { "null", "42", "true", "[]", "{}" })
        {
            Assert.Equal(CredentialJSONError.TypeMismatch, Assert.Throws<CredentialJSONError>(() => decoder.Decode<CredentialBytes>(Utf8(input))));
        }
        foreach (var input in new[] { "128", "-129", "1.5", "1e9999", "\"CANARY\"", "true" })
        {
            _ = Assert.ThrowsAny<Exception>(() => decoder.Decode<sbyte>(Utf8(input)));
        }
        Assert.Equal(CredentialJSONError.MissingValue, Assert.Throws<CredentialJSONError>(() => decoder.Decode<Account>(Utf8("{}"))));
    }

    /// <summary>
    /// Swift compares with Foundation's own JSONDecoder. VaultJson is System.Text.Json, which refuses "1.0" and "1e2"
    /// for an integer, so Foundation's answers are written out here: these are the values JSONDecoder returns.
    /// </summary>
    [Fact]
    public void TestNumericSemanticsAgreeWithFoundationAtBoundaries()
    {
        var decoder = new CredentialJSONDecoder();
        (string Source, long Foundation)[] cases = [("0", 0), ("-0", 0), ("1", 1), ("-5", -5), ("1.0", 1), ("1e2", 100),
            ("9223372036854775807", long.MaxValue), ("-9223372036854775808", long.MinValue)];
        foreach (var (source, foundation) in cases)
        {
            Assert.Equal(foundation, decoder.Decode<long>(Utf8(source)));
        }
        Assert.Equal(ulong.MaxValue, decoder.Decode<ulong>(Utf8("18446744073709551615")));
        Assert.Equal(-0.00125, decoder.Decode<double>(Utf8("-1.25e-3")));
        Assert.Equal(1.5f, decoder.Decode<float>(Utf8("1.5")));
    }

    [Fact]
    public void TestDepthAndByteLimitsApplyEvenToIgnoredValues()
    {
        Assert.Equal(CredentialJSONError.LimitExceeded,
            Assert.Throws<CredentialJSONError>(() => new CredentialJSONDecoder(maximumBytes: 3).Decode<Ignored>(Utf8("[0,1]"))));
        Assert.Equal(CredentialJSONError.LimitExceeded,
            Assert.Throws<CredentialJSONError>(() => new CredentialJSONDecoder(maximumDepth: 2).Decode<Ignored>(Utf8("[[[0]]]"))));
        Assert.Equal(CredentialJSONError.LimitExceeded,
            Assert.Throws<CredentialJSONError>(() => new CredentialJSONDecoder().Decode<Ignored>(Utf8("1" + new string('0', 1024)))));
    }

    public sealed record Metadata
    {
        [JsonPropertyName("id")] public required Guid Id { get; init; }
        [JsonPropertyName("words")] public required ValueList<string> Words { get; init; }
        [JsonPropertyName("numbers")] public required ValueList<double> Numbers { get; init; }
        [JsonPropertyName("flag")] public required bool Flag { get; init; }
    }

    [Fact]
    public void TestStandardMetadataStructsAndUnicodeMatchFoundation()
    {
        var expected = new Metadata { Id = Guid.NewGuid(), Words = ["", "a\"b", "é", "مرحبا", "🚀", "\0", "\\/"], Numbers = [0, -2, 0.5, 1e5], Flag = false };
        var input = VaultJson.Encode(expected);
        Assert.Equal(expected, new CredentialJSONDecoder().Decode<Metadata>(input));
    }

    private sealed class Ignored : ICredentialDecodable<Ignored>
    {
        public static Ignored FromDecoder(CredentialDecoder decoder) => new();
    }
}
