using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace Vault.Core.Tests;

/// <summary>
/// The credential endpoint's HTTP parser and loopback listener against requests no browser sends: every limit of
/// BrowserHTTP.swift and BrowserHTTPServer.swift at its edge, and peers that stall, flood or speak nonsense.
/// </summary>
public sealed class BrowsingHTTPTests
{
    private static BrowserHTTPRequest? Parse(string text) => BrowserHTTPParser.Parse(Encoding.UTF8.GetBytes(text));

    private static void AssertMalformed(string text) =>
        Assert.True(BrowserHTTPError.Malformed == Assert.Throws<BrowserHTTPError>(() => Parse(text)), "Expected malformed: " + text.Replace("\r\n", "\\r\\n", StringComparison.Ordinal));

    private static void AssertTooLarge(string text) =>
        Assert.True(BrowserHTTPError.TooLarge == Assert.Throws<BrowserHTTPError>(() => Parse(text)), "Expected too large: " + text[..Math.Min(80, text.Length)]);

    private const string Get = "GET /a HTTP/1.1\r\nHost: 127.0.0.1:1\r\n\r\n";

    [Fact]
    public void TestRequestLineAcceptsOnlyThreeMethodsOneVersionAndAnAbsolutePath()
    {
        var request = Parse(Get);
        Assert.NotNull(request);
        Assert.Equal("GET", request.Method);
        Assert.Equal("/a", request.Path);
        Assert.Empty(request.Body);
        Assert.Equal("OPTIONS", Parse("OPTIONS /a?b=c HTTP/1.1\r\nHost: x\r\n\r\n")?.Method);
        Assert.Equal("/a?b=c%20d", Parse("GET /a?b=c%20d HTTP/1.1\r\nHost: x\r\n\r\n")?.Path);
        foreach (var line in new[]
                 {
                     "get /a HTTP/1.1", "PUT /a HTTP/1.1", "HEAD /a HTTP/1.1", "DELETE /a HTTP/1.1", "CONNECT /a HTTP/1.1", " GET /a HTTP/1.1",
                     "GET /a HTTP/1.0", "GET /a HTTP/2", "GET /a http/1.1", "GET /a HTTP/1.1 ", "GET  /a HTTP/1.1", "GET /a  HTTP/1.1", "GET /a b HTTP/1.1",
                     "GET a HTTP/1.1", "GET //evil.test/a HTTP/1.1", "GET http://127.0.0.1/a HTTP/1.1", "GET * HTTP/1.1", "GET  HTTP/1.1", "GET /a", "GET",
                     "", "GET\t/a\tHTTP/1.1", "﻿GET /a HTTP/1.1",
                 })
        {
            AssertMalformed(line + "\r\nHost: x\r\n\r\n");
        }
        AssertMalformed("\r\n\r\n");
        AssertMalformed("\r\nGET /a HTTP/1.1\r\nHost: x\r\n\r\n");
    }

    [Fact]
    public void TestRequestLineIsReadByCharacterAsSwiftReadsIt()
    {
        // A space or a slash that carries a combining mark is another character to Swift.
        AssertMalformed("GET /á ́HTTP/1.1\r\nHost: x\r\n\r\n");
        Assert.Equal("/a ́b", Parse("GET /a ́b HTTP/1.1\r\nHost: x\r\n\r\n")?.Path);
        AssertMalformed("GET /́a HTTP/1.1\r\nHost: x\r\n\r\n");
        Assert.Equal("//́a", Parse("GET //́a HTTP/1.1\r\nHost: x\r\n\r\n")?.Path);
        AssertMalformed("GET́ /a HTTP/1.1\r\nHost: x\r\n\r\n");
        AssertMalformed("GET /a HTTP/1.1́\r\nHost: x\r\n\r\n");
        // Nothing but the line breaks is special in the path: Swift accepts a lone line feed there, and so does the port.
        Assert.Equal("/a\nb", Parse("GET /a\nb HTTP/1.1\r\nHost: x\r\n\r\n")?.Path);
    }

    [Fact]
    public void TestHeaderNamesValuesAndDuplicates()
    {
        var request = Parse("GET /a HTTP/1.1\r\nHOST:   127.0.0.1:1 \t\r\nX-Mixed-Case-9:a:b\r\nEmpty:\r\nKey: Kelvin\r\nSpaced: 　v \r\n\r\n");
        Assert.NotNull(request);
        Assert.Equal("127.0.0.1:1", request.Headers["host"]);
        Assert.Equal("a:b", request.Headers["x-mixed-case-9"]);
        Assert.Equal("", request.Headers["empty"]);
        // Swift lower-cases the Kelvin sign to "k" before it checks the name.
        Assert.Equal("Kelvin", request.Headers["key"]);
        // .whitespaces: every space separator and the tab, at both ends.
        Assert.Equal("v", request.Headers["spaced"]);
        Assert.Equal(5, request.Headers.Count);
        foreach (var line in new[]
                 {
                     "NoColon", ": value", " Leading: x", "\tLeading: x", "Na me: x", "Name : x", "Naïve: x", "Namé: x", "Na_me: x", "Na.me: x",
                     "Name:́ x", "Name: a\u0000b", "Name: a\u0001b", "Name: a\tb", "Name: a\u007Fb", "Name: a\rb", "Name: a\nb", "Name\n: x", "",
                     "Host: again", "host: again", "HOST: again", "Transfer-Encoding: chunked", "transfer-encoding: identity", "TRANSFER-ENCODING:",
                 })
        {
            AssertMalformed("GET /a HTTP/1.1\r\nHost: x\r\n" + line + "\r\n\r\n");
        }
        AssertMalformed("GET /a HTTP/1.1\r\nX: y\r\n\r\n"); // no Host
        AssertMalformed("GET /a HTTP/1.1\r\n\r\n");
        // Values keep what is inside them, other languages included.
        Assert.Equal("a  b é中", Parse("GET /a HTTP/1.1\r\nHost: x\r\nName: a  b é中\r\n\r\n")?.Headers["name"]);
        // Bytes that are not UTF-8.
        _ = Assert.Throws<BrowserHTTPError>(() => BrowserHTTPParser.Parse([.. "GET /a HTTP/1.1\r\nHost: x\r\nName: "u8, 0xFF, 0xFE, .. "\r\n\r\n"u8]));
        _ = Assert.Throws<BrowserHTTPError>(() => BrowserHTTPParser.Parse([.. "GET /a HTTP/1.1\r\nHost: x\r\nName: "u8, 0xC3, .. "\r\n\r\n"u8]));
        _ = Assert.Throws<BrowserHTTPError>(() => BrowserHTTPParser.Parse([.. "GET /a HTTP/1.1\r\nHost: x\r\nName: "u8, 0xED, 0xA0, 0x80, .. "\r\n\r\n"u8]));
    }

    [Fact]
    public void TestBodyLengthFraming()
    {
        const string head = "POST /a HTTP/1.1\r\nHost: x\r\n";
        Assert.Equal("{}"u8.ToArray(), Parse(head + "Content-Length: 2\r\n\r\n{}")?.Body);
        Assert.Empty(Parse(head + "Content-Length: 0\r\n\r\n")!.Body);
        Assert.Equal("ab"u8.ToArray(), Parse(head + "Content-Length: 00002\r\n\r\nab")?.Body);
        Assert.Null(Parse(head + "Content-Length: 3\r\n\r\n{}"));
        AssertMalformed(head + "Content-Length: 1\r\n\r\n{}"); // more than announced: no second request on a connection
        AssertMalformed(head + "\r\n"); // POST without a length
        AssertMalformed(head + "\r\n{}");
        AssertMalformed("GET /a HTTP/1.1\r\nHost: x\r\n\r\nx"); // GET with bytes after the head
        Assert.Equal("x"u8.ToArray(), Parse("GET /a HTTP/1.1\r\nHost: x\r\nContent-Length: 1\r\n\r\nx")?.Body);
        foreach (var length in new[] { "", " ", "-1", "+1", "1.0", "0x10", "1 2", "1,000", "abc", "１", "000001", "16385", "99999", "100000", "18446744073709551617", "1\u0085" })
        {
            AssertTooLarge(head + "Content-Length: " + length + "\r\n\r\n");
        }
        var largest = new string('b', 16_384);
        Assert.Equal(16_384, Parse(head + "Content-Length: 16384\r\n\r\n" + largest)?.Body.Length);
        // The body may hold any bytes, a second head included.
        byte[] binary = [0, 255, 13, 10, 13, 10, 0];
        Assert.Equal(binary, BrowserHTTPParser.Parse([.. Encoding.UTF8.GetBytes(head + "Content-Length: 7\r\n\r\n"), .. binary])?.Body);
    }

    [Fact]
    public void TestSizeLimits()
    {
        Assert.Equal(24_576, BrowserHTTPParser.MaximumBytes);
        const string start = "GET /a HTTP/1.1\r\nHost: x\r\nPad: ";
        // A head of exactly 8192 bytes before the blank line is the largest accepted.
        var fits = start + new string('p', 8_192 - start.Length);
        Assert.Equal(8_192, Encoding.UTF8.GetByteCount(fits));
        Assert.NotNull(Parse(fits + "\r\n\r\n"));
        AssertMalformed(fits + "p\r\n\r\n");
        // Without the blank line: more is awaited up to 8192 bytes, then it is too large.
        Assert.Null(Parse(fits));
        Assert.Null(Parse(""));
        Assert.Null(Parse("GET /a HTTP/1.1\r\nHost: x\r\n"));
        Assert.Null(Parse("GET /a HTTP/1.1\r\nHost: x\r\n\r"));
        AssertTooLarge(fits + "p");
        // 24576 bytes in all, whatever they are.
        Assert.True(BrowserHTTPError.TooLarge == Assert.Throws<BrowserHTTPError>(() => BrowserHTTPParser.Parse(new byte[24_577])));
        var body = new string('b', 16_384);
        var full = "POST /a HTTP/1.1\r\nHost: x\r\nContent-Length: 16384\r\nPad: ";
        full += new string('p', 8_192 - full.Length) + "\r\n\r\n" + body;
        Assert.Equal(24_580, full.Length); // a largest head with a largest body is over the total
        AssertTooLarge(full);
        var underTotal = "POST /a HTTP/1.1\r\nHost: x\r\nContent-Length: 16384\r\nPad: ";
        underTotal += new string('p', 8_188 - underTotal.Length) + "\r\n\r\n" + body;
        Assert.Equal(24_576, underTotal.Length);
        Assert.Equal(16_384, Parse(underTotal)?.Body.Length);
    }

    [Fact]
    public void TestResponseEncoding()
    {
        var response = new BrowserHTTPResponse();
        Assert.Equal(200, response.Status);
        Assert.Empty(response.Headers);
        Assert.Empty(response.Body);
        Assert.Equal("HTTP/1.1 200 OK\r\nCache-Control: no-store\r\nConnection: close\r\nContent-Length: 0\r\nReferrer-Policy: no-referrer\r\nX-Content-Type-Options: nosniff\r\n\r\n",
            Encoding.UTF8.GetString(response.Encoded));
        var json = BrowserHTTPResponse.Json(new JsonObject { ["error"] = "Vault is locked" }, 403);
        Assert.Equal("{\"error\":\"Vault is locked\"}", Encoding.UTF8.GetString(json.Body));
        Assert.Equal("HTTP/1.1 403 Rejected\r\nCache-Control: no-store\r\nConnection: close\r\nContent-Length: 27\r\nContent-Type: application/json\r\n"
            + "Referrer-Policy: no-referrer\r\nX-Content-Type-Options: nosniff\r\n\r\n{\"error\":\"Vault is locked\"}", Encoding.UTF8.GetString(json.Encoded));
        Assert.StartsWith("HTTP/1.1 204 No Content\r\n", Encoding.UTF8.GetString(new BrowserHTTPResponse(204).Encoded), StringComparison.Ordinal);
        Assert.StartsWith("HTTP/1.1 500 Rejected\r\n", Encoding.UTF8.GetString(new BrowserHTTPResponse(500).Encoded), StringComparison.Ordinal);
        // The five fixed headers always win; other names are kept as written and sorted by code point.
        var custom = new BrowserHTTPResponse(200, new Dictionary<string, string>
        {
            ["content-length"] = "9", ["Content-Length"] = "9", ["Connection"] = "keep-alive", ["Access-Control-Allow-Origin"] = "chrome-extension://x", ["Zeta"] = "z",
        }, "é"u8.ToArray());
        Assert.Equal("HTTP/1.1 200 OK\r\nAccess-Control-Allow-Origin: chrome-extension://x\r\nCache-Control: no-store\r\nConnection: close\r\nContent-Length: 2\r\n"
            + "Referrer-Policy: no-referrer\r\nX-Content-Type-Options: nosniff\r\nZeta: z\r\ncontent-length: 9\r\n\r\né", Encoding.UTF8.GetString(custom.Encoded));
        // Swift escapes "/" in JSON; the extension reads either form.
        Assert.Equal("{\"endpoint\":\"http:\\/\\/127.0.0.1:1\\/x\"}", Encoding.UTF8.GetString(BrowserHTTPResponse.Json(new JsonObject { ["endpoint"] = "http://127.0.0.1:1/x" }).Body));
    }

    // MARK: The listener

    private static async Task<TcpClient> ConnectAsync(ushort port)
    {
        var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync(IPAddress.Loopback, port).WaitAsync(BrowsingTestSupport.Limit);
        return client;
    }

    /// <summary>Everything the server sends until it closes the connection. A reset counts as closed.</summary>
    private static async Task<string> ReadToEndAsync(TcpClient client)
    {
        var received = new MemoryStream();
        var buffer = new byte[4096];
        try
        {
            while (true)
            {
                // The socket itself: a TcpClient that has shut down its sending side no longer hands out its stream.
                var count = await client.Client.ReceiveAsync(buffer).WaitAsync(BrowsingTestSupport.Limit);
                if (count == 0) break;
                received.Write(buffer, 0, count);
            }
        }
        catch (SocketException) { }
        return Encoding.UTF8.GetString(received.ToArray());
    }

    private static async Task<string> ExchangeAsync(ushort port, string request)
    {
        using var client = await ConnectAsync(port);
        await client.GetStream().WriteAsync(Encoding.UTF8.GetBytes(request));
        return await ReadToEndAsync(client);
    }

    private static string Request(ushort port, string path = "/x", string? host = null) =>
        "GET " + path + " HTTP/1.1\r\nHost: " + (host ?? "127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture)) + "\r\n\r\n";

    [Fact]
    public async Task TestListenerIsLoopbackOnlyAndAnswersOnlyItsOwnHostName()
    {
        var server = new BrowserHTTPServer();
        Assert.Null(server.Port);
        var port = await server.StartAsync();
        try
        {
            Assert.Equal(port, server.Port);
            Assert.Equal(port, await server.StartAsync()); // a second start changes nothing
            // On IPv4 this port is open on the loopback address and on no other (IPv6 has its own port numbers).
            var listeners = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
                .Where(endpoint => endpoint.Port == port && endpoint.AddressFamily == AddressFamily.InterNetwork).ToList();
            Assert.Equal([new IPEndPoint(IPAddress.Loopback, port)], listeners);

            // Locked: no handler.
            var locked = await ExchangeAsync(port, Request(port));
            Assert.StartsWith("HTTP/1.1 403 Rejected\r\n", locked, StringComparison.Ordinal);
            Assert.EndsWith("\r\n\r\n{\"error\":\"Vault is locked\"}", locked, StringComparison.Ordinal);

            var seen = new List<string>();
            server.Handler = request =>
            {
                lock (seen) seen.Add(request.Method + " " + request.Path + " " + Encoding.UTF8.GetString(request.Body));
                return new BrowserHTTPResponse(200, new Dictionary<string, string> { ["Content-Type"] = "text/plain" }, "fine"u8.ToArray());
            };
            Assert.EndsWith("\r\n\r\nfine", await ExchangeAsync(port, Request(port)), StringComparison.Ordinal);
            // A page of another site that reaches the port through its own name (DNS rebinding) is refused before the handler.
            foreach (var host in new[] { "evil.test", "localhost:" + port.ToString(CultureInfo.InvariantCulture), "127.0.0.1", "127.0.0.1:" + (port ^ 1).ToString(CultureInfo.InvariantCulture), "[::1]:" + port.ToString(CultureInfo.InvariantCulture), "" })
            {
                var rejected = await ExchangeAsync(port, Request(port, "/secret", host));
                Assert.StartsWith("HTTP/1.1 403 Rejected\r\n", rejected, StringComparison.Ordinal);
                Assert.EndsWith("{\"error\":\"Rejected\"}", rejected, StringComparison.Ordinal);
            }
            var posted = await ExchangeAsync(port, "POST /p HTTP/1.1\r\nHost: 127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "\r\nContent-Length: 4\r\n\r\nbody");
            Assert.EndsWith("fine", posted, StringComparison.Ordinal);
            lock (seen) Assert.Equal(["GET /x ", "POST /p body"], seen);

            // Nonsense, a second request behind the first, and a head that never ends.
            foreach (var bad in new[] { "hello\r\n\r\n", Request(port) + Request(port), "GET /x HTTP/1.1\r\nHost: x\r\n" + new string('a', 9000) })
            {
                var invalid = await ExchangeAsync(port, bad);
                Assert.StartsWith("HTTP/1.1 400 Rejected\r\n", invalid, StringComparison.Ordinal);
                Assert.EndsWith("{\"error\":\"Invalid request\"}", invalid, StringComparison.Ordinal);
            }
            lock (seen) Assert.Equal(2, seen.Count);

            // A request in pieces is put together.
            using (var slow = await ConnectAsync(port))
            {
                foreach (var piece in new[] { "GET /pie", "ces HTTP/1.1\r\nHo", "st: 127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "\r\n\r", "\n" })
                {
                    await slow.GetStream().WriteAsync(Encoding.UTF8.GetBytes(piece));
                    await slow.GetStream().FlushAsync();
                }
                Assert.EndsWith("fine", await ReadToEndAsync(slow), StringComparison.Ordinal);
            }
            // A peer that closes in the middle gets nothing and costs nothing.
            using (var gone = await ConnectAsync(port))
            {
                await gone.GetStream().WriteAsync("GET /x HT"u8.ToArray());
                gone.Client.Shutdown(SocketShutdown.Send);
                Assert.Equal("", await ReadToEndAsync(gone));
            }
            Assert.True(SpinWait.SpinUntil(() => server.ConnectionCount == 0, BrowsingTestSupport.Limit));
        }
        finally { server.Stop(); }
        Assert.Null(server.Port);
        _ = await Assert.ThrowsAnyAsync<SocketException>(() => ConnectAsync(port));
    }

    [Fact]
    public async Task TestListenerDropsSilentPeersLimitsConnectionsAndStopClosesThemAll()
    {
        var server = new BrowserHTTPServer { Handler = _ => new BrowserHTTPResponse(200, body: "fine"u8.ToArray()) };
        var port = await server.StartAsync();
        List<TcpClient> idle = [];
        try
        {
            var started = System.Diagnostics.Stopwatch.StartNew();
            // One peer says nothing, one stops in the middle of a request.
            using var silent = await ConnectAsync(port);
            using var half = await ConnectAsync(port);
            await half.GetStream().WriteAsync("POST /x HTTP/1.1\r\nHost: x\r\nContent-Length: 10\r\n\r\nabc"u8.ToArray());
            for (var index = 2; index < BrowserHTTPServer.MaximumConnections; index++) idle.Add(await ConnectAsync(port));
            Assert.True(SpinWait.SpinUntil(() => server.ConnectionCount == BrowserHTTPServer.MaximumConnections, BrowsingTestSupport.Limit));
            // The thirty-third is closed at once, unanswered, even with a perfect request.
            using (var extra = await ConnectAsync(port))
            {
                try { await extra.GetStream().WriteAsync(Encoding.UTF8.GetBytes(Request(port))); }
                catch (IOException) { }
                Assert.Equal("", await ReadToEndAsync(extra));
            }
            Assert.True(started.Elapsed < TimeSpan.FromSeconds(BrowserHTTPServer.ConnectionSeconds), "The test was too slow to tell a refusal from the five-second limit.");
            // Every connection is dropped five seconds after it was accepted, without an answer.
            Assert.Equal("", await ReadToEndAsync(silent));
            Assert.Equal("", await ReadToEndAsync(half));
            Assert.True(started.Elapsed >= TimeSpan.FromSeconds(BrowserHTTPServer.ConnectionSeconds - 0.5), "Dropped after " + started.Elapsed);
            foreach (var client in idle) Assert.Equal("", await ReadToEndAsync(client));
            Assert.True(SpinWait.SpinUntil(() => server.ConnectionCount == 0, BrowsingTestSupport.Limit));
            // And the listener serves again.
            Assert.EndsWith("fine", await ExchangeAsync(port, Request(port)), StringComparison.Ordinal);

            // Locking Vault closes what is open, at once.
            using var open = await ConnectAsync(port);
            Assert.True(SpinWait.SpinUntil(() => server.ConnectionCount == 1, BrowsingTestSupport.Limit));
            var locking = System.Diagnostics.Stopwatch.StartNew();
            server.Stop();
            Assert.Equal("", await ReadToEndAsync(open));
            Assert.True(locking.Elapsed < TimeSpan.FromSeconds(BrowserHTTPServer.ConnectionSeconds - 1), "Closed only after " + locking.Elapsed);
            Assert.Equal(0, server.ConnectionCount);
        }
        finally
        {
            server.Stop();
            foreach (var client in idle) client.Dispose();
        }
    }

    [Fact]
    public async Task TestAnswerOfAHandlerThatFinishesAfterLockIsNeverSent()
    {
        var server = new BrowserHTTPServer();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        server.Handler = request =>
        {
            entered.Set();
            _ = release.Wait(BrowsingTestSupport.Limit);
            return new BrowserHTTPResponse(200, body: "secret"u8.ToArray());
        };
        var port = await server.StartAsync();
        try
        {
            using var client = await ConnectAsync(port);
            await client.GetStream().WriteAsync(Encoding.UTF8.GetBytes(Request(port)));
            Assert.True(await Task.Run(() => entered.Wait(BrowsingTestSupport.Limit)));
            server.Stop();
            release.Set();
            Assert.Equal("", await ReadToEndAsync(client));
        }
        finally
        {
            release.Set();
            server.Stop();
        }
    }
}
