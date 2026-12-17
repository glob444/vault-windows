using System.Text;
using System.Text.Json.Serialization;

namespace Vault.Core.Tests;

/// <summary>The credential types on their own: ownership and erasure, request building, header parsing, routing and the byte decoder.</summary>
public class NetglueCredentialTests
{
    private static CredentialBytes Bytes(string text) => new(Encoding.UTF8.GetBytes(text));
    private static string Text(CredentialBytes bytes) => bytes.WithBytes(span => Encoding.UTF8.GetString(span));
    private static readonly Uri Base = new("https://steamcommunity.com/mobileconf/getlist");

    // MARK: CredentialBytes

    [Fact]
    public void TestCredentialBytesOwnAnIndependentCopyAndEraseOnce()
    {
        var source = Encoding.UTF8.GetBytes("secret");
        var erasures = new List<byte[]>();
        var bytes = new CredentialBytes(source, erased => erasures.Add(erased.ToArray()));
        source[0] = (byte)'X';
        Assert.Equal("secret", Text(bytes));
        Assert.Equal(6, bytes.Count);
        Assert.Equal("<CredentialBytes: redacted>", bytes.ToString());
        Assert.Equal("<CredentialBytes: redacted>", $"{bytes}");
        bytes.Zeroize();
        Assert.Equal(new byte[6], Assert.Single(erasures)); // Erased in place before release.
        Assert.Equal(0, bytes.Count);
        Assert.Equal("", Text(bytes));
        bytes.Zeroize();
        bytes.Dispose();
        _ = Assert.Single(erasures);
        using var empty = new CredentialBytes([]);
        Assert.Equal(0, empty.Count);
    }

    [Fact]
    public void TestCredentialBytesDecodeOnlyThroughTheByteDecoder()
    {
        Assert.Equal(CredentialJSONError.RequiresByteDecoder,
            Assert.Throws<CredentialJSONError>(() => VaultJson.Decode<CredentialBytes>(Encoding.UTF8.GetBytes("\"secret\""))));
        _ = Assert.Throws<NotSupportedException>(() => VaultJson.Encode(new CredentialBytes([1])));
        using var decoded = new CredentialJSONDecoder().Decode<CredentialBytes>(Encoding.UTF8.GetBytes("\"se\\u0063ret\\n\""));
        Assert.Equal("secret\n", Text(decoded));
        Assert.Null(new CredentialJSONDecoder().DecodeOptional<CredentialBytes>("null"u8));
        Assert.Equal(CredentialJSONError.TypeMismatch, Assert.Throws<CredentialJSONError>(() => new CredentialJSONDecoder().Decode<CredentialBytes>("null"u8)));
        Assert.Equal(CredentialJSONError.TypeMismatch, Assert.Throws<CredentialJSONError>(() => new CredentialJSONDecoder().Decode<CredentialBytes>("1"u8)));
    }

    // MARK: CredentialHTTPRequest

    [Fact]
    public void TestARequestJoinsItsPartsExactly()
    {
        using var request = new CredentialHTTPRequest(Base, query: Bytes("a=1&b=%2B"), method: "PATCH",
            headers: [new("Cookie", Bytes("s=1")), new("X-Empty", Bytes(""))], body: Bytes("{}"), timeout: 0.05);
        Assert.Equal("https://steamcommunity.com/mobileconf/getlist?a=1&b=%2B", Text(request.UrlBytes));
        Assert.Equal("Cookie: s=1\nX-Empty: \n", Text(request.HeaderBytes));
        Assert.Equal("{}", Text(request.BodyBytes));
        Assert.True(request.HasBody);
        Assert.Equal("PATCH", request.Method);
        Assert.Equal(100, request.TimeoutMilliseconds);
        using var plain = new CredentialHTTPRequest(Base, timeout: 1000);
        Assert.Equal(Base.OriginalString, Text(plain.UrlBytes));
        Assert.Equal("", Text(plain.HeaderBytes));
        Assert.False(plain.HasBody);
        Assert.Equal("GET", plain.Method);
        Assert.Equal(30_000, plain.TimeoutMilliseconds);
        Assert.Equal(30_000, new CredentialHTTPRequest(Base).TimeoutMilliseconds);
        Assert.Equal(1_500, new CredentialHTTPRequest(Base, timeout: 1.5).TimeoutMilliseconds);
        // An empty query still adds "?" (Swift appends it whenever a query is given).
        Assert.Equal(Base.OriginalString + "?", Text(new CredentialHTTPRequest(Base, query: Bytes("")).UrlBytes));
        Assert.Equal("<CredentialHTTPRequest: redacted>", request.ToString());
    }

    [Fact]
    public void TestRequestValidationRefusesEveryUnsafeShape()
    {
        void Refused(Func<CredentialHTTPRequest> make) =>
            Assert.Equal(CredentialHTTPError.InvalidRequest, Assert.Throws<CredentialHTTPError>(() => make()));
        foreach (var url in new[] { "http://steamcommunity.com/", "HTTPS://steamcommunity.com/", "https://u@steamcommunity.com/",
                     "https://steamcommunity.com/?a=1", "https://steamcommunity.com/?", "https://steamcommunity.com/#f", "https://steamcommunity.com/é" })
        {
            Refused(() => new CredentialHTTPRequest(new Uri(url)));
        }
        foreach (var method in new[] { "", "GE T", "GET\n", "GÉT", "GET:" }) Refused(() => new CredentialHTTPRequest(Base, method: method));
        foreach (var timeout in new[] { 0.0, -1.0, double.NaN, double.PositiveInfinity, double.NegativeInfinity }) Refused(() => new CredentialHTTPRequest(Base, timeout: timeout));
        foreach (var query in new[] { "a b", "a#b", "a\nb", "é", "a\0" }) Refused(() => new CredentialHTTPRequest(Base, query: Bytes(query)));
        Refused(() => new CredentialHTTPRequest(Base, query: Bytes(new string('a', 65_537))));
        _ = new CredentialHTTPRequest(Base, query: Bytes(new string('a', 65_536)));
        foreach (var name in new[] { "", "Host", "HOST", "Proxy-Authorization", "Content-Length", "transfer-encoding", "Bad Name", "Bad:Name", "Bád" })
        {
            Refused(() => new CredentialHTTPRequest(Base, headers: [new(name, Bytes("x"))]));
        }
        foreach (var value in new[] { "a\rb", "a\nb", "a\0b" }) Refused(() => new CredentialHTTPRequest(Base, headers: [new("Cookie", Bytes(value))]));
        Refused(() => new CredentialHTTPRequest(Base, headers: [.. Enumerable.Repeat(new CredentialHTTPHeader("A", Bytes("")), 257)]));
        _ = new CredentialHTTPRequest(Base, headers: [.. Enumerable.Repeat(new CredentialHTTPHeader("A", Bytes("")), 256)]);
        // 128 KiB of header block, counting ": " and "\n".
        _ = new CredentialHTTPRequest(Base, headers: [new("Cookie", Bytes(new string('a', 128 * 1024 - 9)))]);
        Refused(() => new CredentialHTTPRequest(Base, headers: [new("Cookie", Bytes(new string('a', 128 * 1024 - 8)))]));
        _ = new CredentialHTTPRequest(Base, body: new CredentialBytes(new byte[8 * 1024 * 1024]));
        Refused(() => new CredentialHTTPRequest(Base, body: new CredentialBytes(new byte[8 * 1024 * 1024 + 1])));
    }

    [Fact]
    public void TestARequestOwnsItsBytesAndAnErasedRequestCannotBeSnapshotted()
    {
        var cookie = Bytes("s=1");
        var request = new CredentialHTTPRequest(Base, headers: [new("Cookie", cookie)]);
        cookie.Zeroize();
        Assert.Equal("Cookie: s=1\n", Text(request.HeaderBytes));
        var snapshot = request.Snapshot();
        request.Zeroize();
        Assert.Equal("Cookie: s=1\n", Text(snapshot.HeaderBytes));
        Assert.Equal(0, request.UrlBytes.Count + request.HeaderBytes.Count + request.BodyBytes.Count);
        Assert.Equal(CredentialHTTPError.Erased, Assert.Throws<CredentialHTTPError>(request.Snapshot));
        request.Dispose();
        snapshot.Dispose();
        Assert.Equal(0, snapshot.HeaderBytes.Count);
    }

    // MARK: CredentialHTTPResponse

    private static CredentialHTTPResponse Response(string headers) => new(200, Bytes(""), Bytes(headers));

    private static string[] Values(string headers, string name)
    {
        using var response = Response(headers);
        return [.. response.HeaderValues(named: name).Select(Text)];
    }

    [Fact]
    public void TestHeaderValuesComeFromTheFinalBlockOnly()
    {
        const string Interim = "HTTP/1.1 200 Connection established\r\nSet-Cookie: proxy=1\r\n\r\nHTTP/1.1 100 Continue\r\n\r\n";
        Assert.Equal(new[] { "a=1", "b=2" }, Values(Interim + "HTTP/2 302\r\nset-cookie:a=1\r\nSET-COOKIE: \t b=2 \t\r\nLocation: x\r\n\r\n", "Set-Cookie"));
        Assert.Equal(new[] { "x" }, Values(Interim + "HTTP/2 302\r\nLocation: x\r\n\r\n", "location"));
        Assert.Equal(Array.Empty<string>(), Values(Interim + "HTTP/2 200\r\n\r\n", "Set-Cookie"));
        Assert.Equal(new[] { "" }, Values("HTTP/1.1 200 OK\r\nSet-Cookie:  \r\n\r\n", "Set-Cookie"));
        Assert.Equal(new[] { "a: b" }, Values("HTTP/1.1 200 OK\r\nX: a: b\r\n\r\n", "x"));
        // Lines outside a block (before it, or trailers after it) never count.
        Assert.Equal(new[] { "1" }, Values("Set-Cookie: early\r\nHTTP/1.1 200 OK\r\nSet-Cookie: 1\r\n\r\nSet-Cookie: trailer\r\n", "Set-Cookie"));
        Assert.Equal(Array.Empty<string>(), Values("", "Set-Cookie"));
        // A name is matched whole.
        Assert.Equal(Array.Empty<string>(), Values("HTTP/1.1 200 OK\r\nSet-Cookie2: a\r\nSet-Cooki: b\r\n\r\n", "Set-Cookie"));
    }

    [Fact]
    public void TestMalformedHeaderBlocksAreRefused()
    {
        // Lines end only at CRLF, as in Swift: a bare LF stays inside the value.
        Assert.Equal(new[] { "1\n" }, Values("HTTP/1.1 200 OK\r\nA: 1\n\r\n", "A"));
        foreach (var headers in new[] { "HTTP/1.1 200 OK", "HTTP/1.1 200 OK\r\nA: 1", "HTTP/1.1 200 OK\r\nA: 1\r", "HTTP/1.1 200 OK\r\nno colon\r\n\r\n",
                     "HTTP/1.1 200 OK\r\n: empty name\r\n\r\n", "HTTP/1.1 200 OK\r\nA: 1\r\n\r\nX" })
        {
            using var response = Response(headers);
            Assert.Equal(CredentialHTTPError.InvalidResponse, Assert.Throws<CredentialHTTPError>(() => response.HeaderValues(named: "A")));
        }
        using var erased = Response("HTTP/1.1 200 OK\r\nA: 1\r\n\r\n");
        Assert.Equal("<CredentialHTTPResponse: redacted>", erased.ToString());
        erased.Zeroize();
        Assert.Empty(erased.HeaderValues(named: "A"));
        Assert.Equal(0, erased.Body.Count);
    }

    // MARK: CredentialProxySettings

    [Fact]
    public void TestCredentialEndpointsValidateLikeTheLegacyEndpoint()
    {
        void Invalid(Func<CredentialProxyEndpoint> make) => Assert.Equal(ProxyError.InvalidEndpoint, Assert.Throws<ProxyError>(() => make()));
        Invalid(() => new CredentialProxyEndpoint(ProxyEndpointKind.Http, "", 80));
        Invalid(() => new CredentialProxyEndpoint(ProxyEndpointKind.Http, "bad host", 80));
        Invalid(() => new CredentialProxyEndpoint(ProxyEndpointKind.Http, "proxy.example", 0));
        Invalid(() => new CredentialProxyEndpoint(ProxyEndpointKind.Http, "proxy.example", 80, Bytes("a:b")));
        Invalid(() => new CredentialProxyEndpoint(ProxyEndpointKind.Http, "proxy.example", 80, Bytes("a\0")));
        Invalid(() => new CredentialProxyEndpoint(ProxyEndpointKind.Http, "proxy.example", 80, Bytes("a"), Bytes("b\0")));
        Invalid(() => new CredentialProxyEndpoint(ProxyEndpointKind.Http, "proxy.example", 80, password: Bytes("orphan")));
        Invalid(() => new CredentialProxyEndpoint(ProxyEndpointKind.Http, "proxy.example", 80, Bytes(new string('u', 256))));
        Invalid(() => new CredentialProxyEndpoint(ProxyEndpointKind.Http, "proxy.example", 80, Bytes("u"), Bytes(new string('p', 256))));
        using var maximal = new CredentialProxyEndpoint(ProxyEndpointKind.Socks5, "::1", 65535, Bytes(new string('u', 255)), Bytes(new string('p', 255)));
        Assert.Equal("socks5h://[::1]:65535", maximal.Address);
        Assert.Equal("::1", maximal.Host);
        Assert.Equal(65535, maximal.Port);
        Assert.Equal(ProxyEndpointKind.Socks5, maximal.Kind);
        Assert.Equal("<CredentialProxyEndpoint: redacted>", maximal.ToString());
        using var https = new CredentialProxyEndpoint(ProxyEndpointKind.Https, "Proxy.Example", 443);
        Assert.Equal("https://Proxy.Example:443", https.Address);
    }

    [Fact]
    public void TestCredentialRoutesMatchTheLegacyRules()
    {
        Guid inherit = Guid.NewGuid(), direct = Guid.NewGuid(), custom = Guid.NewGuid();
        using var global = new CredentialProxyEndpoint(ProxyEndpointKind.Socks5, "global.example", 1080);
        using var own = new CredentialProxyEndpoint(ProxyEndpointKind.Http, "own.example", 3128);
        var accounts = new Dictionary<Guid, CredentialAccountProxyRule>
        {
            [inherit] = new CredentialAccountProxyRule.Inherit(),
            [direct] = new CredentialAccountProxyRule.Direct(),
            [custom] = new CredentialAccountProxyRule.Custom(own),
        }.ToValueDictionary();
        var off = new CredentialProxySettings();
        Assert.Null(off.Route(null)); Assert.Null(off.Route(Guid.NewGuid()));
        var on = new CredentialProxySettings { Enabled = true, Endpoint = global, Accounts = accounts };
        Assert.Same(global, on.Route(null));
        Assert.Same(global, on.Route(inherit));
        Assert.Same(global, on.Route(Guid.NewGuid()));
        Assert.Null(on.Route(direct));
        Assert.Same(own, on.Route(custom));
        var partial = on with { Enabled = false };
        Assert.Equal(ProxyError.SharedTrafficBlocked, Assert.Throws<ProxyError>(() => partial.Route(null)));
        Assert.Null(partial.Route(inherit));
        Assert.Same(own, partial.Route(custom));
        var missing = new CredentialProxySettings { Enabled = true };
        Assert.Equal(ProxyError.InvalidEndpoint, Assert.Throws<ProxyError>(() => missing.Route(null)));
        Assert.Null((missing with { Accounts = accounts }).Route(direct));
    }

    [Fact]
    public void TestCredentialSettingsCopyDeeplyAndEraseTogether()
    {
        var id = Guid.NewGuid();
        var settings = new CredentialProxySettings
        {
            Enabled = true,
            Endpoint = new CredentialProxyEndpoint(ProxyEndpointKind.Http, "global.example", 8080, Bytes("g"), Bytes("gp")),
            Accounts = new Dictionary<Guid, CredentialAccountProxyRule>
            {
                [id] = new CredentialAccountProxyRule.Custom(new CredentialProxyEndpoint(ProxyEndpointKind.Http, "own.example", 8080, Bytes("o"), Bytes("op"))),
                [Guid.NewGuid()] = new CredentialAccountProxyRule.Direct(),
                [Guid.NewGuid()] = new CredentialAccountProxyRule.Inherit(),
            }.ToValueDictionary(),
        };
        var copy = settings.IndependentCopy();
        Assert.NotSame(settings.Endpoint, copy.Endpoint);
        Assert.Equal(3, copy.Accounts.Count);
        Assert.Equal(settings.Accounts.Values.Select(rule => rule.GetType()), copy.Accounts.Values.Select(rule => rule.GetType()));
        settings.Zeroize();
        Assert.Equal(0, settings.Endpoint!.Password.Count);
        Assert.Equal("gp", Text(copy.Endpoint!.Password));
        var copied = Assert.IsType<CredentialAccountProxyRule.Custom>(copy.Accounts.Get(id));
        Assert.Equal("op", Text(copied.Endpoint.Password));
        Assert.Equal("own.example", copied.Endpoint.Host);
        Assert.Equal(CredentialHTTPError.Erased, Assert.Throws<CredentialHTTPError>(() => settings.IndependentCopy()));
        Assert.Equal(CredentialHTTPError.Erased, Assert.Throws<CredentialHTTPError>(() => settings.Endpoint.IndependentCopy()));
        copy.Zeroize();
        Assert.Equal(0, copied.Endpoint.Username.Count);
    }

    // MARK: CredentialJSONDecoder

    private sealed class Stash : ICredentialDecodable<Stash>
    {
        internal static readonly List<CredentialBytes> Kept = [];

        public static Stash FromDecoder(CredentialDecoder decoder)
        {
            var container = decoder.Container();
            lock (Kept) Kept.Add(container.Decode<CredentialBytes>("secret"));
            _ = container.Decode<int>("number");
            return new Stash();
        }
    }

    public sealed record Defaults
    {
        [JsonPropertyName("name")] public required string Name { get; init; }
        [JsonPropertyName("note")] public string? Note { get; init; }
        [JsonPropertyName("count")] public int? Count { get; init; }
        [JsonPropertyName("kind"), SwiftDefault] public string Kind { get; init; } = "standard";
        [JsonPropertyName("secret")] public CredentialBytes? Secret { get; init; }
    }

    private sealed class Probe : ICredentialDecodable<Probe>
    {
        internal List<string> Seen { get; } = [];

        public static Probe FromDecoder(CredentialDecoder decoder)
        {
            var probe = new Probe();
            var keyed = decoder.Container();
            probe.Seen.Add(string.Join(",", keyed.AllKeys.Order(StringComparer.Ordinal)));
            probe.Seen.Add($"{keyed.Contains("a")} {keyed.Contains("zzz")} {keyed.DecodeNil("n")} {keyed.DecodeNil("a")}");
            probe.Seen.Add($"{keyed.DecodeIfPresent<string>("n") is null} {keyed.DecodeIfPresent<string>("zzz") is null} {keyed.DecodeValueIfPresent<int>("i")}");
            Assert.Equal(CredentialJSONError.MissingValue, Assert.Throws<CredentialJSONError>(() => keyed.Decode<int>("zzz")));
            Assert.Equal(CredentialJSONError.MissingValue, Assert.Throws<CredentialJSONError>(() => keyed.DecodeNil("zzz")));
            Assert.Equal(CredentialJSONError.TypeMismatch, Assert.Throws<CredentialJSONError>(() => keyed.Decode<string>("n")));
            Assert.Equal(CredentialJSONError.TypeMismatch, Assert.Throws<CredentialJSONError>(() => keyed.Decode<int>("a")));
            var nested = keyed.NestedContainer("o");
            probe.Seen.Add(string.Join("/", nested.CodingPath) + "=" + nested.Decode<bool>("b"));
            var list = keyed.NestedUnkeyedContainer("l");
            probe.Seen.Add($"{list.Count} {list.CurrentIndex} {list.IsAtEnd}");
            probe.Seen.Add($"{list.DecodeNil()} {list.CurrentIndex}");      // 1: consumed
            probe.Seen.Add($"{list.DecodeNil()} {list.CurrentIndex}");      // 2: not null, not consumed
            probe.Seen.Add($"{list.Decode<long>()} {list.DecodeIfPresent<string>() is null} {list.CurrentIndex}");
            var inner = list.NestedUnkeyedContainer();
            probe.Seen.Add(string.Join("/", inner.CodingPath) + "=" + inner.Decode<string>());
            probe.Seen.Add($"{list.IsAtEnd} {list.DecodeIfPresent<string>() is null}");
            Assert.Equal(CredentialJSONError.MissingValue, Assert.Throws<CredentialJSONError>(() => list.Decode<int>()));
            Assert.Equal(CredentialJSONError.TypeMismatch, Assert.Throws<CredentialJSONError>(() => keyed.NestedContainer("l")));
            Assert.Equal(CredentialJSONError.TypeMismatch, Assert.Throws<CredentialJSONError>(() => keyed.NestedUnkeyedContainer("o")));
            var single = keyed.SuperDecoder("i").SingleValueContainer();
            probe.Seen.Add($"{single.DecodeNil()} {single.Decode<double>()} {keyed.SuperDecoder().SingleValueContainer().DecodeNil()}");
            return probe;
        }
    }

    [Fact]
    public void TestDecoderContainersBehaveAsSwiftsDecoder()
    {
        var probe = new CredentialJSONDecoder().Decode<Probe>(
            Encoding.UTF8.GetBytes("""{"a":"x","n":null,"i":7,"o":{"b":true},"l":[null,5,null,["deep"]]}"""));
        Assert.Equal(new[]
        {
            "a,i,l,n,o",
            "True False True False",
            "True True 7",
            "o=True",
            "4 0 False",
            "True 1",
            "False 1",
            "5 True 3",
            "l/Index 3=deep",
            "True True",
            "False 7 True",
        }, probe.Seen);
    }

    [Fact]
    public void TestAFailedDecodeErasesEveryCredentialItMade()
    {
        lock (Stash.Kept) Stash.Kept.Clear();
        Assert.Equal(CredentialJSONError.TypeMismatch,
            Assert.Throws<CredentialJSONError>(() => new CredentialJSONDecoder().Decode<Stash>("""{"secret":"abc","number":"1"}"""u8)));
        Assert.Equal(0, Assert.Single(Stash.Kept).Count);
        _ = new CredentialJSONDecoder().Decode<Stash>("""{"secret":"abc","number":1}"""u8);
        Assert.Equal("abc", Text(Stash.Kept[1]));
        // An element that fails after earlier ones decoded erases those too.
        Assert.Equal(CredentialJSONError.TypeMismatch,
            Assert.Throws<CredentialJSONError>(() => new CredentialJSONDecoder().Decode<List<CredentialBytes>>("""["a","b",3]"""u8)));
        Assert.Equal(CredentialJSONError.MissingValue,
            Assert.Throws<CredentialJSONError>(() => new CredentialJSONDecoder().Decode<Defaults>("""{"secret":"kept?"}"""u8)));
    }

    [Fact]
    public void TestRecordsDecodeWithSwiftsSynthesizedRules()
    {
        var decoder = new CredentialJSONDecoder();
        var minimal = decoder.Decode<Defaults>("""{"name":"n"}"""u8);
        Assert.Equal(("n", (string?)null, (int?)null, "standard"), (minimal.Name, minimal.Note, minimal.Count, minimal.Kind));
        Assert.Null(minimal.Secret);
        var full = decoder.Decode<Defaults>("""{"name":"n","note":null,"count":2,"kind":"other","secret":"s","extra":[1,{"x":null}]}"""u8);
        Assert.Equal(("n", (string?)null, (int?)2, "other"), (full.Name, full.Note, full.Count, full.Kind));
        Assert.Equal("s", Text(full.Secret!));
        Assert.Equal(CredentialJSONError.TypeMismatch, Assert.Throws<CredentialJSONError>(() => decoder.Decode<Defaults>("""{"name":null}"""u8)));
        // decodeIfPresent(...) ?? default: an explicit null also keeps the default.
        Assert.Equal("standard", decoder.Decode<Defaults>("""{"name":"n","kind":null}"""u8).Kind);
        Assert.Equal(CredentialJSONError.TypeMismatch, Assert.Throws<CredentialJSONError>(() => decoder.Decode<Defaults>("""{"name":"n","kind":1}"""u8)));
        Assert.Equal(CredentialJSONError.TypeMismatch, Assert.Throws<CredentialJSONError>(() => decoder.Decode<Defaults>("""["n"]"""u8)));
        Assert.Null(decoder.DecodeOptional<Defaults>("null"u8));
    }

    [Fact]
    public void TestCanonicallyEqualKeysAreTheSameKey()
    {
        var decoder = new CredentialJSONDecoder();
        // "é" precomposed and decomposed are one Swift String.
        Assert.Equal(CredentialJSONError.DuplicateKey,
            Assert.Throws<CredentialJSONError>(() => decoder.Decode<Dictionary<string, int>>(Encoding.UTF8.GetBytes("{\"\u00e9\":1,\"e\u0301\":2}"))));
        Assert.Equal(CredentialJSONError.DuplicateKey,
            Assert.Throws<CredentialJSONError>(() => decoder.Decode<Dictionary<string, int>>("{\"a\":1,\"\\u0061\":2}"u8)));
        var map = decoder.Decode<Dictionary<string, int>>(Encoding.UTF8.GetBytes("{\"e\u0301\":1,\"E\":2}"));
        Assert.Equal(2, map.Count);
    }

    [Fact]
    public void TestIntegersAreExactAndLimitsAreChecked()
    {
        var decoder = new CredentialJSONDecoder();
        Assert.Equal(1, decoder.Decode<int>("1.0"u8));
        Assert.Equal(100, decoder.Decode<int>("1e2"u8));
        Assert.Equal(0, decoder.Decode<int>("-0"u8));
        Assert.Equal(long.MinValue, decoder.Decode<long>("-9223372036854775808"u8));
        Assert.Equal(ulong.MaxValue, decoder.Decode<ulong>("18446744073709551615"u8));
        foreach (var text in new[] { "1.5", "1e-1", "2147483648", "\"1\"", "true", "null" })
        {
            Assert.Equal(CredentialJSONError.TypeMismatch, Assert.Throws<CredentialJSONError>(() => decoder.Decode<int>(Encoding.UTF8.GetBytes(text))));
        }
        Assert.Equal(CredentialJSONError.TypeMismatch, Assert.Throws<CredentialJSONError>(() => decoder.Decode<byte>("-1"u8)));
        Assert.Equal(CredentialJSONError.TypeMismatch, Assert.Throws<CredentialJSONError>(() => decoder.Decode<double>("1e400"u8)));
        Assert.Equal(0.5, decoder.Decode<double>("5e-1"u8));
        foreach (var text in new[] { "01", "+1", ".5", "1.", "1e", "-", "NaN", "Infinity", "0x1" })
        {
            Assert.Equal(CredentialJSONError.Malformed, Assert.Throws<CredentialJSONError>(() => decoder.Decode<double>(Encoding.UTF8.GetBytes(text))));
        }
    }

    [Fact]
    public void TestDepthCountsNestedValuesFromTheTop()
    {
        var shallow = new CredentialJSONDecoder(maximumDepth: 2);
        _ = shallow.Decode<List<List<int>>>("[[0]]"u8);
        _ = shallow.Decode<List<List<List<int>>>>("[[[]]]"u8);
        Assert.Equal(CredentialJSONError.LimitExceeded, Assert.Throws<CredentialJSONError>(() => shallow.Decode<List<List<List<int>>>>("[[[0]]]"u8)));
        Assert.Equal(CredentialJSONError.LimitExceeded, Assert.Throws<CredentialJSONError>(() => new CredentialJSONDecoder(maximumDepth: 0).Decode<int>("1"u8)));
        Assert.Equal(CredentialJSONError.LimitExceeded, Assert.Throws<CredentialJSONError>(() => new CredentialJSONDecoder(maximumBytes: 0).Decode<int>("1"u8)));
        Assert.Equal(CredentialJSONError.LimitExceeded, Assert.Throws<CredentialJSONError>(() => new CredentialJSONDecoder(maximumBytes: 2).Decode<int>("123"u8)));
        Assert.Equal(123, new CredentialJSONDecoder(maximumBytes: 3).Decode<int>("123"u8));
    }
}
