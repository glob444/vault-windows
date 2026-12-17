using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using static Vault.Core.Tests.TransportTesting;

namespace Vault.Core.Tests;

/// <summary>
/// The engine's socket tests run one after another and not beside the other test classes: several of them
/// measure a timeout, and one watches the whole process for unobserved task exceptions.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class TransportEngineCollection
{
    public const string Name = "Transport engine";
}

/// <summary>Shared pieces of the two socket test classes.</summary>
public static class TransportScenarios
{
    public static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>A loopback port on which nothing listens.</summary>
    public static int ClosedPort()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.LocalEndPoint!).Port;
    }

    /// <summary>Sends back whatever arrives until the other side closes.</summary>
    public static async Task EchoAsync(Stream stream, CancellationToken token)
    {
        var buffer = new byte[65536];
        while (true)
        {
            var count = await stream.ReadAsync(buffer, token);
            if (count == 0) return;
            await stream.WriteAsync(buffer.AsMemory(0, count), token);
        }
    }

    /// <summary>Waits for a condition that another thread brings about; fails after 15 seconds.</summary>
    public static async Task UntilAsync(Func<bool> condition, string expectation)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15), "Still waiting after 15 seconds: " + expectation);
            await Task.Delay(10);
        }
    }

    /// <summary>
    /// Collects the unobserved task exceptions that the garbage collector finds while <paramref name="work"/>
    /// runs and right after it, and returns those that come from the engine or from a socket.
    /// </summary>
    public static async Task<List<Exception>> UnobservedExceptionsAsync(Func<Task> work)
    {
        Collect();
        var found = new ConcurrentQueue<Exception>();
        void Record(object? sender, UnobservedTaskExceptionEventArgs arguments) => found.Enqueue(arguments.Exception);
        TaskScheduler.UnobservedTaskException += Record;
        try
        {
            await work();
            Collect();
            Collect();
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= Record;
        }
        return [.. found.Where(error =>
        {
            var text = error.ToString();
            return text.Contains("Vault.Core.Transport", StringComparison.Ordinal) || text.Contains("Vault.Core.Managed", StringComparison.Ordinal) ||
                   text.Contains("System.Net", StringComparison.Ordinal);
        })];
    }

    private static void Collect()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }
}

/// <summary>
/// <see cref="IVaultTransfer"/> against the Python fixture's proxies and against in-process servers that answer
/// with exactly the bytes a test needs.
/// </summary>
[Collection(TransportEngineCollection.Name)]
public sealed class TransportTransferTests(TransportFixture fixture, TransportCertificates certificates)
    : IClassFixture<TransportFixture>, IClassFixture<TransportCertificates>
{
    private const int BodyLimit = 8 * 1024 * 1024;
    private const string FixtureHost = "vault-proxy-test.invalid";
    private const string Destination = "https://transport-test.invalid";
    private const string Established = "HTTP/1.1 200 Connection established\r\n\r\n";
    private const string DefaultRequestHeaders = "Accept: */*\r\nAccept-Encoding: deflate, gzip\r\n";

    private string Authority => certificates.Authority;

    private static string Local(TransportTestServer server, string path = "/") => $"https://127.0.0.1:{server.Port}{path}";

    private Func<Stream, CancellationToken, Task> Serve(byte[] response, List<TransportReceived>? received = null) =>
        Origin(certificates.Server, response, received);

    private Func<Stream, CancellationToken, Task> Serve(string response, List<TransportReceived>? received = null) =>
        Origin(certificates.Server, response, received);

    /// <summary>One request straight to an in-process server that answers with <paramref name="response"/> and closes.</summary>
    private async Task<TransportResult> GetAsync(byte[] response, string method = "GET")
    {
        await using var server = new TransportTestServer(Serve(response));
        var result = await SendAsync(Local(server), method: method, authority: Authority);
        Assert.Equal(1, server.Accepted);
        return result;
    }

    private Task<TransportResult> GetAsync(string response, string method = "GET") => GetAsync(Latin1(response), method);

    private static string Text(JsonObject item, string name) => item[name]!.GetValue<string>();

    private IEnumerable<JsonObject> FixtureRequests(string path) =>
        fixture.Events("request").Where(item => Text(item, "request").Split(' ')[1] == path);

    // ---------------------------------------------------------------------------------------------------------
    // Through the Python fixture's proxies
    // ---------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("http", false)]
    [InlineData("https", false)]
    [InlineData("socks", false)]
    [InlineData("auth", true)]
    [InlineData("socks_auth", true)]
    public async Task ARequestThroughEachKindOfProxyArrivesAndIsAnswered(string kind, bool credentials)
    {
        var path = "/through-" + kind;
        var user = credentials ? TransportFixture.User : "";
        var password = credentials ? TransportFixture.Password : "";
        var result = await SendAsync("https://" + FixtureHost + path, fixture.Proxy(kind), user: user, password: password, authority: fixture.Certificate);

        Assert.Equal(0, result.Code);
        Assert.Equal(200, result.Status);
        Assert.Equal("{\"success\":true,\"conf\":[]}", result.Text);
        const string final = "HTTP/1.1 200 OK\r\nx-eresult: 1\r\nContent-Type: application/json\r\nContent-Length: 26\r\nConnection: close\r\n\r\n";
        var socks = kind.StartsWith("socks", StringComparison.Ordinal);
        Assert.Equal((socks ? "" : Established) + final, result.Headers);

        var request = Assert.Single(FixtureRequests(path));
        Assert.Equal($"GET {path} HTTP/1.1\r\nHost: {FixtureHost}\r\n{DefaultRequestHeaders}\r\n", Text(request, "headers"));
        if (socks)
        {
            var seen = fixture.Events("socks").Last(item => Text(item, "kind") == kind);
            Assert.Equal(FixtureHost, Text(seen, "host"));
            Assert.Equal(443, seen["port"]!.GetValue<int>());
            // The name went to the proxy as a name: this PC did not resolve it.
            Assert.Equal(3, seen["address_type"]!.GetValue<int>());
        }
        else
        {
            var seen = fixture.Events("connect").Last(item => Text(item, "kind") == kind);
            var authorization = Convert.ToBase64String(Bytes(user + ":" + password));
            Assert.Equal($"CONNECT {FixtureHost}:443 HTTP/1.1\r\nHost: {FixtureHost}:443\r\nProxy-Authorization: Basic {authorization}\r\n" +
                         "Proxy-Connection: Keep-Alive\r\n\r\n", Text(seen, "headers"));
        }
        Assert.Empty(fixture.Events("DIRECT_LEAK"));
    }

    [Theory]
    [InlineData("auth", TransportFixture.User, "wrong", 56)]
    [InlineData("auth", "", "", 56)]
    [InlineData("socks_auth", TransportFixture.User, "wrong", 97)]
    [InlineData("socks_auth", "", "", 97)]
    public async Task WrongProxyCredentialsEndTheTransferBeforeAnyRequest(string kind, string user, string password, int code)
    {
        var path = $"/refused-{kind}-{user.Length}";
        var rejected = fixture.Events("auth_rejected").Count();
        var result = await SendAsync("https://" + FixtureHost + path, fixture.Proxy(kind), user: user, password: password, authority: fixture.Certificate);

        Assert.Equal(code, result.Code);
        Assert.Equal(0, result.Status);
        Assert.Empty(result.Body);
        if (kind == "auth")
            Assert.Equal("HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Basic realm=\"fixture\"\r\nContent-Length: 0\r\n\r\n", result.Headers);
        else
        {
            Assert.Equal("", result.Headers);
            _ = await fixture.WaitForEventsAsync("auth_rejected", rejected + 1);
        }
        Assert.Empty(FixtureRequests(path));
    }

    [Fact]
    public async Task AProxyThatRefusesTheTunnelIsAReceiveFailure()
    {
        var result = await SendAsync("https://" + FixtureHost + "/rejected", fixture.Proxy("reject"), authority: fixture.Certificate);

        Assert.Equal(56, result.Code);
        Assert.Equal(0, result.Status);
        Assert.Equal("HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\n\r\n", result.Headers);
        Assert.Empty(result.Body);
        Assert.Empty(FixtureRequests("/rejected"));
    }

    [Fact]
    public async Task AServerThatClosesWithoutAnAnswerIsAnEmptyReply()
    {
        var result = await SendAsync("https://" + FixtureHost + "/drop", fixture.Proxy("http"), authority: fixture.Certificate);

        Assert.Equal(52, result.Code);
        Assert.Equal(0, result.Status);
        Assert.Equal(Established, result.Headers);
        _ = Assert.Single(FixtureRequests("/drop"));
    }

    [Fact]
    public async Task ARedirectIsReturnedAndNotFollowed()
    {
        var result = await SendAsync("https://" + FixtureHost + "/redirect", fixture.Proxy("socks"), authority: fixture.Certificate);

        Assert.Equal(0, result.Code);
        Assert.Equal(302, result.Status);
        Assert.Equal($"HTTP/1.1 302 Found\r\nLocation: https://127.0.0.1:{fixture.Ports["direct"]}/leak\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", result.Headers);
        Assert.Empty(result.Body);
        Assert.Empty(fixture.Events("DIRECT_LEAK"));
    }

    [Fact]
    public async Task ACompressedAnswerIsDecodedAndBoundedAfterDecoding()
    {
        var small = await SendAsync("https://" + FixtureHost + "/gzip", fixture.Proxy("http"), authority: fixture.Certificate);
        Assert.Equal(0, small.Code);
        Assert.Equal(200, small.Status);
        Assert.Equal("{\"success\":true,\"compressed\":true}", small.Text);

        // 8 MiB and one byte once decoded, a few kilobytes on the wire.
        var large = await SendAsync("https://" + FixtureHost + "/gzip-over-limit", fixture.Proxy("http"), authority: fixture.Certificate);
        Assert.Equal(23, large.Code);
        Assert.Equal(0, large.Status);
        Assert.True(large.Body.Length <= BodyLimit);
    }

    [Fact]
    public async Task AHeaderLineLongerThanLibcurlAcceptsEndsTheTransfer()
    {
        var result = await SendAsync("https://" + FixtureHost + "/headers-over-limit", fixture.Proxy("socks"), authority: fixture.Certificate);

        Assert.Equal(100, result.Code);
        Assert.Equal(0, result.Status);
        Assert.Equal("HTTP/1.1 200 OK\r\n", result.Headers);
    }

    [Fact]
    public async Task EveryByteValueOfABodyTravelsBothWaysAndInterimBlocksAreKept()
    {
        var body = Enumerable.Range(0, 256).Select(value => (byte)value).ToArray();
        var result = await SendAsync("https://" + FixtureHost + "/byte-echo", fixture.Proxy("http"), method: "POST", body: body, authority: fixture.Certificate);

        Assert.Equal(0, result.Code);
        Assert.Equal(200, result.Status);
        Assert.Equal(body, result.Body);
        Assert.Equal(Established +
                     "HTTP/1.1 100 Continue\r\nSet-Cookie: interim=discard\r\n\r\n" +
                     "HTTP/1.1 200 OK\r\nSet-Cookie: browserid=fixture-browser; Path=/\r\nSet-Cookie: steamCountry=fixture-country; Path=/\r\n" +
                     "Content-Length: 256\r\nConnection: close\r\n\r\n", result.Headers);
        var request = Assert.Single(FixtureRequests("/byte-echo"));
        Assert.Equal($"POST /byte-echo HTTP/1.1\r\nHost: {FixtureHost}\r\n{DefaultRequestHeaders}Content-Length: 256\r\n" +
                     "Content-Type: application/x-www-form-urlencoded\r\n\r\n", Text(request, "headers"));
    }

    [Fact]
    public async Task ASlowServerRunsIntoTheTimeout()
    {
        var result = await SendAsync("https://" + FixtureHost + "/slow", fixture.Proxy("http"), timeout: 500, authority: fixture.Certificate);

        Assert.Equal(28, result.Code);
        Assert.Equal(0, result.Status);
    }

    [Fact]
    public async Task WithoutTheFixturesAuthorityItsCertificateIsNotTrusted()
    {
        // The system's roots do not know the fixture: the tunnel is opened, the request is never sent.
        var result = await SendAsync("https://" + FixtureHost + "/untrusted", fixture.Proxy("http"));

        Assert.Equal(60, result.Code);
        Assert.Equal(Established, result.Headers);
        Assert.Empty(FixtureRequests("/untrusted"));
    }

    [Fact]
    public async Task AnHttpsProxyIsItselfVerified()
    {
        // The tunnel to the proxy is TLS as well, and its certificate is not in the system's roots either.
        var before = fixture.Events("connect").Count(item => Text(item, "kind") == "https");
        var result = await SendAsync("https://" + FixtureHost + "/untrusted-proxy", fixture.Proxy("https"));

        Assert.Equal(60, result.Code);
        Assert.Equal("", result.Headers);
        Assert.Equal(before, fixture.Events("connect").Count(item => Text(item, "kind") == "https"));
        Assert.Empty(FixtureRequests("/untrusted-proxy"));
    }

    [Fact]
    public async Task AddressesTravelToASocksProxyAsAddresses()
    {
        var four = await SendAsync("https://127.0.0.1/four", fixture.Proxy("socks"), authority: fixture.Certificate);
        Assert.Equal(0, four.Code);
        var seen = fixture.Events("socks").Last();
        Assert.Equal((1, "127.0.0.1", 443), (seen["address_type"]!.GetValue<int>(), Text(seen, "host"), seen["port"]!.GetValue<int>()));
        Assert.Contains("\r\nHost: 127.0.0.1\r\n", Text(Assert.Single(FixtureRequests("/four")), "headers"));

        var six = await SendAsync("https://[::1]:8443/six", fixture.Proxy("socks"), authority: fixture.Certificate);
        Assert.Equal(0, six.Code);
        seen = fixture.Events("socks").Last();
        Assert.Equal((4, "::1", 8443), (seen["address_type"]!.GetValue<int>(), Text(seen, "host"), seen["port"]!.GetValue<int>()));
        Assert.Contains("\r\nHost: [::1]:8443\r\n", Text(Assert.Single(FixtureRequests("/six")), "headers"));
    }

    [Fact]
    public async Task AddressesAndPortsAreWrittenIntoTheTunnelRequestAsLibcurlWritesThem()
    {
        var six = await SendAsync("https://[::1]/tunnel-six", fixture.Proxy("http"), authority: fixture.Certificate);
        Assert.Equal(0, six.Code);
        Assert.StartsWith("CONNECT [::1]:443 HTTP/1.1\r\nHost: [::1]:443\r\n", Text(fixture.Events("connect").Last(), "headers"));

        var port = await SendAsync("https://" + FixtureHost + ":8443/tunnel-port", fixture.Proxy("http"), authority: fixture.Certificate);
        Assert.Equal(0, port.Code);
        Assert.StartsWith($"CONNECT {FixtureHost}:8443 HTTP/1.1\r\nHost: {FixtureHost}:8443\r\n", Text(fixture.Events("connect").Last(), "headers"));
        Assert.Contains($"\r\nHost: {FixtureHost}:8443\r\n", Text(Assert.Single(FixtureRequests("/tunnel-port")), "headers"));
    }

    // ---------------------------------------------------------------------------------------------------------
    // The request on the wire
    // ---------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task ARequestWithoutABodyIsWrittenAsLibcurlWritesIt()
    {
        List<TransportReceived> received = [];
        await using var server = new TransportTestServer(Serve(Ok("fine"), received));
        var result = await SendAsync(Local(server, "/a/./b/../c?x=1&y=%20#fragment"), headers: "X-One: 1\nX-Two: two", authority: Authority);

        Assert.Equal(0, result.Code);
        Assert.Equal(200, result.Status);
        Assert.Equal("fine", result.Text);
        Assert.Equal("HTTP/1.1 200 OK\r\nContent-Length: 4\r\n\r\n", result.Headers);
        var request = Assert.Single(received);
        Assert.Equal($"GET /a/c?x=1&y=%20 HTTP/1.1\r\nHost: 127.0.0.1:{server.Port}\r\n{DefaultRequestHeaders}X-One: 1\r\nX-Two: two\r\n\r\n", request.Head);
        Assert.Empty(request.Body);
    }

    [Theory]
    [InlineData("POST", "a=1&b=2")]
    [InlineData("PUT", "")]
    [InlineData("DELETE", "x")]
    public async Task ARequestWithABodyAnnouncesItsLengthAndType(string method, string body)
    {
        List<TransportReceived> received = [];
        await using var server = new TransportTestServer(Serve(Ok("stored"), received));
        var result = await SendAsync(Local(server, "/form"), method: method, body: Bytes(body), authority: Authority);

        Assert.Equal(0, result.Code);
        var request = Assert.Single(received);
        Assert.Equal($"{method} /form HTTP/1.1\r\nHost: 127.0.0.1:{server.Port}\r\n{DefaultRequestHeaders}Content-Length: {body.Length}\r\n" +
                     "Content-Type: application/x-www-form-urlencoded\r\n\r\n", request.Head);
        Assert.Equal(body, request.Text);
    }

    [Fact]
    public async Task AMethodWithoutABodyAnnouncesNone()
    {
        List<TransportReceived> received = [];
        await using var server = new TransportTestServer(Serve(Ok("fine"), received));
        var result = await SendAsync(Local(server), method: "POST", authority: Authority);

        Assert.Equal(0, result.Code);
        Assert.Equal($"POST / HTTP/1.1\r\nHost: 127.0.0.1:{server.Port}\r\n{DefaultRequestHeaders}\r\n", Assert.Single(received).Head);
    }

    [Fact]
    public async Task CustomHeadersReplaceRemoveAndAddAsInLibcurl()
    {
        List<TransportReceived> received = [];
        await using var server = new TransportTestServer(Serve(Ok("fine"), received));
        // A custom Host takes the place of the engine's; "Accept:" removes the engine's Accept; "X-Empty;" asks
        // for a header without a value; a header with a blank value and a line without a colon are not sent.
        const string headers = "Host: other.example\nAccept:\nAccept-Encoding: identity\nX-Empty;\nContent-Type: application/json\n" +
                               "X-Blank:   \n\nNoColonHere\nUser-Agent: Vault/1\n";
        var result = await SendAsync(Local(server, "/p"), method: "POST", headers: headers, body: Bytes("{}"), authority: Authority);

        Assert.Equal(0, result.Code);
        Assert.Equal("POST /p HTTP/1.1\r\nHost: other.example\r\nAccept-Encoding: identity\r\nX-Empty:\r\nContent-Type: application/json\r\n" +
                     "User-Agent: Vault/1\r\nContent-Length: 2\r\n\r\n", Assert.Single(received).Head);
    }

    [Fact]
    public async Task AnEmptyHostHeaderRemovesTheHostLine()
    {
        List<TransportReceived> received = [];
        await using var server = new TransportTestServer(Serve(Ok("fine"), received));
        var result = await SendAsync(Local(server), headers: "Host:", authority: Authority);

        Assert.Equal(0, result.Code);
        Assert.Equal($"GET / HTTP/1.1\r\n{DefaultRequestHeaders}\r\n", Assert.Single(received).Head);
    }

    [Fact]
    public async Task AnHttpProxyIsAskedForATunnelWithTheCredentialsAsGiven()
    {
        List<string> tunnels = [];
        List<TransportReceived> received = [];
        const string reply = "HTTP/1.1 200 OK\r\nVia: test\r\nContent-Length: 5\r\n\r\n";
        await using var proxy = new TransportTestServer(HttpProxy(reply, Serve(Ok("inside"), received), tunnels));
        // Percent signs are not decoded for an HTTP proxy.
        var result = await SendAsync(Destination + ":8443/x", $"http://127.0.0.1:{proxy.Port}", user: "us%65r name", password: "p%40ss:word", authority: Authority);

        Assert.Equal(0, result.Code);
        Assert.Equal(200, result.Status);
        Assert.Equal("inside", result.Text);
        // The reply's own headers come first; a Content-Length in a 2xx reply to CONNECT means nothing.
        Assert.Equal(reply + "HTTP/1.1 200 OK\r\nContent-Length: 6\r\n\r\n", result.Headers);
        Assert.Equal("CONNECT transport-test.invalid:8443 HTTP/1.1\r\nHost: transport-test.invalid:8443\r\nProxy-Authorization: Basic " +
                     Convert.ToBase64String(Bytes("us%65r name:p%40ss:word")) + "\r\nProxy-Connection: Keep-Alive\r\n\r\n", Assert.Single(tunnels));
        Assert.Equal($"GET /x HTTP/1.1\r\nHost: transport-test.invalid:8443\r\n{DefaultRequestHeaders}\r\n", Assert.Single(received).Head);
    }

    [Fact]
    public async Task ATunnelReplyThatArrivesByteByByteIsReadWhole()
    {
        const string reply = "HTTP/1.1 200 Connection established\r\nProxy-Agent: slow\r\n\r\n";
        var origin = Serve(Ok("inside"));
        await using var proxy = new TransportTestServer(async (stream, token) =>
        {
            _ = await ReadHeadAsync(stream, token);
            foreach (var value in Latin1(reply)) await stream.WriteAsync(new[] { value }, token);
            await origin(stream, token);
        });
        var result = await SendAsync(Destination + "/", $"http://127.0.0.1:{proxy.Port}", authority: Authority);

        Assert.Equal(0, result.Code);
        Assert.Equal("inside", result.Text);
        Assert.Equal(reply + "HTTP/1.1 200 OK\r\nContent-Length: 6\r\n\r\n", result.Headers);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASocksProxyIsGivenTheNameAndPercentDecodedCredentials(bool authenticate)
    {
        List<SocksRequest> requests = [];
        List<TransportReceived> received = [];
        await using var proxy = new TransportTestServer(SocksProxy(Serve(Ok("inside"), received), requests, authenticate));
        var result = await SendAsync(Destination + "/s", $"socks5h://127.0.0.1:{proxy.Port}", user: "us%65r", password: "p%40ss", authority: Authority);

        Assert.Equal(0, result.Code);
        Assert.Equal("inside", result.Text);
        Assert.Equal("HTTP/1.1 200 OK\r\nContent-Length: 6\r\n\r\n", result.Headers);
        var request = Assert.Single(requests);
        // "No authentication" and "user name and password" are offered, in that order.
        Assert.Equal(new byte[] { 0, 2 }, request.Methods);
        Assert.Equal(authenticate ? "user" : null, request.User);
        Assert.Equal(authenticate ? "p@ss" : null, request.Password);
        Assert.Equal((3, "transport-test.invalid", 443), ((int)request.AddressType, request.Host, request.Port));
        Assert.Equal($"GET /s HTTP/1.1\r\nHost: transport-test.invalid\r\n{DefaultRequestHeaders}\r\n", Assert.Single(received).Head);
    }

    [Fact]
    public async Task ASocksProxyThatAsksForCredentialsGetsEmptyOnesWhenThereAreNone()
    {
        List<SocksRequest> requests = [];
        await using var proxy = new TransportTestServer(SocksProxy(Serve(Ok("inside")), requests, authenticate: true));
        var result = await SendAsync(Destination + "/", $"socks5h://127.0.0.1:{proxy.Port}", authority: Authority);

        Assert.Equal(0, result.Code);
        Assert.Equal(("", ""), (Assert.Single(requests).User, requests[0].Password));
    }

    [Theory]
    [InlineData(4)]
    [InlineData(3)]
    public async Task ASocksReplyWithALongerBoundAddressIsReadToItsEnd(int addressType)
    {
        byte[] reply = addressType == 4
            ? [5, 0, 0, 4, .. new byte[16], 0x1F, 0x90]
            : [5, 0, 0, 3, 11, .. "bound.proxy"u8, 0x1F, 0x90];
        await using var proxy = new TransportTestServer(SocksProxy(Serve(Ok("inside")), reply: reply));
        var result = await SendAsync(Destination + "/", $"socks5h://127.0.0.1:{proxy.Port}", authority: Authority);

        Assert.Equal(0, result.Code);
        Assert.Equal("inside", result.Text);
    }

    [Theory]
    [InlineData("https://127.0.0.1")]
    [InlineData("https://localhost")]
    public async Task AnHttpsProxyCarriesTheTunnelInsideItsOwnTls(string proxyHost)
    {
        List<string> tunnels = [];
        await using var proxy = new TransportTestServer(Tls(certificates.Server, HttpProxy(Established, Serve(Ok("inside")), tunnels)));
        var result = await SendAsync(Destination + "/", $"{proxyHost}:{proxy.Port}", authority: Authority);

        Assert.Equal(0, result.Code);
        Assert.Equal("inside", result.Text);
        Assert.Equal(Established + "HTTP/1.1 200 OK\r\nContent-Length: 6\r\n\r\n", result.Headers);
        Assert.StartsWith("CONNECT transport-test.invalid:443 HTTP/1.1\r\n", Assert.Single(tunnels));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnHttpsProxyWithACertificateThatDoesNotVerifyIsNeverAskedForATunnel(bool wrongName)
    {
        List<string> tunnels = [];
        var certificate = wrongName ? certificates.WrongName : certificates.Untrusted;
        await using var proxy = new TransportTestServer(Tls(certificate, HttpProxy(Established, Serve(Ok("inside")), tunnels)));
        var result = await SendAsync(Destination + "/", $"https://127.0.0.1:{proxy.Port}", user: "user", password: "secret", authority: Authority);

        Assert.Equal(60, result.Code);
        Assert.Equal("", result.Headers);
        Assert.Empty(tunnels);
    }

    // ---------------------------------------------------------------------------------------------------------
    // Replies
    // ---------------------------------------------------------------------------------------------------------

    private sealed record Reply(string Head, string Rest, int Status, string Body);

    private static readonly Dictionary<string, Reply> GoodReplies = new()
    {
        ["a counted body"] = new("HTTP/1.1 200 OK\r\nContent-Length: 5\r\n\r\n", "hello", 200, "hello"),
        ["bytes after a counted body are not read"] = new("HTTP/1.1 200 OK\r\nContent-Length: 5\r\n\r\n", "hello and more", 200, "hello"),
        ["an empty counted body"] = new("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n", "", 200, ""),
        ["a length with blanks and leading zeros"] = new("HTTP/1.1 200 OK\r\nContent-Length:   0005  \r\n\r\n", "hello", 200, "hello"),
        ["the same length twice"] = new("HTTP/1.1 200 OK\r\nContent-Length: 5\r\nContent-Length: 5\r\n\r\n", "hello", 200, "hello"),
        ["a length beyond 64 bits reads until the close"] = new("HTTP/1.1 200 OK\r\nContent-Length: 99999999999999999999999\r\n\r\n", "all of it", 200, "all of it"),
        ["HTTP/1.0 until the close"] = new("HTTP/1.0 200 OK\r\nX-Kind: old\r\n\r\n", "until the close", 200, "until the close"),
        ["HTTP/1.1 without a length until the close"] = new("HTTP/1.1 200 OK\r\nConnection: close\r\n\r\n", "until the close", 200, "until the close"),
        ["bare line feeds"] = new("HTTP/1.1 200 OK\nContent-Length: 2\n\n", "ok", 200, "ok"),
        ["a status line without a reason"] = new("HTTP/1.1 200\r\nContent-Length: 2\r\n\r\n", "ok", 200, "ok"),
        ["a folded header line"] = new("HTTP/1.1 200 OK\r\nX-Long: one\r\n two\r\n\tthree\r\nContent-Length: 2\r\n\r\n", "ok", 200, "ok"),
        ["an error status is an answer"] = new("HTTP/1.1 404 Not Found\r\nContent-Length: 9\r\n\r\n", "not found", 404, "not found"),
        ["a server error is an answer"] = new("HTTP/1.1 503 Service Unavailable\r\nRetry-After: 5\r\nContent-Length: 0\r\n\r\n", "", 503, ""),
        ["chunks"] = new("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n", "5\r\nhello\r\n6;name=value\r\n world\r\n0\r\n\r\n", 200, "hello world"),
        ["chunks with upper-case sizes and bare line feeds"] = new("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n", "A\n0123456789\n0\n\n", 200, "0123456789"),
        ["chunks win over a length"] = new("HTTP/1.1 200 OK\r\nContent-Length: 3\r\nTransfer-Encoding: chunked\r\n\r\n", "5\r\nhello\r\n0\r\n\r\n", 200, "hello"),
        ["chunked named twice"] = new("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nTransfer-Encoding: chunked\r\n\r\n", "2\r\nok\r\n0\r\n\r\n", 200, "ok"),
        ["identity transfer coding"] = new("HTTP/1.1 200 OK\r\nTransfer-Encoding: identity\r\nContent-Length: 2\r\n\r\n", "ok", 200, "ok"),
        ["identity content coding"] = new("HTTP/1.1 200 OK\r\nContent-Encoding: identity\r\nContent-Length: 2\r\n\r\n", "ok", 200, "ok"),
        ["an unknown content coding without a body"] = new("HTTP/1.1 200 OK\r\nContent-Encoding: br\r\nContent-Length: 0\r\n\r\n", "", 200, ""),
        ["204 has no body"] = new("HTTP/1.1 204 No Content\r\nContent-Length: 5\r\n\r\n", "", 204, ""),
        ["304 has no body"] = new("HTTP/1.1 304 Not Modified\r\nContent-Length: 5\r\nETag: \"x\"\r\n\r\n", "", 304, ""),
        ["interim blocks before the answer"] = new("HTTP/1.1 103 Early Hints\r\nLink: </a>\r\n\r\nHTTP/1.1 100 Continue\r\n\r\nHTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\n", "ok", 200, "ok"),
    };

    public static IEnumerable<object[]> GoodReplyNames => GoodReplies.Keys.Select(name => new object[] { name });

    [Theory]
    [MemberData(nameof(GoodReplyNames))]
    public async Task AWellFormedReplyIsRead(string name)
    {
        var reply = GoodReplies[name];
        var result = await GetAsync(reply.Head + reply.Rest);

        Assert.Equal(0, result.Code);
        Assert.Equal(reply.Status, result.Status);
        Assert.Equal(reply.Body, result.Text);
        // Every header block exactly as it came, and nothing of the body.
        Assert.Equal(reply.Head, result.Headers);
    }

    private sealed record BadReply(string Response, int Code, string Body = "");

    private static readonly Dictionary<string, BadReply> BadReplies = new()
    {
        ["not HTTP at all"] = new("HELLO THERE\r\n\r\n", 1),
        ["a lower-case protocol name"] = new("http/1.1 200 OK\r\nContent-Length: 0\r\n\r\n", 1),
        ["HTTP/2 on an HTTP/1.1 connection"] = new("HTTP/2 200\r\nContent-Length: 0\r\n\r\n", 1),
        ["a status of two digits"] = new("HTTP/1.1 20 OK\r\nContent-Length: 0\r\n\r\n", 1),
        ["a status of four digits"] = new("HTTP/1.1 2000 OK\r\nContent-Length: 0\r\n\r\n", 1),
        ["a status that is not a number"] = new("HTTP/1.1 abc OK\r\nContent-Length: 0\r\n\r\n", 1),
        ["two blanks before the status"] = new("HTTP/1.1  200 OK\r\nContent-Length: 0\r\n\r\n", 1),
        ["a header line without a colon"] = new("HTTP/1.1 200 OK\r\nNoColonHere\r\nContent-Length: 0\r\n\r\n", 8),
        ["a continuation line right after the status line"] = new("HTTP/1.1 200 OK\r\n continued\r\nContent-Length: 0\r\n\r\n", 8),
        ["a line that starts with a carriage return but is not empty"] = new("HTTP/1.1 200 OK\r\nX: 1\r\n\rjunk\r\n\r\n", 8),
        ["a length that is not a number"] = new("HTTP/1.1 200 OK\r\nContent-Length: abc\r\n\r\nabc", 8),
        ["a length followed by words"] = new("HTTP/1.1 200 OK\r\nContent-Length: 5 apples\r\n\r\nhello", 8),
        ["a negative length"] = new("HTTP/1.1 200 OK\r\nContent-Length: -5\r\n\r\nhello", 8),
        ["a length with a plus sign"] = new("HTTP/1.1 200 OK\r\nContent-Length: +5\r\n\r\nhello", 8),
        ["a length without a value"] = new("HTTP/1.1 200 OK\r\nContent-Length:\r\n\r\nhello", 8),
        ["two different lengths"] = new("HTTP/1.1 200 OK\r\nContent-Length: 5\r\nContent-Length: 6\r\n\r\nhello!", 8),
        ["a protocol switch nobody asked for"] = new("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\n\r\n", 8),
        ["something else after an interim block"] = new("HTTP/1.1 100 Continue\r\n\r\nGARBAGE\r\n\r\n", 8),
        ["a transfer coding that was not asked for"] = new("HTTP/1.1 200 OK\r\nTransfer-Encoding: gzip\r\n\r\nxx", 61),
        ["a transfer coding after chunked"] = new("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked, gzip\r\n\r\n0\r\n\r\n", 61),
        ["a transfer coding before chunked"] = new("HTTP/1.1 200 OK\r\nTransfer-Encoding: gzip, chunked\r\n\r\n0\r\n\r\n", 61),
        ["an unknown content coding with a body"] = new("HTTP/1.1 200 OK\r\nContent-Encoding: br\r\nContent-Length: 2\r\n\r\nxx", 61),
        ["five content codings"] = new("HTTP/1.1 200 OK\r\nContent-Encoding: gzip, gzip, gzip, gzip, gzip\r\nContent-Length: 0\r\n\r\n", 61),
        ["a compressed body that is not compressed"] = new("HTTP/1.1 200 OK\r\nContent-Encoding: gzip\r\nContent-Length: 10\r\n\r\n0123456789", 61),
        ["a chunk size that is not hexadecimal"] = new("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\nZZ\r\nhello\r\n0\r\n\r\n", 56),
        ["a chunk size of seventeen digits"] = new("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n00000000000000005\r\nhello\r\n0\r\n\r\n", 56),
        ["a chunk that is longer than its size"] = new("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n5\r\nhelloXX\r\n0\r\n\r\n", 56, "hello"),
        ["no reply"] = new("", 52),
        ["half a status line"] = new("HTTP/1.1 2", 52),
        ["only an interim block"] = new("HTTP/1.1 100 Continue\r\n\r\n", 52),
        ["headers that are cut off"] = new("HTTP/1.1 200 OK\r\nContent-Le", 56),
        ["headers without their empty line"] = new("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n", 56),
        ["a counted body that is cut off"] = new("HTTP/1.1 200 OK\r\nContent-Length: 10\r\n\r\nfour", 18, "four"),
        ["a chunk that is cut off"] = new("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n5\r\nhel", 18, "hel"),
        ["chunks without the last chunk"] = new("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n5\r\nhello\r\n", 18, "hello"),
        ["a last chunk without its empty line"] = new("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n5\r\nhello\r\n0\r\n", 18, "hello"),
    };

    public static IEnumerable<object[]> BadReplyNames => BadReplies.Keys.Select(name => new object[] { name });

    [Theory]
    [MemberData(nameof(BadReplyNames))]
    public async Task AMalformedOrCutOffReplyIsRefusedNotGuessedAt(string name)
    {
        var reply = BadReplies[name];
        var result = await GetAsync(reply.Response);

        Assert.Equal(reply.Code, result.Code);
        // The status is only ever that of a complete, well-formed answer.
        Assert.Equal(0, result.Status);
        Assert.Equal(reply.Body, result.Text);
    }

    [Fact]
    public async Task ANulByteInAHeaderIsRefused()
    {
        Assert.Equal(8, (await GetAsync("HTTP/1.1 200 OK\r\nX-Odd: a\0b\r\nContent-Length: 0\r\n\r\n")).Code);
        Assert.Equal(8, (await GetAsync("HTTP/1.1 200 O\0K\r\nContent-Length: 0\r\n\r\n")).Code);
    }

    [Fact]
    public async Task TheAnswerToHeadHasNoBody()
    {
        var result = await GetAsync("HTTP/1.1 200 OK\r\nContent-Length: 10\r\nContent-Encoding: gzip\r\n\r\n", method: "HEAD");

        Assert.Equal(0, result.Code);
        Assert.Equal(200, result.Status);
        Assert.Empty(result.Body);
        Assert.Equal("HTTP/1.1 200 OK\r\nContent-Length: 10\r\nContent-Encoding: gzip\r\n\r\n", result.Headers);
    }

    [Fact]
    public async Task TrailersOfAChunkedBodyJoinTheHeaders()
    {
        const string head = "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nTrailer: X-Sum, X-Other\r\n\r\n";
        var result = await GetAsync(head + "4\r\nWiki\r\n5\r\npedia\r\n0\r\nX-Sum: 9\r\nX-Other: two\r\n\r\n");

        Assert.Equal(0, result.Code);
        Assert.Equal(200, result.Status);
        Assert.Equal("Wikipedia", result.Text);
        Assert.Equal(head + "X-Sum: 9\r\nX-Other: two\r\n", result.Headers);
    }

    [Fact]
    public async Task ATrailerLineLongerThanLibcurlAcceptsEndsTheTransfer()
    {
        var result = await GetAsync("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n2\r\nok\r\n0\r\nX-Long: " + new string('x', 4100) + "\r\n\r\n");

        Assert.Equal(100, result.Code);
        Assert.Equal("ok", result.Text);
    }

    [Fact]
    public async Task AReplyThatArrivesByteByByteIsReadWhole()
    {
        const string head = "HTTP/1.1 100 Continue\r\n\r\nHTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nX-A: 1\r\n folded\r\n\r\n";
        const string rest = "4\r\nWiki\r\n5;x=y\r\npedia\r\n0\r\nX-T: t\r\n\r\n";
        // Every byte is its own TLS record, so every line of the reply is split across reads.
        await using var server = new TransportTestServer(Origin(certificates.Server, async (tls, _, token) =>
        {
            foreach (var value in Latin1(head + rest)) await tls.WriteAsync(new[] { value }, token);
        }));
        var result = await SendAsync(Local(server), authority: Authority);

        Assert.Equal(0, result.Code);
        Assert.Equal(200, result.Status);
        Assert.Equal("Wikipedia", result.Text);
        Assert.Equal(head + "X-T: t\r\n", result.Headers);
    }

    // ---------------------------------------------------------------------------------------------------------
    // Limits
    // ---------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("counted", 0, 0)]
    [InlineData("counted", 1, 23)]
    [InlineData("chunked", 0, 0)]
    [InlineData("chunked", 1, 23)]
    [InlineData("until the close", 0, 0)]
    [InlineData("until the close", 1, 23)]
    public async Task ABodyMayBeEightMebibytesAndNotOneByteMore(string framing, int excess, int code)
    {
        var body = new byte[BodyLimit + excess];
        new Random(excess + 3).NextBytes(body);
        byte[] response = framing switch
        {
            "counted" => Ok(body),
            "chunked" => [.. Latin1("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n" + body.Length.ToString("x") + "\r\n"), .. body, .. Latin1("\r\n0\r\n\r\n")],
            _ => [.. Latin1("HTTP/1.1 200 OK\r\n\r\n"), .. body],
        };
        var result = await GetAsync(response);

        Assert.Equal(code, result.Code);
        if (code == 0)
        {
            Assert.Equal(200, result.Status);
            Assert.True(body.AsSpan().SequenceEqual(result.Body), "The body differs from what the server sent.");
        }
        else
        {
            Assert.Equal(0, result.Status);
            // What does not fit is refused whole; nothing beyond the limit is kept.
            Assert.True(result.Body.Length <= BodyLimit);
            Assert.True(body.AsSpan(0, result.Body.Length).SequenceEqual(result.Body), "The kept part of the body differs from what the server sent.");
        }
    }

    private static string HeadOfSize(int size)
    {
        // Two padding lines, each well below the limit for a single line.
        const string start = "HTTP/1.1 200 OK\r\n", end = "Content-Length: 0\r\n\r\n";
        var padding = size - start.Length - end.Length - 2 * "X-A: \r\n".Length;
        var head = start + "X-A: " + new string('a', padding / 2) + "\r\nX-B: " + new string('b', padding - padding / 2) + "\r\n" + end;
        Assert.Equal(size, head.Length);
        return head;
    }

    [Fact]
    public async Task HeadersMayBe128KibibytesAndNotOneByteMore()
    {
        var fits = HeadOfSize(128 * 1024);
        var result = await GetAsync(fits);
        Assert.Equal(0, result.Code);
        Assert.Equal(200, result.Status);
        Assert.Equal(fits, result.Headers);

        result = await GetAsync(HeadOfSize(128 * 1024 + 1));
        Assert.Equal(23, result.Code);
        Assert.Equal(0, result.Status);
        Assert.True(result.Headers.Length <= 128 * 1024);
    }

    [Fact]
    public async Task TheHeadersOfEveryBlockCountTowardsTheLimit()
    {
        // A tunnel reply, an interim block and the answer, 60 KiB each: together they do not fit.
        var padding = string.Concat(Enumerable.Repeat("X-P: " + new string('p', 10 * 1024 - 7) + "\r\n", 6));
        var tunnel = "HTTP/1.1 200 OK\r\n" + padding + "\r\n";
        var interim = "HTTP/1.1 100 Continue\r\n" + padding + "\r\n";
        await using var proxy = new TransportTestServer(HttpProxy(tunnel, Serve(interim + "HTTP/1.1 200 OK\r\n" + padding + "Content-Length: 0\r\n\r\n")));
        var result = await SendAsync(Destination + "/", $"http://127.0.0.1:{proxy.Port}", authority: Authority);

        Assert.Equal(23, result.Code);
        Assert.Equal(0, result.Status);
        // The first two blocks fitted and were kept.
        Assert.StartsWith(tunnel + interim + "HTTP/1.1 200 OK\r\n", result.Headers);

        // Two such blocks fit.
        await using var direct = new TransportTestServer(Serve(interim + "HTTP/1.1 200 OK\r\n" + padding + "Content-Length: 0\r\n\r\n"));
        result = await SendAsync(Local(direct), authority: Authority);
        Assert.Equal(0, result.Code);
        Assert.Equal(interim + "HTTP/1.1 200 OK\r\n" + padding + "Content-Length: 0\r\n\r\n", result.Headers);
    }

    [Fact]
    public async Task OneHeaderLineMayBeAsLongAsLibcurlAcceptsAndNotOneByteMore()
    {
        // libcurl holds a line, with its line end, in 102399 bytes.
        string Head(int line) => "HTTP/1.1 200 OK\r\nX-L: " + new string('l', line - "X-L: \r\n".Length) + "\r\nContent-Length: 0\r\n\r\n";
        var result = await GetAsync(Head(102399));
        Assert.Equal(0, result.Code);
        Assert.Equal(Head(102399), result.Headers);

        result = await GetAsync(Head(102400));
        Assert.Equal(100, result.Code);
        Assert.Equal("HTTP/1.1 200 OK\r\n", result.Headers);
    }

    // ---------------------------------------------------------------------------------------------------------
    // Compressed bodies
    // ---------------------------------------------------------------------------------------------------------

    private static byte[] Compress(Func<Stream, Stream> wrap, byte[] plain)
    {
        using var packed = new MemoryStream();
        using (var stream = wrap(packed)) stream.Write(plain);
        return packed.ToArray();
    }

    private static byte[] Gzip(byte[] plain) => Compress(stream => new GZipStream(stream, CompressionLevel.Optimal, leaveOpen: true), plain);
    private static byte[] Zlib(byte[] plain) => Compress(stream => new ZLibStream(stream, CompressionLevel.Optimal, leaveOpen: true), plain);
    private static byte[] Deflate(byte[] plain) => Compress(stream => new DeflateStream(stream, CompressionLevel.Optimal, leaveOpen: true), plain);

    private static byte[] Sample()
    {
        // Compressible, but not trivially: words in a pseudo-random order.
        var random = new Random(17);
        string[] words = ["vault", "proxy", "account", "steam", "confirm", "token", "0123456789", "\r\n", "{\"success\":true}", " "];
        var text = new System.Text.StringBuilder();
        while (text.Length < 300_000) _ = text.Append(words[random.Next(words.Length)]);
        return Bytes(text.ToString());
    }

    [Theory]
    [InlineData("gzip", "gzip")]
    [InlineData("x-gzip", "gzip")]
    [InlineData("GZIP", "gzip")]
    [InlineData("deflate", "zlib")]
    [InlineData("deflate", "raw")]
    [InlineData("gzip", "zlib")]
    [InlineData("deflate, gzip", "both")]
    [InlineData("identity, gzip", "gzip")]
    public async Task ACompressedBodyIsDecoded(string coding, string format)
    {
        var plain = Sample();
        var packed = format switch
        {
            "gzip" => Gzip(plain),
            "zlib" => Zlib(plain),
            "raw" => Deflate(plain),
            _ => Gzip(Zlib(plain)), // Coded with deflate first and gzip second.
        };
        var result = await GetAsync(Ok(packed, "Content-Encoding: " + coding + "\r\n"));

        Assert.Equal(0, result.Code);
        Assert.Equal(200, result.Status);
        Assert.True(plain.AsSpan().SequenceEqual(result.Body), "The decoded body differs from the original.");
    }

    [Fact]
    public async Task ACompressedBodyInChunksIsDecoded()
    {
        var plain = Sample();
        var packed = Gzip(plain);
        var response = new MemoryStream();
        response.Write(Latin1("HTTP/1.1 200 OK\r\nContent-Encoding: gzip\r\nTransfer-Encoding: chunked\r\n\r\n"));
        for (var offset = 0; offset < packed.Length; offset += 1000)
        {
            var piece = Math.Min(1000, packed.Length - offset);
            response.Write(Latin1(piece.ToString("x") + "\r\n"));
            response.Write(packed, offset, piece);
            response.Write(Latin1("\r\n"));
        }
        response.Write(Latin1("0\r\n\r\n"));
        var result = await GetAsync(response.ToArray());

        Assert.Equal(0, result.Code);
        Assert.True(plain.AsSpan().SequenceEqual(result.Body), "The decoded body differs from the original.");
    }

    [Fact]
    public async Task ACompressedBodyWithAWrongChecksumIsRefused()
    {
        var packed = Gzip(Sample());
        packed[^8] ^= 0x01; // The CRC-32 of the gzip trailer.
        var result = await GetAsync(Ok(packed, "Content-Encoding: gzip\r\n"));

        Assert.Equal(61, result.Code);
        Assert.Equal(0, result.Status);
    }

    [Fact]
    public async Task DataAfterTheEndOfACompressedBodyIsRefused()
    {
        byte[] packed = [.. Gzip(Bytes("complete")), .. Bytes("and then some")];
        var result = await GetAsync(Ok(packed, "Content-Encoding: gzip\r\n"));

        Assert.Equal(23, result.Code);
        Assert.Equal("complete", result.Text);
    }

    [Fact]
    public async Task ACompressedBodyThatStopsEarlyIsWhatLibcurlAcceptsToo()
    {
        // zlib reports nothing when its input simply ends, and neither does libcurl.
        var plain = Sample();
        var packed = Gzip(plain);
        var result = await GetAsync(Ok(packed[..(packed.Length / 2)], "Content-Encoding: gzip\r\n"));

        Assert.Equal(0, result.Code);
        Assert.True(result.Body.Length < plain.Length);
        Assert.True(plain.AsSpan(0, result.Body.Length).SequenceEqual(result.Body), "The decoded part differs from the original.");
    }

    // ---------------------------------------------------------------------------------------------------------
    // Expect: 100-continue
    // ---------------------------------------------------------------------------------------------------------

    private static byte[] LargeBody(int size = 1024 * 1024 + 1)
    {
        var body = new byte[size];
        new Random(size).NextBytes(body);
        return body;
    }

    [Fact]
    public async Task ABodyOverOneMebibyteWaitsForTheServersGoAhead()
    {
        var body = LargeBody();
        string? head = null;
        byte[]? stored = null;
        await using var server = new TransportTestServer(Tls(certificates.Server, async (tls, token) =>
        {
            head = await ReadHeadAsync(tls, token);
            await tls.WriteAsync(Latin1("HTTP/1.1 100 Continue\r\n\r\n"), token);
            stored = await ReadExactAsync(tls, body.Length, token);
            await tls.WriteAsync(Ok("stored"), token);
        }));
        var result = await SendAsync(Local(server, "/upload"), method: "POST", body: body, authority: Authority);

        Assert.Equal(0, result.Code);
        Assert.Equal(200, result.Status);
        Assert.Equal("stored", result.Text);
        Assert.Equal("HTTP/1.1 100 Continue\r\n\r\nHTTP/1.1 200 OK\r\nContent-Length: 6\r\n\r\n", result.Headers);
        Assert.Equal($"POST /upload HTTP/1.1\r\nHost: 127.0.0.1:{server.Port}\r\n{DefaultRequestHeaders}Content-Length: 1048577\r\n" +
                     "Content-Type: application/x-www-form-urlencoded\r\nExpect: 100-continue\r\n\r\n", head);
        Assert.True(body.AsSpan().SequenceEqual(stored), "The server received a different body.");
    }

    [Fact]
    public async Task ABodyOfExactlyOneMebibyteIsSentWithoutAsking()
    {
        var body = LargeBody(1024 * 1024);
        List<TransportReceived> received = [];
        await using var server = new TransportTestServer(Serve(Ok("stored"), received));
        var result = await SendAsync(Local(server), method: "POST", body: body, authority: Authority);

        Assert.Equal(0, result.Code);
        var request = Assert.Single(received);
        Assert.DoesNotContain("Expect", request.Head, StringComparison.OrdinalIgnoreCase);
        Assert.True(body.AsSpan().SequenceEqual(request.Body), "The server received a different body.");
    }

    [Fact]
    public async Task WithoutAGoAheadTheBodyFollowsAfterOneSecond()
    {
        var body = LargeBody();
        List<TransportReceived> received = [];
        // This server says nothing until it has the whole request.
        await using var server = new TransportTestServer(Serve(Ok("stored"), received));
        var watch = Stopwatch.StartNew();
        var result = await SendAsync(Local(server), method: "POST", body: body, authority: Authority);

        Assert.Equal(0, result.Code);
        Assert.Equal("stored", result.Text);
        Assert.True(watch.ElapsedMilliseconds >= 900, $"The body was sent after {watch.ElapsedMilliseconds} ms, before libcurl's one second.");
        Assert.True(body.AsSpan().SequenceEqual(Assert.Single(received).Body), "The server received a different body.");
    }

    [Fact]
    public async Task AnAnswerInsteadOfAGoAheadStandsAndTheBodyIsNotSent()
    {
        long extra = -1;
        await using var server = new TransportTestServer(Tls(certificates.Server, async (tls, token) =>
        {
            _ = await ReadHeadAsync(tls, token);
            await tls.WriteAsync(Latin1("HTTP/1.1 401 Unauthorized\r\nContent-Length: 6\r\n\r\ndenied"), token);
            extra = (await ReadToEndAsync(tls)).LongLength;
        }));
        var result = await SendAsync(Local(server), method: "POST", body: LargeBody(), authority: Authority);

        Assert.Equal(0, result.Code);
        Assert.Equal(401, result.Status);
        Assert.Equal("denied", result.Text);
        await server.WhenIdleAsync();
        Assert.Equal(0, extra);
    }

    [Fact]
    public async Task AnExpectationTheServerRefusesIsRetriedOnceWithoutIt()
    {
        var body = LargeBody();
        var heads = new ConcurrentQueue<string>();
        byte[]? stored = null;
        await using var server = new TransportTestServer(Tls(certificates.Server, async (tls, token) =>
        {
            var head = await ReadHeadAsync(tls, token);
            heads.Enqueue(head);
            if (head.Contains("Expect:", StringComparison.Ordinal))
            {
                await tls.WriteAsync(Latin1("HTTP/1.1 417 Expectation Failed\r\nContent-Length: 0\r\n\r\n"), token);
                await UntilClosedAsync(tls, token);
                return;
            }
            stored = await ReadExactAsync(tls, body.Length, token);
            await tls.WriteAsync(Ok("stored"), token);
        }));
        var result = await SendAsync(Local(server), method: "POST", body: body, authority: Authority);

        Assert.Equal(0, result.Code);
        Assert.Equal(200, result.Status);
        Assert.Equal("stored", result.Text);
        Assert.Equal("HTTP/1.1 417 Expectation Failed\r\nContent-Length: 0\r\n\r\nHTTP/1.1 200 OK\r\nContent-Length: 6\r\n\r\n", result.Headers);
        Assert.Equal(2, server.Accepted);
        Assert.Equal(2, heads.Count);
        Assert.Contains("Expect: 100-continue\r\n", heads.First(), StringComparison.Ordinal);
        Assert.DoesNotContain("Expect", heads.Last(), StringComparison.Ordinal);
        Assert.True(body.AsSpan().SequenceEqual(stored), "The server received a different body.");
    }

    [Fact]
    public async Task ACallersOwnExpectHeaderDecidesWhetherTheBodyWaits()
    {
        // Asked for with a small body: the engine waits for the go-ahead.
        string? head = null;
        await using var asking = new TransportTestServer(Tls(certificates.Server, async (tls, token) =>
        {
            head = await ReadHeadAsync(tls, token);
            await tls.WriteAsync(Latin1("HTTP/1.1 100 Continue\r\n\r\n"), token);
            _ = await ReadExactAsync(tls, 4, token);
            await tls.WriteAsync(Ok("stored"), token);
        }));
        var result = await SendAsync(Local(asking), method: "POST", headers: "Expect: 100-continue", body: Bytes("tiny"), authority: Authority);
        Assert.Equal(0, result.Code);
        Assert.Equal("HTTP/1.1 100 Continue\r\n\r\nHTTP/1.1 200 OK\r\nContent-Length: 6\r\n\r\n", result.Headers);
        Assert.Equal($"POST / HTTP/1.1\r\nHost: 127.0.0.1:{asking.Port}\r\n{DefaultRequestHeaders}Expect: 100-continue\r\nContent-Length: 4\r\n" +
                     "Content-Type: application/x-www-form-urlencoded\r\n\r\n", head);

        // Switched off for a large body: no Expect header, and the body follows the head at once.
        List<TransportReceived> received = [];
        await using var silent = new TransportTestServer(Serve(Ok("stored"), received));
        result = await SendAsync(Local(silent), method: "POST", headers: "Expect:", body: LargeBody(), authority: Authority);
        Assert.Equal(0, result.Code);
        Assert.DoesNotContain("Expect", Assert.Single(received).Head, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------------------------------------------------
    // Proxies that refuse
    // ---------------------------------------------------------------------------------------------------------

    private static readonly Dictionary<string, string> TunnelRefusals = new()
    {
        ["forbidden"] = "HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\n\r\n",
        ["credentials refused"] = "HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Basic realm=\"x\"\r\nContent-Length: 5\r\n\r\nabcde",
        ["another scheme wanted, with a counted body"] = "HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Digest realm=\"x\"\r\nContent-Length: 5\r\n\r\nabcde",
        ["another scheme wanted, with a chunked body"] = "HTTP/1.1 407 Proxy Authentication Required\r\nTransfer-Encoding: chunked\r\n\r\n3\r\nabc\r\n0\r\n\r\n",
        ["a server error"] = "HTTP/1.1 500 Internal Server Error\r\n\r\n",
        ["a redirect"] = "HTTP/1.1 302 Found\r\nLocation: https://elsewhere.invalid/\r\nContent-Length: 0\r\n\r\n",
        ["an interim status only"] = "HTTP/1.1 100 Continue\r\n\r\n",
        ["no status line"] = "welcome to the proxy\r\n\r\n",
        ["HTTP/2"] = "HTTP/2 200\r\n\r\n",
        ["nothing"] = "",
        ["a reply that is cut off"] = "HTTP/1.1 200 Connection established\r\nVia: half",
        ["a line longer than libcurl accepts"] = "HTTP/1.1 200 OK\r\nX-Long: {long}\r\n\r\n",
    };

    public static IEnumerable<object[]> TunnelRefusalNames => TunnelRefusals.Keys.Select(name => new object[] { name });

    [Theory]
    [MemberData(nameof(TunnelRefusalNames))]
    public async Task ATunnelThatIsNotGrantedIsAReceiveFailureAndNothingIsSentIntoIt(string name)
    {
        var reply = TunnelRefusals[name].Replace("{long}", new string('x', 17000), StringComparison.Ordinal);
        List<TransportReceived> received = [];
        // After a whole reply this proxy would serve the destination; after half a reply it closes.
        var whole = reply.EndsWith("\r\n\r\n", StringComparison.Ordinal) || reply.EndsWith("abcde", StringComparison.Ordinal);
        await using var proxy = new TransportTestServer(HttpProxy(reply, whole ? Serve(Ok("inside"), received) : null));
        var result = await SendAsync(Destination + "/", $"http://127.0.0.1:{proxy.Port}", user: "user", password: "secret", authority: Authority);

        Assert.Equal(56, result.Code);
        Assert.Equal(0, result.Status);
        Assert.Empty(result.Body);
        Assert.Equal(1, proxy.Accepted);
        await proxy.WhenIdleAsync();
        Assert.Empty(received);
    }

    [Fact]
    public async Task TheLinesOfARefusedTunnelAreKeptAsHeaders()
    {
        const string head = "HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Digest realm=\"x\"\r\nContent-Length: 5\r\n\r\n";
        await using var proxy = new TransportTestServer(HttpProxy(head + "abcde"));
        var result = await SendAsync(Destination + "/", $"http://127.0.0.1:{proxy.Port}", authority: Authority);

        Assert.Equal(56, result.Code);
        Assert.Equal(head, result.Headers);
    }

    private static Func<Stream, CancellationToken, Task> SocksRefusal(string name) => name switch
    {
        "no acceptable method" => Greeting([5, 0xFF]),
        "a method that was not offered" => Greeting([5, 1]),
        "another protocol version" => Greeting([4, 0]),
        "closes after the greeting" => Greeting([]),
        "credentials refused" => async (stream, token) =>
        {
            _ = await ReadExactAsync(stream, 4, token);
            await stream.WriteAsync(new byte[] { 5, 2 }, token);
            _ = await ReadExactAsync(stream, 3, token); // No user, no password.
            await stream.WriteAsync(new byte[] { 1, 1 }, token);
        },
        "connection refused" => SocksProxy(reply: [5, 5, 0, 1, 0, 0, 0, 0, 0, 0]),
        "host unreachable" => SocksProxy(reply: [5, 4, 0, 1, 0, 0, 0, 0, 0, 0]),
        "another protocol version in the reply" => SocksProxy(reply: [4, 0, 0, 1, 0, 0, 0, 0, 0, 0]),
        "an unknown address type in the reply" => SocksProxy(reply: [5, 0, 0, 9, 0, 0, 0, 0, 0, 0]),
        "a reply that is cut off" => SocksProxy(reply: [5, 0, 0, 1]),
        "a longer reply that is cut off" => SocksProxy(reply: [5, 0, 0, 4, 0, 0, 0, 0, 0, 0]),
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    private static Func<Stream, CancellationToken, Task> Greeting(byte[] answer) => async (stream, token) =>
    {
        _ = await ReadExactAsync(stream, 4, token);
        await stream.WriteAsync(answer, token);
    };

    [Theory]
    [InlineData("no acceptable method")]
    [InlineData("a method that was not offered")]
    [InlineData("another protocol version")]
    [InlineData("closes after the greeting")]
    [InlineData("credentials refused")]
    [InlineData("connection refused")]
    [InlineData("host unreachable")]
    [InlineData("another protocol version in the reply")]
    [InlineData("an unknown address type in the reply")]
    [InlineData("a reply that is cut off")]
    [InlineData("a longer reply that is cut off")]
    public async Task ASocksHandshakeThatFailsIsAProxyFailure(string name)
    {
        await using var proxy = new TransportTestServer(SocksRefusal(name));
        var result = await SendAsync(Destination + "/", $"socks5h://127.0.0.1:{proxy.Port}", authority: Authority);

        Assert.Equal(97, result.Code);
        Assert.Equal(0, result.Status);
        Assert.Equal("", result.Headers);
        Assert.Empty(result.Body);
        Assert.Equal(1, proxy.Accepted);
    }

    [Fact]
    public async Task WhatDoesNotFitASocksLengthByteIsNotSent()
    {
        List<SocksRequest> requests = [];
        await using var proxy = new TransportTestServer(SocksProxy(Serve(Ok("inside")), requests, authenticate: true));
        var address = $"socks5h://127.0.0.1:{proxy.Port}";

        // A user name of 256 bytes.
        Assert.Equal(97, (await SendAsync(Destination + "/", address, user: new string('u', 256), password: "p", authority: Authority)).Code);
        Assert.Equal(97, (await SendAsync(Destination + "/", address, user: "u", password: new string('p', 256), authority: Authority)).Code);
        // A host name of 256 bytes.
        Assert.Equal(97, (await SendAsync("https://" + string.Join('.', Enumerable.Repeat(new string('a', 63), 4)) + "a/", address, authority: Authority)).Code);
        await proxy.WhenIdleAsync();
        Assert.Empty(requests);

        // 255 bytes each still travel.
        var result = await SendAsync(Destination + "/", address, user: new string('u', 255), password: new string('p', 255), authority: Authority);
        Assert.Equal(0, result.Code);
        Assert.Equal((new string('u', 255), new string('p', 255)), (Assert.Single(requests).User, requests[0].Password));
    }

    // ---------------------------------------------------------------------------------------------------------
    // Arguments, and failures before any connection
    // ---------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("socks5://127.0.0.1:{port}")]   // Would resolve names on this PC.
    [InlineData("socks4://127.0.0.1:{port}")]
    [InlineData("socks4a://127.0.0.1:{port}")]
    [InlineData("socks5H://127.0.0.1:{port}")]
    [InlineData("HTTP://127.0.0.1:{port}")]
    [InlineData("127.0.0.1:{port}")]
    [InlineData(" http://127.0.0.1:{port}")]
    [InlineData("ftp://127.0.0.1:{port}")]
    public async Task AProxyOfAnotherKindIsABadArgumentAndNothingIsSent(string proxy)
    {
        await using var server = new TransportTestServer(SocksProxy(Serve(Ok("inside"))));
        var result = await SendAsync(Destination + "/", proxy.Replace("{port}", server.Port.ToString(), StringComparison.Ordinal), authority: Authority);

        Assert.Equal(43, result.Code);
        Assert.Equal(0, server.Accepted);
    }

    [Fact]
    public async Task ArgumentsLibcurlWouldRefuseAreBadArguments()
    {
        await using var server = new TransportTestServer(Serve(Ok("no")));
        var url = Local(server);

        Assert.Equal(43, (await SendAsync(url, timeout: -1, authority: Authority)).Code);
        Assert.Equal(43, (await SendAsync(url, method: "", authority: Authority)).Code);
        Assert.Equal(43, (await SendAsync(url, method: "GE T", authority: Authority)).Code);
        Assert.Equal(43, (await SendAsync(url, method: "GET\r\nX-Injected: 1", authority: Authority)).Code);
        Assert.Equal(43, (await SendAsync(url, headers: "X-One: 1\r\nX-Injected: 2", authority: Authority)).Code);
        Assert.Equal(43, (await SendAsync(url, headers: "X-One: a\0b", authority: Authority)).Code);
        Assert.Equal(43, (await SendAsync(url, headers: "Transfer-Encoding: chunked", body: Bytes("x"), authority: Authority)).Code);
        Assert.Equal(43, (await SendAsync(url + "\0/hidden", authority: Authority)).Code);
        Assert.Equal(43, (await SendAsync(url, proxy: $"http://127.0.0.1:{server.Port}", user: "a\0b", authority: Authority)).Code);
        Assert.Equal(43, (await SendAsync(url, proxy: $"http://127.0.0.1:{server.Port}", password: "a\0b", authority: Authority)).Code);
        Assert.Equal(0, server.Accepted);
    }

    [Theory]
    [InlineData("http://127.0.0.1:{port}/", 1)]
    [InlineData("ftp://127.0.0.1:{port}/", 1)]
    [InlineData("127.0.0.1:{port}/", 1)]
    [InlineData("https:/127.0.0.1:{port}/", 3)]
    [InlineData("https://user:password@127.0.0.1:{port}/", 3)]
    [InlineData("https://:{port}/", 3)]
    [InlineData("https://127.0.0.1:99999/", 3)]
    [InlineData("https://127.0.0.1:{port}x/", 3)]
    [InlineData("https://exa mple.invalid:{port}/", 3)]
    [InlineData("https://[::1/", 3)]
    [InlineData("", 3)]
    public async Task AUrlThatIsNotAnHttpsUrlIsRefusedBeforeAnyConnection(string url, int code)
    {
        await using var server = new TransportTestServer(Serve(Ok("no")));
        var port = server.Port.ToString();
        var direct = await SendAsync(url.Replace("{port}", port, StringComparison.Ordinal), authority: Authority);
        var proxied = await SendAsync(url.Replace("{port}", port, StringComparison.Ordinal), $"socks5h://127.0.0.1:{port}", authority: Authority);

        Assert.Equal(code, direct.Code);
        Assert.Equal(code, proxied.Code);
        Assert.Equal(0, server.Accepted);
    }

    [Theory]
    [InlineData("http://")]
    [InlineData("http://:8080")]
    [InlineData("http://127.0.0.1:99999")]
    [InlineData("http://127.0.0.1:80x")]
    [InlineData("socks5h://[::1")]
    [InlineData("https://exa mple.invalid:8080")]
    public async Task AProxyStringThatCannotBeUsedIsAProxyResolutionFailure(string proxy)
    {
        await using var server = new TransportTestServer(Serve(Ok("no")));
        var result = await SendAsync(Local(server), proxy, authority: Authority);

        Assert.Equal(5, result.Code);
        // No proxy means no request: the destination is not contacted directly instead.
        Assert.Equal(0, server.Accepted);
    }

    [Fact]
    public async Task ANameTheResolverCannotTakeIsAResolutionFailureOfItsRoute()
    {
        // 300 characters: refused by the resolver itself, without a query.
        var name = string.Join('.', Enumerable.Repeat(new string('n', 59), 5));
        await using var server = new TransportTestServer(Serve(Ok("no")));

        Assert.Equal(6, (await SendAsync($"https://{name}:{server.Port}/", authority: Authority)).Code);
        Assert.Equal(5, (await SendAsync(Local(server), $"http://{name}:8080", authority: Authority)).Code);
        Assert.Equal(5, (await SendAsync(Local(server), $"socks5h://{name}:1080", authority: Authority)).Code);
        Assert.Equal(0, server.Accepted);
    }

    [Theory]
    [InlineData("")]
    [InlineData("http")]
    [InlineData("socks5h")]
    public async Task ACredentialThatDecodesToANulByteIsAMalformedUrlOnEveryRoute(string scheme)
    {
        await using var server = new TransportTestServer(Serve(Ok("no")));
        var proxy = scheme.Length == 0 ? "" : $"{scheme}://127.0.0.1:{server.Port}";

        Assert.Equal(3, (await SendAsync(Local(server), proxy, user: "a%00b", authority: Authority)).Code);
        Assert.Equal(3, (await SendAsync(Local(server), proxy, user: "user", password: "%00", authority: Authority)).Code);
        Assert.Equal(0, server.Accepted);
    }

    [Theory]
    [InlineData("")]
    [InlineData("http")]
    [InlineData("https")]
    [InlineData("socks5h")]
    public async Task AFirstHopThatRefusesTheConnectionIsAConnectFailure(string scheme)
    {
        // With a proxy, the destination is a live server that must not see a connection.
        await using var server = new TransportTestServer(Serve(Ok("no")));
        var closed = TransportScenarios.ClosedPort();
        var result = scheme.Length == 0
            ? await SendAsync($"https://127.0.0.1:{closed}/", authority: Authority)
            : await SendAsync(Local(server), $"{scheme}://127.0.0.1:{closed}", authority: Authority);

        Assert.Equal(7, result.Code);
        Assert.Equal(0, result.Status);
        Assert.Equal(0, server.Accepted);
    }

    // ---------------------------------------------------------------------------------------------------------
    // TLS
    // ---------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("127.0.0.1", false)]
    [InlineData("localhost", false)]
    [InlineData("LOCALHOST.", false)]
    [InlineData("[::1]", true)]
    [InlineData("localhost", true)]
    public async Task ACertificateIsMatchedAgainstTheNameOrAddressOfTheUrl(string host, bool ipv6)
    {
        List<TransportReceived> received = [];
        await using var server = new TransportTestServer(Serve(Ok("fine"), received), ipv6);
        var result = await SendAsync($"https://{host}:{server.Port}/", authority: Authority);

        Assert.Equal(0, result.Code);
        Assert.Equal("fine", result.Text);
        Assert.Contains($"\r\nHost: {host}:{server.Port}\r\n", Assert.Single(received).Head, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("untrusted")]
    [InlineData("wrong name")]
    public async Task ACertificateThatDoesNotVerifyEndsTheTransferBeforeTheRequest(string kind)
    {
        List<TransportReceived> received = [];
        var certificate = kind == "untrusted" ? certificates.Untrusted : certificates.WrongName;
        await using var server = new TransportTestServer(Origin(certificate, Ok("secret"), received));
        var result = await SendAsync(Local(server), headers: "Authorization: Bearer token", authority: Authority);

        Assert.Equal(60, result.Code);
        Assert.Equal(0, result.Status);
        Assert.Equal("", result.Headers);
        Assert.Empty(result.Body);
        await server.WhenIdleAsync();
        Assert.Empty(received);
    }

    [Fact]
    public async Task WithoutAnAuthorityFileTheSystemsRootsDecide()
    {
        List<TransportReceived> received = [];
        await using var server = new TransportTestServer(Serve(Ok("secret"), received));
        var result = await SendAsync(Local(server));

        Assert.Equal(60, result.Code);
        await server.WhenIdleAsync();
        Assert.Empty(received);
    }

    [Fact]
    public async Task AnAuthorityFileThatCannotBeUsedIsReportedAsSuch()
    {
        List<TransportReceived> received = [];
        await using var server = new TransportTestServer(Serve(Ok("secret"), received));
        using var directory = new TempDirectory();
        var empty = directory.File("empty.crt");
        File.WriteAllText(empty, "");
        var garbage = directory.File("garbage.crt");
        File.WriteAllText(garbage, "-----BEGIN CERTIFICATE-----\nnot a certificate\n-----END CERTIFICATE-----\n");

        Assert.Equal(77, (await SendAsync(Local(server), authority: directory.File("missing.crt"))).Code);
        Assert.Equal(77, (await SendAsync(Local(server), authority: empty)).Code);
        Assert.Equal(77, (await SendAsync(Local(server), authority: garbage)).Code);
        await server.WhenIdleAsync();
        Assert.Empty(received);
    }

    [Theory]
    [InlineData("answers in plain text")]
    [InlineData("closes")]
    public async Task AServerThatDoesNotSpeakTlsIsAHandshakeFailure(string behaviour)
    {
        await using var server = new TransportTestServer(async (stream, token) =>
        {
            if (behaviour == "closes") return;
            await stream.WriteAsync(Latin1("HTTP/1.1 400 Bad Request\r\nContent-Length: 0\r\n\r\n"), token);
            await UntilClosedAsync(stream, token);
        });
        var result = await SendAsync(Local(server), authority: Authority);

        Assert.Equal(35, result.Code);
        Assert.Equal(0, result.Status);
    }

    [Fact]
    public async Task AGrantedTunnelThatLeadsNowhereIsAHandshakeFailure()
    {
        await using var proxy = new TransportTestServer(HttpProxy(Established));
        var result = await SendAsync(Destination + "/", $"http://127.0.0.1:{proxy.Port}", authority: Authority);

        Assert.Equal(35, result.Code);
        Assert.Equal(Established, result.Headers);
    }

    // ---------------------------------------------------------------------------------------------------------
    // Stalls: timeouts and cancellation in every phase
    // ---------------------------------------------------------------------------------------------------------

    private sealed record Stalled(TransportTestServer Server, string Url, string Proxy, string Headers, byte[]? Body);

    public static IEnumerable<object[]> Phases => new[]
    {
        "the handshake with the server", "the handshake with an https proxy", "the handshake inside a tunnel", "the socks greeting",
        "the socks reply", "the tunnel reply", "the go-ahead for the body", "the upload", "the headers", "the body",
    }.Select(phase => new object[] { phase });

    /// <summary>
    /// A server that lets a transfer get as far as <paramref name="phase"/> and then goes silent.
    /// <paramref name="reached"/> is set when the engine is waiting there. The server then reads until the engine
    /// closes the connection, which is what <see cref="TransportTestServer.WhenIdleAsync"/> waits for.
    /// </summary>
    private Stalled StallIn(string phase, TaskCompletionSource reached, TaskCompletionSource released)
    {
        async Task Wait(Stream stream, CancellationToken token)
        {
            _ = reached.TrySetResult();
            await UntilClosedAsync(stream, token, seconds: 40);
        }
        async Task WaitAfterHead(Stream stream, CancellationToken token)
        {
            _ = await ReadHeadAsync(stream, token);
            await Wait(stream, token);
        }
        var scheme = "";
        var headers = "";
        byte[]? body = null;
        Func<Stream, CancellationToken, Task> handler;
        switch (phase)
        {
            case "the handshake with the server":
                handler = Wait;
                break;
            case "the handshake with an https proxy":
                scheme = "https";
                handler = Wait;
                break;
            case "the handshake inside a tunnel":
                scheme = "http";
                handler = HttpProxy(Established, Wait);
                break;
            case "the socks greeting":
                scheme = "socks5h";
                handler = async (stream, token) =>
                {
                    _ = await ReadExactAsync(stream, 4, token);
                    await Wait(stream, token);
                };
                break;
            case "the socks reply":
                scheme = "socks5h";
                handler = async (stream, token) =>
                {
                    _ = await ReadExactAsync(stream, 4, token);
                    await stream.WriteAsync(new byte[] { 5, 0 }, token);
                    _ = await ReadExactAsync(stream, 4 + 1 + "transport-test.invalid".Length + 2, token);
                    await Wait(stream, token);
                };
                break;
            case "the tunnel reply":
                scheme = "http";
                handler = WaitAfterHead;
                break;
            case "the go-ahead for the body":
                headers = "Expect: 100-continue";
                body = Bytes("small");
                handler = Tls(certificates.Server, WaitAfterHead);
                break;
            case "the upload":
                // More than the socket buffers of both sides hold, and a server that stops reading.
                headers = "Expect:";
                body = new byte[32 * 1024 * 1024];
                handler = Tls(certificates.Server, async (tls, token) =>
                {
                    _ = await ReadHeadAsync(tls, token);
                    _ = reached.TrySetResult();
                    await released.Task.WaitAsync(token);
                    await UntilClosedAsync(tls, token, seconds: 40);
                });
                break;
            case "the headers":
                handler = Origin(certificates.Server, (tls, _, token) => Wait(tls, token));
                break;
            case "the body":
                handler = Origin(certificates.Server, async (tls, _, token) =>
                {
                    await tls.WriteAsync(Latin1("HTTP/1.1 200 OK\r\nContent-Length: 10\r\n\r\nabc"), token);
                    await Wait(tls, token);
                });
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(phase));
        }
        var server = new TransportTestServer(handler);
        return scheme.Length == 0
            ? new Stalled(server, Local(server), "", headers, body)
            : new Stalled(server, Destination + "/", $"{scheme}://127.0.0.1:{server.Port}", headers, body);
    }

    private Task<TransportResult> SendStalledAsync(Stalled stalled, int timeout, IVaultTransfer? transfer = null) =>
        TransportTesting.SendAsync(stalled.Url, stalled.Proxy, stalled.Body is null ? "GET" : "POST", stalled.Headers, stalled.Body,
            timeout: timeout, authority: Authority, transfer: transfer);

    private async Task<(TransportResult Result, long Elapsed)> TimeOutAsync(string phase, int timeout)
    {
        var released = TransportScenarios.Signal();
        var stalled = StallIn(phase, TransportScenarios.Signal(), released);
        await using var server = stalled.Server;
        var watch = Stopwatch.StartNew();
        var result = await SendStalledAsync(stalled, timeout);
        var elapsed = watch.ElapsedMilliseconds;
        // Whatever the engine had open is closed now.
        _ = released.TrySetResult();
        await server.WhenIdleAsync();
        return (result, elapsed);
    }

    private async Task<TransportResult> CancelAsync(string phase, bool dispose = false)
    {
        var reached = TransportScenarios.Signal();
        var released = TransportScenarios.Signal();
        var stalled = StallIn(phase, reached, released);
        await using var server = stalled.Server;
        using var transfer = VaultTransport.CreateTransfer();
        var sending = SendStalledAsync(stalled, 120_000, transfer);
        await reached.Task.WaitAsync(Patience);
        Assert.False(sending.IsCompleted);
        if (dispose) transfer.Dispose();
        else transfer.Cancel();
        var result = await sending;
        _ = released.TrySetResult();
        await server.WhenIdleAsync();
        Assert.Equal(1, server.Accepted);
        return result;
    }

    [Theory]
    [MemberData(nameof(Phases))]
    public async Task AStallInAnyPhaseEndsInATimeoutAndAClosedConnection(string phase)
    {
        var (result, elapsed) = await TimeOutAsync(phase, 700);

        Assert.Equal(28, result.Code);
        Assert.Equal(0, result.Status);
        Assert.True(elapsed >= 600, $"The transfer timed out after {elapsed} ms, before its 700 ms.");
    }

    [Theory]
    [InlineData("the handshake with the server")]
    [InlineData("the tunnel reply")]
    public async Task ConnectingIsAllowedEightSecondsOfALongerTimeout(string phase)
    {
        var (result, elapsed) = await TimeOutAsync(phase, 60_000);

        Assert.Equal(28, result.Code);
        Assert.True(elapsed >= 7900, $"Connecting was given up after {elapsed} ms.");
        Assert.True(elapsed < 25_000, $"Connecting was given up only after {elapsed} ms.");
    }

    [Fact]
    public async Task OnceConnectedTheWholeTimeoutApplies()
    {
        // Longer than the eight seconds allowed for connecting.
        var (result, elapsed) = await TimeOutAsync("the headers", 9500);

        Assert.Equal(28, result.Code);
        Assert.True(elapsed >= 9400, $"The transfer timed out after {elapsed} ms, before its 9500 ms.");
    }

    [Theory]
    [MemberData(nameof(Phases))]
    public async Task CancellationInAnyPhaseEndsTheTransferAndClosesTheConnection(string phase)
    {
        var result = await CancelAsync(phase);

        Assert.Equal(42, result.Code);
        Assert.Equal(0, result.Status);
    }

    [Fact]
    public async Task ACancelledTransferNeverConnects()
    {
        await using var server = new TransportTestServer(Serve(Ok("no")));
        using var transfer = VaultTransport.CreateTransfer();
        transfer.Cancel();

        Assert.Equal(42, (await SendAsync(Local(server), authority: Authority, transfer: transfer)).Code);
        // Cancellation stays, and it is looked at before anything else.
        Assert.Equal(42, (await SendAsync(Local(server), authority: Authority, transfer: transfer)).Code);
        Assert.Equal(42, (await SendAsync("not a url", "bogus://proxy", transfer: transfer)).Code);
        Assert.Equal(0, server.Accepted);
    }

    [Fact]
    public async Task CancellingAfterTheEndKeepsTheResultAndRefusesTheNextTransfer()
    {
        await using var server = new TransportTestServer(Serve(Ok("kept")));
        using var transfer = VaultTransport.CreateTransfer();
        var first = await SendAsync(Local(server), authority: Authority, transfer: transfer);
        transfer.Cancel();
        transfer.Cancel();

        Assert.Equal(0, first.Code);
        Assert.Equal(200, transfer.Status);
        Assert.Equal("kept", System.Text.Encoding.UTF8.GetString(transfer.Body.Span));
        Assert.Equal(42, (await SendAsync(Local(server), authority: Authority, transfer: transfer)).Code);
        Assert.Equal(1, server.Accepted);
    }

    [Fact]
    public async Task ASecondTransferOnTheSameObjectAddsToItsBuffersAsInTheCFile()
    {
        var count = 0;
        await using var server = new TransportTestServer(Origin(certificates.Server, async (tls, _, token) =>
            await tls.WriteAsync(Interlocked.Increment(ref count) == 1 ? Ok("one") : Latin1("HTTP/1.1 404 Not Found\r\nContent-Length: 3\r\n\r\ntwo"), token)));
        using var transfer = VaultTransport.CreateTransfer();

        var first = await SendAsync(Local(server), authority: Authority, transfer: transfer);
        Assert.Equal((0, 200, "one"), (first.Code, first.Status, first.Text));
        var second = await SendAsync(Local(server), authority: Authority, transfer: transfer);
        Assert.Equal((0, 404, "onetwo"), (second.Code, second.Status, second.Text));
        Assert.Equal("HTTP/1.1 200 OK\r\nContent-Length: 3\r\n\r\nHTTP/1.1 404 Not Found\r\nContent-Length: 3\r\n\r\n", second.Headers);
        Assert.Equal(2, server.Accepted);
    }

    [Fact]
    public async Task ASecondSendWhileOneRunsIsABadArgumentAndLeavesTheFirstAlone()
    {
        var reached = TransportScenarios.Signal();
        var proceed = TransportScenarios.Signal();
        await using var server = new TransportTestServer(Origin(certificates.Server, async (tls, request, token) =>
        {
            reached.SetResult();
            await proceed.Task.WaitAsync(token);
            await tls.WriteAsync(Ok("first"), token);
        }));
        using var transfer = VaultTransport.CreateTransfer();
        var first = SendAsync(Local(server), authority: Authority, transfer: transfer);
        await reached.Task.WaitAsync(Patience);

        var second = transfer.SendAsync(Bytes(Local(server)), "GET", default, null, "", default, default, 1000, Authority);
        Assert.True(second.IsCompleted);
        Assert.Equal(43, await second);
        _ = proceed.TrySetResult();
        var result = await first;

        Assert.Equal((0, 200, "first"), (result.Code, result.Status, result.Text));
        Assert.Equal(1, server.Accepted);
    }

    [Theory]
    [InlineData("the headers")]
    [InlineData("the body")]
    [InlineData("the upload")]
    [InlineData("the socks reply")]
    public async Task DisposingDuringATransferStopsItAndErasesWhatWasReceived(string phase)
    {
        var result = await CancelAsync(phase, dispose: true);

        Assert.Equal(42, result.Code);
        Assert.Equal("", result.Headers);
        Assert.Empty(result.Body);
    }

    [Fact]
    public async Task DisposingErasesTheBuffersAndEndsTheObjectsUse()
    {
        await using var server = new TransportTestServer(Serve(Ok("a secret answer", "Set-Cookie: session=secret\r\n")));
        var transfer = VaultTransport.CreateTransfer();
        var result = await SendAsync(Local(server), authority: Authority, transfer: transfer);
        Assert.Equal(0, result.Code);
        var body = transfer.Body;
        var headers = transfer.Headers;
        Assert.Equal(15, body.Length);

        transfer.Dispose();
        transfer.Dispose();
        transfer.Cancel();

        Assert.True(body.Span.IndexOfAnyExcept((byte)0) < 0, "The body was not erased.");
        Assert.True(headers.Span.IndexOfAnyExcept((byte)0) < 0, "The headers were not erased.");
        Assert.True(transfer.Body.IsEmpty);
        Assert.True(transfer.Headers.IsEmpty);
        _ = Assert.Throws<ObjectDisposedException>(() =>
        {
            _ = transfer.SendAsync(Bytes(Local(server)), "GET", default, null, "", default, default, 1000, Authority);
        });
        Assert.Equal(1, server.Accepted);
    }

    // ---------------------------------------------------------------------------------------------------------
    // Nothing left behind
    // ---------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task EveryConnectionIsClosedHoweverItsTransferEnds()
    {
        var stalls = new ConcurrentQueue<TaskCompletionSource>();
        // Every connection is read until the engine closes it; one that stays open fails the test.
        async Task ServeAndWatch(Stream tls, CancellationToken token)
        {
            var request = await ReadRequestAsync(tls, token);
            switch (request.RequestLine.Split(' ')[1])
            {
                case "/fine":
                    await tls.WriteAsync(Ok("fine"), token);
                    break;
                case "/more":
                    await tls.WriteAsync(Latin1("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok and bytes nobody asked for"), token);
                    break;
                case "/malformed":
                    await tls.WriteAsync(Latin1("HTTP/1.1 200 OK\r\nNoColonHere\r\n\r\n"), token);
                    break;
                case "/large":
                    await tls.WriteAsync(Latin1("HTTP/1.1 200 OK\r\nX-L: " + new string('l', 110_000) + "\r\n\r\n"), token);
                    break;
                default:
                    if (stalls.TryDequeue(out var reached)) _ = reached.TrySetResult();
                    break;
            }
            await UntilClosedAsync(tls, token);
        }
        await using var server = new TransportTestServer(Tls(certificates.Server, ServeAndWatch));
        await using var proxy = new TransportTestServer(HttpProxy(Established, Tls(certificates.Server, ServeAndWatch)));
        await using var socks = new TransportTestServer(SocksProxy(Tls(certificates.Server, ServeAndWatch)));
        (string Url, string Proxy)[] routes =
        [
            (Local(server, ""), ""),
            (Destination, $"http://127.0.0.1:{proxy.Port}"),
            (Destination, $"socks5h://127.0.0.1:{socks.Port}"),
        ];

        for (var round = 0; round < 4; round++)
        {
            foreach (var (url, route) in routes)
            {
                Assert.Equal(0, (await SendAsync(url + "/fine", route, authority: Authority)).Code);
                Assert.Equal(0, (await SendAsync(url + "/more", route, authority: Authority)).Code);
                Assert.Equal(8, (await SendAsync(url + "/malformed", route, authority: Authority)).Code);
                Assert.Equal(100, (await SendAsync(url + "/large", route, authority: Authority)).Code);
                Assert.Equal(28, (await SendAsync(url + "/stall", route, timeout: 300, authority: Authority)).Code);

                var reached = TransportScenarios.Signal();
                stalls.Enqueue(reached);
                using var transfer = VaultTransport.CreateTransfer();
                var sending = SendAsync(url + "/stall", route, authority: Authority, transfer: transfer);
                await reached.Task.WaitAsync(Patience);
                transfer.Cancel();
                Assert.Equal(42, (await sending).Code);
            }
        }

        // A handler ends only when the engine has closed its connection.
        await server.WhenIdleAsync();
        await proxy.WhenIdleAsync();
        await socks.WhenIdleAsync();
        Assert.Equal(4 * 6, server.Accepted);
        Assert.Equal(4 * 6, proxy.Accepted);
        Assert.Equal(4 * 6, socks.Accepted);
    }

    [Fact]
    public async Task NoTaskIsLeftWithAnUnobservedException()
    {
        var unobserved = await TransportScenarios.UnobservedExceptionsAsync(async () =>
        {
            foreach (var phase in Phases.Select(item => (string)item[0]))
            {
                Assert.Equal(42, (await CancelAsync(phase)).Code);
                Assert.Equal(28, (await TimeOutAsync(phase, 250)).Result.Code);
            }
            // Both families of "localhost" refuse: the connection race ends without a winner.
            Assert.Equal(7, (await SendAsync($"https://localhost:{TransportScenarios.ClosedPort()}/", authority: Authority)).Code);
            Assert.Equal(52, (await GetAsync("")).Code);
            Assert.Equal(18, (await GetAsync("HTTP/1.1 200 OK\r\nContent-Length: 10\r\n\r\nfour")).Code);
            Assert.Equal(60, (await SendAsync("https://" + FixtureHost + "/unobserved", fixture.Proxy("https"))).Code);
            await using var refusing = new TransportTestServer(SocksRefusal("closes after the greeting"));
            Assert.Equal(97, (await SendAsync(Destination + "/", $"socks5h://127.0.0.1:{refusing.Port}", authority: Authority)).Code);
        });

        Assert.Empty(unobserved);
    }
}
