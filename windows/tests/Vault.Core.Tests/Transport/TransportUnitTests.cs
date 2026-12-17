using System.IO.Compression;
using System.Text;

namespace Vault.Core.Tests;

/// <summary>The transport engine's parsers, policy functions and decoders, without any connection.</summary>
public class TransportUnitTests
{
    private sealed class Collector : ITransportSink
    {
        public readonly MemoryStream Data = new();
        public readonly List<int> Pieces = [];

        public void Write(ReadOnlySpan<byte> data)
        {
            Pieces.Add(data.Length);
            Data.Write(data);
        }

        public string Text => Encoding.Latin1.GetString(Data.ToArray());
    }

    private static int CodeOf(Action action)
    {
        try
        {
            action();
        }
        catch (TransportException error)
        {
            return error.Code;
        }
        return 0;
    }

    // ---- URL -------------------------------------------------------------------------------------------------

    private static (string Host, TransportHostKind Kind, int Port, string Target, string HostHeader, string Authority) Url(string url)
    {
        var parsed = TransportUrl.Parse(Encoding.UTF8.GetBytes(url));
        return (parsed.Endpoint.Host, parsed.Endpoint.Kind, parsed.Endpoint.Port, Encoding.Latin1.GetString(parsed.Target),
            parsed.Endpoint.HostHeader(443), parsed.Endpoint.Authority);
    }

    [Theory]
    [InlineData("https://api.steampowered.com", "api.steampowered.com", 443, "/", "api.steampowered.com", "api.steampowered.com:443")]
    [InlineData("https://api.steampowered.com/", "api.steampowered.com", 443, "/", "api.steampowered.com", "api.steampowered.com:443")]
    [InlineData("HTTPS://Example.COM:8443/a/b?c=d&e=f#fragment", "Example.COM", 8443, "/a/b?c=d&e=f", "Example.COM:8443", "Example.COM:8443")]
    [InlineData("https://host:/x", "host", 443, "/x", "host", "host:443")]
    [InlineData("https://host:0443/x", "host", 443, "/x", "host", "host:443")]
    [InlineData("https://host?q=1", "host", 443, "/?q=1", "host", "host:443")]
    [InlineData("https://host/path?", "host", 443, "/path?", "host", "host:443")]
    [InlineData("https://host#only", "host", 443, "/", "host", "host:443")]
    [InlineData("https://host./a", "host.", 443, "/a", "host.", "host.:443")]
    [InlineData("https://host/a/../b/./c", "host", 443, "/b/c", "host", "host:443")]
    [InlineData("https://host/a/%2e%2E/b", "host", 443, "/b", "host", "host:443")]
    [InlineData("https://host/..", "host", 443, "/", "host", "host:443")]
    [InlineData("https://host/a/..?x=/../y", "host", 443, "/?x=/../y", "host", "host:443")]
    [InlineData("https://host/.hidden/..a/b.", "host", 443, "/.hidden/..a/b.", "host", "host:443")]
    [InlineData("https://host/caf\u00e9?x=\u00fc", "host", 443, "/caf\u00c3\u00a9?x=\u00c3\u00bc", "host", "host:443")]
    public void UrlsParseAsLibcurlParsesThem(string url, string host, int port, string target, string hostHeader, string authority)
    {
        var parsed = Url(url);
        Assert.Equal(host, parsed.Host);
        Assert.Equal(TransportHostKind.Name, parsed.Kind);
        Assert.Equal(port, parsed.Port);
        Assert.Equal(target, parsed.Target);
        Assert.Equal(hostHeader, parsed.HostHeader);
        Assert.Equal(authority, parsed.Authority);
    }

    [Theory]
    [InlineData("https://127.0.0.1:8443/", "127.0.0.1", "127.0.0.1:8443")]
    [InlineData("https://2130706433/", "127.0.0.1", "127.0.0.1")]
    [InlineData("https://0x7f.1/", "127.0.0.1", "127.0.0.1")]
    [InlineData("https://0177.0.0.01/", "127.0.0.1", "127.0.0.1")]
    [InlineData("https://1.2.772/", "1.2.3.4", "1.2.3.4")]
    public void NumericHostsBecomeDottedDecimal(string url, string host, string hostHeader)
    {
        var parsed = Url(url);
        Assert.Equal(TransportHostKind.IPv4, parsed.Kind);
        Assert.Equal(host, parsed.Host);
        Assert.Equal(hostHeader, parsed.HostHeader);
    }

    [Theory]
    [InlineData("https://256.1.1.1/")]
    [InlineData("https://1.2.3.4./")]
    [InlineData("https://08.1.1.1/")]
    [InlineData("https://0x.1.1.1/")]
    [InlineData("https://4294967296/")]
    [InlineData("https://1.2.3.4.5/")]
    public void NumbersThatAreNoAddressStayNames(string url) => Assert.Equal(TransportHostKind.Name, Url(url).Kind);

    [Fact]
    public void Ipv6LiteralsKeepTheirTextAndGetBrackets()
    {
        var parsed = Url("https://[2001:DB8::1]:8443/x");
        Assert.Equal(TransportHostKind.IPv6, parsed.Kind);
        Assert.Equal("2001:DB8::1", parsed.Host);
        Assert.Equal("[2001:DB8::1]:8443", parsed.HostHeader);
        Assert.Equal("[2001:DB8::1]:8443", parsed.Authority);
        Assert.Equal("[::1]", Url("https://[::1]/").HostHeader);
    }

    [Theory]
    [InlineData("http://host/", 1)]
    [InlineData("ftp://host/", 1)]
    [InlineData("host/path", 1)]
    [InlineData("host:443/path", 1)]
    [InlineData("", 3)]
    [InlineData("https:host", 1)]
    [InlineData("https:/host/", 3)]
    [InlineData("https:///host/", 3)]
    [InlineData("https://", 3)]
    [InlineData("https:///", 3)]
    [InlineData("https://user@host/", 3)]
    [InlineData("https://user:secret@host/", 3)]
    [InlineData("https://host:port/", 3)]
    [InlineData("https://host:65536/", 3)]
    [InlineData("https://host:-1/", 3)]
    [InlineData("https://ho st/", 3)]
    [InlineData("https://host/a b", 3)]
    [InlineData("https://host/a\tb", 3)]
    [InlineData("https://host/a\r\nb", 3)]
    [InlineData("https://host/\u007f", 3)]
    [InlineData("https://h\u00f6st/", 3)]
    [InlineData("https://ho%73t/", 3)]
    [InlineData("https://ho[st/", 3)]
    [InlineData("https://[::1/", 3)]
    [InlineData("https://[::1]x/", 3)]
    [InlineData("https://[fe80::1%25eth0]/", 3)]
    [InlineData("https://[not-an-address]/", 3)]
    [InlineData("https://[127.0.0.1]/", 3)]
    [InlineData("https://a:1:2/", 3)]
    [InlineData("https://ho\\st/", 3)]
    public void UrlsThatAreRefused(string url, int code) => Assert.Equal(code, CodeOf(() => TransportUrl.Parse(Encoding.UTF8.GetBytes(url))));

    [Theory]
    [InlineData("", "", "")]
    [InlineData("/", "/", "")]
    [InlineData("/a/b/c", "/a/b/c", "")]
    [InlineData("/a/./b", "/a/b", "")]
    [InlineData("/a/b/.", "/a/b/", "")]
    [InlineData("/a/b/..", "/a/", "")]
    [InlineData("/a/b/../", "/a/", "")]
    [InlineData("/../../a", "/a", "")]
    [InlineData("/a/b/../../../c", "/c", "")]
    [InlineData("/a/%2e/b", "/a/b", "")]
    [InlineData("/a/.%2E/b", "/b", "")]
    [InlineData("/a/...", "/a/...", "")]
    [InlineData("/a/..b", "/a/..b", "")]
    [InlineData("/a//b", "/a//b", "")]
    [InlineData("/.", "/", "")]
    public void DotSegmentsAreRemoved(string path, string expected, string unused)
    {
        _ = unused;
        var output = new byte[Math.Max(path.Length, 1)];
        var length = TransportUrl.RemoveDotSegments(Encoding.ASCII.GetBytes(path), output);
        Assert.Equal(expected, Encoding.ASCII.GetString(output, 0, length));
    }

    // ---- Proxy strings -----------------------------------------------------------------------------------------

    [Theory]
    [InlineData("http://127.0.0.1:8080", "Http", "127.0.0.1", 8080)]
    [InlineData("http://proxy.example", "Http", "proxy.example", 1080)]
    [InlineData("https://proxy.example", "Https", "proxy.example", 443)]
    [InlineData("https://proxy.example:8443/", "Https", "proxy.example", 8443)]
    [InlineData("socks5h://proxy.example", "Socks5", "proxy.example", 1080)]
    [InlineData("socks5h://[::1]:9050", "Socks5", "::1", 9050)]
    public void ProxyStringsParse(string proxy, string kind, string host, int port)
    {
        var route = TransportRoute.Parse(proxy);
        Assert.NotNull(route);
        Assert.Equal(Enum.Parse<TransportProxyKind>(kind), route.Kind);
        Assert.Equal(host, route.Endpoint!.Host);
        Assert.Equal(port, route.Endpoint.Port);
    }

    [Fact]
    public void TheEmptyProxyStringIsTheDirectRoute()
    {
        var route = TransportRoute.Parse("");
        Assert.NotNull(route);
        Assert.Equal(TransportProxyKind.Direct, route.Kind);
        Assert.Null(route.Endpoint);
    }

    [Theory]
    [InlineData("http://")]
    [InlineData("http:///")]
    [InlineData("http://user:secret@proxy.example:8080")]
    [InlineData("http://proxy.example:8080/path")]
    [InlineData("http://proxy.example:8080?x")]
    [InlineData("http://proxy.example:port")]
    [InlineData("http://proxy.example:70000")]
    [InlineData("http://pro xy.example")]
    [InlineData("socks5://proxy.example")]
    [InlineData("socks4://proxy.example")]
    [InlineData("HTTP://proxy.example")]
    [InlineData("proxy.example:8080")]
    public void ProxyStringsThatAreRefused(string proxy) => Assert.Null(TransportRoute.Parse(proxy));

    // ---- Addresses -----------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("0.0.0.0", true)]
    [InlineData("127.0.0.1", true)]
    [InlineData("255.255.255.255", true)]
    [InlineData("256.0.0.1", false)]
    [InlineData("01.2.3.4", false)]
    [InlineData("1.2.3", false)]
    [InlineData("1.2.3.4.5", false)]
    [InlineData("1.2.3.4.", false)]
    [InlineData("1..3.4", false)]
    [InlineData(".1.2.3", false)]
    [InlineData("1.2.3.a", false)]
    [InlineData("", false)]
    public void StrictIPv4IsInetPton(string text, bool expected) => Assert.Equal(expected, TransportAddress.IsStrictIPv4(text));

    [Theory]
    [InlineData("00000000000000000000000000000001", "::1")]
    [InlineData("00000000000000000000000000000000", "::")]
    [InlineData("20010db8000000000000000000000001", "2001:db8::1")]
    [InlineData("20010db8000000010000000000000001", "2001:db8:0:1::1")]
    [InlineData("20010db8000100000001000000000001", "2001:db8:1:0:1::1")]
    [InlineData("20010000000000010000000000000001", "2001:0:0:1::1")]
    [InlineData("fe800000000000000000000000000000", "fe80::")]
    [InlineData("00010002000300040005000600070008", "1:2:3:4:5:6:7:8")]
    [InlineData("00010000000300040005000600070008", "1:0:3:4:5:6:7:8")]
    [InlineData("00000000000000000000ffff7f000001", "::ffff:127.0.0.1")]
    [InlineData("0000000000000000000000007f000001", "::127.0.0.1")]
    [InlineData("ABCDEF01234567890000000000000000", "abcd:ef01:2345:6789::")]
    public void IPv6IsWrittenAsInetNtopWritesIt(string hex, string expected) =>
        Assert.Equal(expected, TransportAddress.FormatIPv6(Convert.FromHexString(hex)));

    [Fact]
    public void AddressesFromBytesAreEndpoints()
    {
        var four = TransportEndpoint.FromAddress([10, 0, 0, 255], 443);
        Assert.Equal((TransportHostKind.IPv4, "10.0.0.255", "10.0.0.255:443"), (four.Kind, four.Host, four.Authority));
        var six = TransportEndpoint.FromAddress(Convert.FromHexString("00000000000000000000000000000001"), 8443);
        Assert.Equal((TransportHostKind.IPv6, "::1", "[::1]:8443"), (six.Kind, six.Host, six.Authority));
    }

    [Theory]
    [InlineData("Example.COM.", "example.com")]
    [InlineData("LOCALHOST", "localhost")]
    [InlineData("localhost.", "localhost")]
    [InlineData("[::1]", "::1")]
    public void TlsNamesDropOneDotAndCase(string host, string expected) =>
        Assert.Equal(expected, TransportEndpoint.Create(host, 443)!.TlsName);

    // ---- Host rules (BrowserProxy.c) -----------------------------------------------------------------------------

    [Theory]
    [InlineData("example.com", "example.com")]
    [InlineData("Example.COM.", "example.com")]
    [InlineData("a-b.c1.d", "a-b.c1.d")]
    [InlineData("localhost", "localhost")]
    [InlineData("1.2.3", "1.2.3")]
    [InlineData("256.1.1.1", "256.1.1.1")]
    [InlineData("01.2.3.4", "01.2.3.4")]
    [InlineData("", null)]
    [InlineData(".", null)]
    [InlineData("example..com", null)]
    [InlineData(".example.com", null)]
    [InlineData("example.com..", null)]
    [InlineData("-example.com", null)]
    [InlineData("example-.com", null)]
    [InlineData("example.com-", null)]
    [InlineData("exa_mple.com", null)]
    [InlineData("example.com/", null)]
    [InlineData("example.com:443", null)]
    [InlineData("ex ample.com", null)]
    [InlineData("ex\0ample.com", null)]
    [InlineData("b\u00fccher.example", null)]
    [InlineData("1.2.3.4", null)]
    [InlineData("127.0.0.1.", null)]
    [InlineData("*.example.com", null)]
    public void HostsAreNormalizedAsInC(string host, string? expected) => Assert.Equal(expected, TransportHostRules.NormalizeHost(host));

    [Fact]
    public void HostAndLabelLengthsAreBounded()
    {
        var label63 = new string('a', 63);
        Assert.Equal(label63 + ".com", TransportHostRules.NormalizeHost(label63 + ".com"));
        Assert.Null(TransportHostRules.NormalizeHost(new string('a', 64) + ".com"));
        var host253 = string.Join(".", Enumerable.Repeat(new string('a', 49), 5)) + ".abc";
        Assert.Equal(253, host253.Length);
        Assert.Equal(host253, TransportHostRules.NormalizeHost(host253));
        Assert.Equal(host253, TransportHostRules.NormalizeHost(host253 + "."));
        Assert.Null(TransportHostRules.NormalizeHost(host253 + "a"));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("example.com", true)]
    [InlineData("example.com\n*.example.org", true)]
    [InlineData("*.com", true)]
    [InlineData("Example.COM.", true)]
    [InlineData("example.com\n", false)]
    [InlineData("\nexample.com", false)]
    [InlineData("example.com\n\nexample.org", false)]
    [InlineData("*", false)]
    [InlineData("*.", false)]
    [InlineData("*.*.example.com", false)]
    [InlineData("exa*mple.com", false)]
    [InlineData("1.2.3.4", false)]
    [InlineData("example.com\r\nexample.org", false)]
    [InlineData("https://example.com", false)]
    public void RulesAreValidatedAsInC(string? rules, bool expected) => Assert.Equal(expected, TransportHostRules.ValidRules(rules));

    [Theory]
    [InlineData("example.com", "example.com", true)]
    [InlineData("example.com", "www.example.com", false)]
    [InlineData("example.com", "notexample.com", false)]
    [InlineData("*.example.com", "www.example.com", true)]
    [InlineData("*.example.com", "a.b.example.com", true)]
    [InlineData("*.example.com", "example.com", false)]
    [InlineData("*.example.com", "badexample.com", false)]
    [InlineData("*.Example.COM.", "www.example.com", true)]
    [InlineData("a.com\nb.com\n*.c.com", "b.com", true)]
    [InlineData("a.com\nb.com\n*.c.com", "x.c.com", true)]
    [InlineData("a.com\nb.com\n*.c.com", "c.com", false)]
    [InlineData("", "example.com", false)]
    public void RulesMatchAsInC(string rules, string host, bool expected) => Assert.Equal(expected, TransportHostRules.MatchesRules(rules, host));

    [Theory]
    // allowed, blocked, address type, host, expected
    [InlineData(null, null, 3, "anything.example", true)]
    [InlineData(null, null, 1, "10.0.0.1", true)]
    [InlineData(null, null, 4, "::1", true)]
    [InlineData(null, null, 3, "not a host", true)]
    [InlineData(null, "bad.example\n*.ads.example", 3, "bad.example", false)]
    [InlineData(null, "bad.example\n*.ads.example", 3, "BAD.example.", false)]
    [InlineData(null, "bad.example\n*.ads.example", 3, "x.ads.example", false)]
    [InlineData(null, "bad.example\n*.ads.example", 3, "ads.example", true)]
    [InlineData(null, "bad.example", 1, "10.0.0.1", true)]
    [InlineData("good.example\n*.cdn.example", null, 3, "good.example", true)]
    [InlineData("good.example\n*.cdn.example", null, 3, "a.cdn.example", true)]
    [InlineData("good.example\n*.cdn.example", null, 3, "other.example", false)]
    [InlineData("good.example\n*.cdn.example", null, 1, "10.0.0.1", false)]
    [InlineData("good.example\n*.cdn.example", null, 4, "::1", false)]
    [InlineData("good.example\n*.cdn.example", null, 3, "10.0.0.1", false)]
    [InlineData("*.example", "bad.example", 3, "bad.example", false)]
    [InlineData("*.example", "bad.example", 3, "good.example", true)]
    [InlineData("", null, 3, "good.example", false)]
    public void HostPolicyIsAppliedAsInC(string? allowed, string? blocked, byte addressType, string host, bool expected) =>
        Assert.Equal(expected, TransportHostRules.HostAllowed(allowed, blocked, addressType, host));

    // ---- Buffers and credentials ---------------------------------------------------------------------------------

    [Fact]
    public void TheBufferRefusesWholePiecesBeyondItsLimit()
    {
        var buffer = new TransportBuffer(10);
        Assert.True(buffer.Append("12345"u8));
        Assert.False(buffer.Append("123456"u8));
        Assert.Equal("12345", Encoding.ASCII.GetString(buffer.Memory.Span));
        Assert.True(buffer.Append("67890"u8));
        Assert.False(buffer.Append("x"u8));
        Assert.True(buffer.Append(default));
        Assert.Equal("1234567890", Encoding.ASCII.GetString(buffer.Memory.Span));
        buffer.Erase();
        Assert.Equal(0, buffer.Memory.Length);
    }

    [Fact]
    public void TheBufferGrowsUpToItsLimit()
    {
        var buffer = new TransportBuffer(100_000);
        var piece = new byte[7001];
        Array.Fill(piece, (byte)'z');
        var total = 0;
        while (buffer.Append(piece)) total += piece.Length;
        Assert.Equal(100_000 / 7001 * 7001, total);
        Assert.Equal(total, buffer.Size);
        Assert.All(buffer.Memory.ToArray(), value => Assert.Equal((byte)'z', value));
    }

    [Theory]
    [InlineData("user", "user", true)]
    [InlineData("us%65r", "user", true)]
    [InlineData("%41%4a%4A", "AJJ", true)]
    [InlineData("100%", "100%", true)]
    [InlineData("%zz%4", "%zz%4", true)]
    [InlineData("a%00b", "", false)]
    [InlineData("", "", true)]
    public void SocksCredentialsArePercentDecoded(string given, string decoded, bool valid)
    {
        using var credentials = new TransportCredentials(Encoding.ASCII.GetBytes(given), "p%20w"u8);
        Assert.Equal(valid, credentials.Valid);
        Assert.Equal(given, Encoding.ASCII.GetString(credentials.Username));
        Assert.Equal("p%20w", Encoding.ASCII.GetString(credentials.Password));
        if (!valid) return;
        Assert.Equal(decoded, Encoding.ASCII.GetString(credentials.SocksUsername));
        Assert.Equal("p w", Encoding.ASCII.GetString(credentials.SocksPassword));
    }

    // ---- Chunked bodies ------------------------------------------------------------------------------------------

    private static (int Code, string Body, string Trailers, int Used, bool Done) Dechunk(string wire, int pieceSize = int.MaxValue)
    {
        var body = new Collector();
        var trailers = new Collector();
        using var decoder = new TransportChunkedDecoder(body, trailers);
        var data = Encoding.Latin1.GetBytes(wire);
        var used = 0;
        var code = CodeOf(() =>
        {
            while (used < data.Length && !decoder.Done)
            {
                var piece = Math.Min(pieceSize, data.Length - used);
                var taken = decoder.Read(data.AsSpan(used, piece));
                used += taken;
                if (taken < piece) break;
            }
        });
        return (code, body.Text, trailers.Text, used, decoder.Done);
    }

    [Theory]
    [InlineData("5\r\nhello\r\n0\r\n\r\n", "hello", "")]
    [InlineData("5\r\nhello\r\n6\r\n world\r\n0\r\n\r\n", "hello world", "")]
    [InlineData("5;name=value\r\nhello\r\n0;last\r\n\r\n", "hello", "")]
    [InlineData("5\nhello\n0\n\n", "hello", "")]
    [InlineData("00005\r\nhello\r\n000\r\n\r\n", "hello", "")]
    [InlineData("A\r\n0123456789\r\na\r\nabcdefghij\r\n0\r\n\r\n", "0123456789abcdefghij", "")]
    [InlineData("0\r\n\r\n", "", "")]
    [InlineData("3\r\nabc\r\n0\r\nX-Sum: 1\r\n\r\n", "abc", "X-Sum: 1\r\n")]
    [InlineData("3\r\nabc\r\n0\r\nA: 1\r\nB: 2\r\n\r\n", "abc", "A: 1\r\nB: 2\r\n")]
    [InlineData("3\r\nabc\r\n0\nA: 1\nB: 2\n\n", "abc", "A: 1\r\nB: 2\r\n")]
    public void ChunkedBodiesDecode(string wire, string body, string trailers)
    {
        foreach (var pieceSize in new[] { int.MaxValue, 1, 2, 3, 7 })
        {
            var result = Dechunk(wire + "EXTRA", pieceSize);
            Assert.Equal((0, body, trailers, wire.Length, true), result);
        }
    }

    [Theory]
    [InlineData("xyz\r\n", 56)]
    [InlineData("\r\n5\r\nhello", 56)]
    [InlineData(" 5\r\nhello", 56)]
    [InlineData("-5\r\nhello", 56)]
    [InlineData("5\r\nhelloXX", 56)]
    [InlineData("5\r\nhello\rX", 56)]
    [InlineData("11111111111111111\r\n", 56)]
    [InlineData("8000000000000000\r\n", 56)]
    [InlineData("0\r\nA: 1\rX", 56)]
    [InlineData("0\r\n\rX", 56)]
    public void BrokenChunkFramingIsRefused(string wire, int code)
    {
        foreach (var pieceSize in new[] { int.MaxValue, 1 }) Assert.Equal(code, Dechunk(wire, pieceSize).Code);
    }

    [Fact]
    public void ChunkSizesUseUpToSixteenDigits()
    {
        var result = Dechunk("0000000000000003\r\nabc\r\n0\r\n\r\n");
        Assert.Equal((0, "abc", true), (result.Code, result.Body, result.Done));
        Assert.False(Dechunk("7fffffffffffffff\r\nabc").Done);
        Assert.Equal(0, Dechunk("7fffffffffffffff\r\nabc").Code);
    }

    [Fact]
    public void TrailerLinesAreBounded()
    {
        var fits = "0\r\n" + new string('t', 4093) + "\r\n\r\n";
        Assert.Equal((0, true), (Dechunk(fits).Code, Dechunk(fits).Done));
        Assert.Equal(100, Dechunk("0\r\n" + new string('t', 4094) + "\r\n\r\n").Code);
    }

    [Fact]
    public void AnUnfinishedChunkedBodyIsNotDone()
    {
        foreach (var wire in new[] { "", "5", "5\r\n", "5\r\nhel", "5\r\nhello", "5\r\nhello\r\n", "5\r\nhello\r\n0", "5\r\nhello\r\n0\r\n", "5\r\nhello\r\n0\r\n\r", "0\r\nA: 1\r\n" })
        {
            var result = Dechunk(wire);
            Assert.Equal((0, false, wire.Length), (result.Code, result.Done, result.Used));
        }
    }

    // ---- Compressed bodies -----------------------------------------------------------------------------------------

    private static byte[] Compress(byte[] plain, string format, CompressionLevel level)
    {
        using var output = new MemoryStream();
        using (Stream compressor = format switch
        {
            "gzip" => new GZipStream(output, level, leaveOpen: true),
            "zlib" => new ZLibStream(output, level, leaveOpen: true),
            _ => new DeflateStream(output, level, leaveOpen: true),
        })
            compressor.Write(plain);
        return output.ToArray();
    }

    private static (int Code, byte[] Plain, List<int> Pieces) Decode(bool gzip, byte[] compressed, int pieceSize = int.MaxValue, Random? random = null)
    {
        var collector = new Collector();
        using var stage = new TransportInflateStage(gzip, collector);
        var code = CodeOf(() =>
        {
            var offset = 0;
            while (offset < compressed.Length)
            {
                var piece = Math.Min(random is null ? pieceSize : random.Next(1, 700), compressed.Length - offset);
                stage.Write(compressed.AsSpan(offset, piece));
                offset += piece;
            }
        });
        return (code, collector.Data.ToArray(), collector.Pieces);
    }

    private static void AssertPlain(byte[] expected, (int Code, byte[] Plain, List<int> Pieces) result)
    {
        Assert.Equal(0, result.Code);
        Assert.True(expected.AsSpan().SequenceEqual(result.Plain), $"Decoded {result.Plain.Length} bytes that differ from the {expected.Length} expected.");
    }

    private static IEnumerable<byte[]> Samples()
    {
        var random = new Random(20261217);
        yield return [];
        yield return [0];
        yield return Encoding.ASCII.GetBytes("{\"success\":true,\"compressed\":true}");
        yield return new byte[100_000];
        var noise = new byte[70_000];
        random.NextBytes(noise);
        yield return noise;
        // Text with repetitions near and far, to use every length and distance code.
        var text = new MemoryStream();
        var words = Enumerable.Range(0, 300).Select(index => Encoding.ASCII.GetBytes("word" + index * 7919 % 1000 + " ")).ToArray();
        while (text.Length < 400_000)
        {
            text.Write(words[random.Next(words.Length)]);
            if (random.Next(50) == 0) text.Write(noise, random.Next(60_000), random.Next(1, 300));
        }
        yield return text.ToArray();
        var runs = new MemoryStream();
        while (runs.Length < 300_000)
        {
            var run = new byte[random.Next(1, 4000)];
            Array.Fill(run, (byte)random.Next(4));
            runs.Write(run);
        }
        yield return runs.ToArray();
    }

    [Fact]
    public void CompressedBodiesDecodeLikeZlibInAnyPieces()
    {
        var random = new Random(42);
        foreach (var plain in Samples())
        {
            foreach (var level in new[] { CompressionLevel.NoCompression, CompressionLevel.Fastest, CompressionLevel.Optimal, CompressionLevel.SmallestSize })
            {
                var gzipped = Compress(plain, "gzip", level);
                var zlibbed = Compress(plain, "zlib", level);
                var raw = Compress(plain, "raw", level);
                foreach (var pieceSize in new[] { int.MaxValue, 1, 2, 5, 1000 })
                {
                    // Skip the slowest combinations of large inputs with tiny pieces.
                    if (pieceSize <= 2 && plain.Length > 100_000) continue;
                    // "gzip" detects a gzip or a zlib wrapper; "deflate" takes a zlib wrapper or none.
                    AssertPlain(plain, Decode(true, gzipped, pieceSize));
                    AssertPlain(plain, Decode(true, zlibbed, pieceSize));
                    AssertPlain(plain, Decode(false, zlibbed, pieceSize));
                    AssertPlain(plain, Decode(false, raw, pieceSize));
                }
                AssertPlain(plain, Decode(true, gzipped, random: random));
                AssertPlain(plain, Decode(false, raw, random: random));
            }
        }
    }

    [Fact]
    public void DecodedDataArrivesInPiecesOfAtMost16384Bytes()
    {
        var plain = new byte[8 * 1024 * 1024 + 1];
        Array.Fill(plain, (byte)'x');
        var result = Decode(true, Compress(plain, "gzip", CompressionLevel.Optimal));
        Assert.Equal(0, result.Code);
        Assert.Equal(plain.Length, result.Plain.Length);
        Assert.All(result.Pieces, piece => Assert.InRange(piece, 1, 16384));
    }

    [Fact]
    public void DamagedCompressedDataIsBadContentEncoding()
    {
        var plain = Samples().ElementAt(5);
        var gzipped = Compress(plain, "gzip", CompressionLevel.Optimal);
        var zlibbed = Compress(plain, "zlib", CompressionLevel.Optimal);

        // Not a gzip or zlib header at all.
        Assert.Equal(61, Decode(true, Encoding.ASCII.GetBytes("plain text, not compressed")).Code);
        // A raw stream is no "gzip".
        Assert.Equal(61, Decode(true, Compress(plain, "raw", CompressionLevel.Optimal)).Code);
        // gzip sent as "deflate": neither a zlib header nor valid raw DEFLATE.
        Assert.Equal(61, Decode(false, gzipped).Code);
        // Wrong checksum and wrong length in the gzip trailer.
        var badCrc = (byte[])gzipped.Clone();
        badCrc[^8] ^= 1;
        Assert.Equal(61, Decode(true, badCrc).Code);
        var badLength = (byte[])gzipped.Clone();
        badLength[^1] ^= 1;
        Assert.Equal(61, Decode(true, badLength).Code);
        // Wrong Adler-32 in the zlib trailer.
        var badAdler = (byte[])zlibbed.Clone();
        badAdler[^1] ^= 1;
        Assert.Equal(61, Decode(false, badAdler).Code);
        Assert.Equal(61, Decode(true, badAdler).Code);
        // Unknown compression method and reserved flags in a gzip header.
        var badMethod = (byte[])gzipped.Clone();
        badMethod[2] = 7;
        Assert.Equal(61, Decode(true, badMethod).Code);
        var badFlags = (byte[])gzipped.Clone();
        badFlags[3] = 0x20;
        Assert.Equal(61, Decode(true, badFlags).Code);
        // A zlib header that announces a preset dictionary.
        Assert.Equal(61, Decode(false, [0x78, 0xBB, 1, 2, 3, 4, 5]).Code);
        // Invalid block type, a stored block whose length check fails, a distance before the start of the data.
        Assert.Equal(61, Decode(false, [0x07, 0x00]).Code);
        Assert.Equal(61, Decode(false, [0x01, 0x05, 0x00, 0x00, 0x00, 1, 2, 3, 4, 5]).Code);
        // A final block of fixed codes whose first symbol copies 3 bytes from 1 byte back, with nothing decoded yet.
        Assert.Equal(61, Decode(false, [0x03, 0x02, 0x00, 0x00]).Code);
    }

    [Fact]
    public void EveryDamagedByteIsNoticedOrHarmless()
    {
        // Flip each bit of a small stream in turn: the decoder must end with success (the damage was harmless, or
        // the stream now looks unfinished), CURLE_WRITE_ERROR or CURLE_BAD_CONTENT_ENCODING, never with another
        // exception and never without ending.
        var plain = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("The quick brown fox jumps over the lazy dog. ", 40)));
        foreach (var format in new[] { "gzip", "zlib", "raw" })
        {
            var compressed = Compress(plain, format, CompressionLevel.Optimal);
            for (var index = 0; index < compressed.Length; index++)
            {
                for (var bit = 0; bit < 8; bit++)
                {
                    var damaged = (byte[])compressed.Clone();
                    damaged[index] ^= (byte)(1 << bit);
                    var result = Decode(format == "gzip", damaged, pieceSize: 3);
                    Assert.Contains(result.Code, new[] { 0, 23, 61 });
                }
            }
        }
    }

    [Fact]
    public void DataAfterTheCompressedStreamIsAWriteError()
    {
        var plain = Encoding.ASCII.GetBytes("hello hello hello hello");
        var gzipped = Compress(plain, "gzip", CompressionLevel.Optimal);
        var zlibbed = Compress(plain, "zlib", CompressionLevel.Optimal);
        var raw = Compress(plain, "raw", CompressionLevel.Optimal);
        foreach (var pieceSize in new[] { int.MaxValue, 1 })
        {
            Assert.Equal(23, Decode(true, [.. gzipped, 0]).Code);
            // A second gzip member is not decoded, as with zlib's inflate().
            Assert.Equal(23, Decode(true, [.. gzipped, .. gzipped], pieceSize).Code);
            Assert.Equal(23, Decode(false, [.. zlibbed, 9], pieceSize).Code);
            Assert.Equal(23, Decode(true, [.. zlibbed, 9], pieceSize).Code);
            // After raw DEFLATE libcurl tolerates up to four unknown trailer bytes.
            AssertPlain(plain, Decode(false, [.. raw, 1, 2, 3, 4], pieceSize));
            Assert.Equal(23, Decode(false, [.. raw, 1, 2, 3, 4, 5], pieceSize).Code);
        }
        // What was decoded before the error has been passed on.
        Assert.Equal(plain, Decode(true, [.. gzipped, 0]).Plain);
    }

    [Fact]
    public void ACompressedStreamThatStopsEarlyIsNotAnError()
    {
        var plain = Samples().ElementAt(5);
        foreach (var format in new[] { "gzip", "zlib", "raw" })
        {
            var compressed = Compress(plain, format, CompressionLevel.Optimal);
            foreach (var keep in new[] { 0, 1, 2, 5, 11, compressed.Length / 2, compressed.Length - 9, compressed.Length - 1 })
            {
                var result = Decode(format == "gzip", compressed[..keep], pieceSize: 4096);
                Assert.Equal(0, result.Code);
                Assert.True(result.Plain.Length <= plain.Length);
                Assert.True(plain.AsSpan(0, result.Plain.Length).SequenceEqual(result.Plain));
            }
        }
    }

    [Fact]
    public void GzipHeadersWithEveryOptionalFieldAreRead()
    {
        var plain = Encoding.ASCII.GetBytes("optional gzip header fields");
        var raw = Compress(plain, "raw", CompressionLevel.Optimal);
        var crc = TransportChecksum.Crc32(0, plain);
        byte[] trailer = [(byte)crc, (byte)(crc >> 8), (byte)(crc >> 16), (byte)(crc >> 24), (byte)plain.Length, 0, 0, 0];
        // FLG = FTEXT | FHCRC | FEXTRA | FNAME | FCOMMENT
        byte[] header = [0x1F, 0x8B, 8, 0x1F, 1, 2, 3, 4, 0, 255, 3, 0, 9, 8, 7, (byte)'n', (byte)'a', (byte)'m', (byte)'e', 0, (byte)'c', 0];
        var headerCrc = TransportChecksum.Crc32(0, header) & 0xFFFF;
        byte[] stream = [.. header, (byte)headerCrc, (byte)(headerCrc >> 8), .. raw, .. trailer];
        foreach (var pieceSize in new[] { int.MaxValue, 1, 3 })
        {
            AssertPlain(plain, Decode(true, stream, pieceSize));
        }
        var wrongHeaderCrc = (byte[])stream.Clone();
        wrongHeaderCrc[header.Length] ^= 1;
        Assert.Equal(61, Decode(true, wrongHeaderCrc).Code);
        // An empty extra field and no other option.
        byte[] minimal = [0x1F, 0x8B, 8, 0x04, 0, 0, 0, 0, 0, 255, 0, 0, .. raw, .. trailer];
        AssertPlain(plain, Decode(true, minimal));
    }

    [Fact]
    public void ChecksumsMatchTheirReferenceValues()
    {
        // The check values of the two algorithms for "123456789".
        Assert.Equal(0xCBF43926u, TransportChecksum.Crc32(0, "123456789"u8));
        Assert.Equal(0x091E01DEu, TransportChecksum.Adler32(1, "123456789"u8));
        Assert.Equal(0xCBF43926u, TransportChecksum.Crc32(TransportChecksum.Crc32(0, "1234"u8), "56789"u8));
        Assert.Equal(0x091E01DEu, TransportChecksum.Adler32(TransportChecksum.Adler32(1, "1234"u8), "56789"u8));
        var large = new byte[1_000_000];
        Array.Fill(large, (byte)0xFF);
        // Adler-32 of a million 0xFF bytes, computed independently below with 64-bit sums.
        ulong a = 1, b = 0;
        foreach (var value in large)
        {
            a = (a + value) % 65521;
            b = (b + a) % 65521;
        }
        Assert.Equal((uint)((b << 16) | a), TransportChecksum.Adler32(1, large));
    }
}
