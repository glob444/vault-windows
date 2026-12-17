using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;

namespace Vault.Core.Tests;

/// <summary>
/// Runs Tests/ProxyFixtures/proxy_server.py for the transport engine's tests: local HTTP, HTTPS and SOCKS5
/// proxies, each of which serves the destination itself, and listeners that record a connection that went
/// around the proxy. The script writes its own certificate and logs what it sees to events.jsonl.
/// </summary>
public sealed class TransportFixture : IAsyncLifetime
{
    public const string User = "fixture-user";
    public const string Password = "fixture-password";

    private readonly TempDirectory directory = new();
    private Process? process;

    public IReadOnlyDictionary<string, int> Ports { get; private set; } = new Dictionary<string, int>();

    /// <summary>The PEM file of the fixture's self-signed certificate, to pass as the certificate authority.</summary>
    public string Certificate { get; private set; } = "";

    public async Task InitializeAsync()
    {
        var script = Path.Combine(RepoPaths.SharedTests, "ProxyFixtures", "proxy_server.py");
        List<string> failures = [];
        foreach (var (executable, prefix) in new[] { ("python", Array.Empty<string>()), ("py", new[] { "-3" }) })
        {
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                CreateNoWindow = true,
            };
            foreach (var argument in prefix) start.ArgumentList.Add(argument);
            start.ArgumentList.Add(script);
            start.ArgumentList.Add(directory.Path);
            Process candidate;
            try
            {
                candidate = Process.Start(start) ?? throw new InvalidOperationException(executable + " did not start.");
            }
            catch (Win32Exception error)
            {
                failures.Add(executable + ": " + error.Message);
                continue;
            }
            // The script prints one line when its certificate exists and its ports are open.
            var line = await candidate.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(60));
            if (line is not null && line.StartsWith('{') && JsonNode.Parse(line) is JsonObject ready)
            {
                Ports = ready["ports"]!.AsObject().ToDictionary(pair => pair.Key, pair => pair.Value!.GetValue<int>());
                Certificate = ready["certificate"]!.GetValue<string>();
                process = candidate;
                return;
            }
            // Not a working Python (the Microsoft Store alias, for one): try the next.
            failures.Add(executable + ": no ready line (" + (line ?? "end of output") + ").");
            Stop(candidate);
        }
        throw new InvalidOperationException("Could not start Tests/ProxyFixtures/proxy_server.py. " + string.Join(" ", failures));
    }

    private static void Stop(Process candidate)
    {
        try
        {
            candidate.StandardInput.Close(); // The script ends when its input closes.
        }
        catch (IOException)
        {
            // It has already exited.
        }
        if (!candidate.WaitForExit(2000))
        {
            try
            {
                candidate.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // It exited between the check and the kill.
            }
            candidate.WaitForExit(10_000);
        }
        candidate.Dispose();
    }

    public Task DisposeAsync()
    {
        if (process is not null) Stop(process);
        directory.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>"scheme://127.0.0.1:port" of one of the fixture's proxies: http, auth, reject, https, socks, socks_auth.</summary>
    public string Proxy(string kind) =>
        (kind.StartsWith("socks", StringComparison.Ordinal) ? "socks5h" : kind == "https" ? "https" : "http") + "://127.0.0.1:" + Ports[kind];

    /// <summary>Every event the script has logged so far.</summary>
    public IReadOnlyList<JsonObject> Events()
    {
        var path = directory.File("events.jsonl");
        if (!File.Exists(path)) return [];
        string text;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var reader = new StreamReader(stream, Encoding.UTF8))
            text = reader.ReadToEnd();
        List<JsonObject> events = [];
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                if (JsonNode.Parse(line) is JsonObject item) events.Add(item);
            }
            catch (System.Text.Json.JsonException)
            {
                // A line that is still being written.
            }
        }
        return events;
    }

    public IEnumerable<JsonObject> Events(string name) => Events().Where(item => item["event"]?.GetValue<string>() == name);

    /// <summary>Waits until the script has logged <paramref name="count"/> events of one kind; fails after ten seconds.</summary>
    public async Task<IReadOnlyList<JsonObject>> WaitForEventsAsync(string name, int count)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            var found = Events(name).ToList();
            if (found.Count >= count) return found;
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"The fixture logged {found.Count} \"{name}\" events, expected {count}.");
            await Task.Delay(20);
        }
    }
}

/// <summary>Certificates for the in-process TLS servers of the transport tests, made once per test class.</summary>
public sealed class TransportCertificates : IDisposable
{
    private readonly TempDirectory directory = new();

    /// <summary>Valid for localhost, transport-test.invalid, 127.0.0.1 and ::1; trusted through <see cref="Authority"/>.</summary>
    public X509Certificate2 Server { get; }

    /// <summary>As <see cref="Server"/>, but self-signed by a key that <see cref="Authority"/> does not contain.</summary>
    public X509Certificate2 Untrusted { get; }

    /// <summary>Trusted through <see cref="Authority"/>, but valid for elsewhere.invalid only.</summary>
    public X509Certificate2 WrongName { get; }

    /// <summary>A PEM file with the certificates of <see cref="Server"/> and <see cref="WrongName"/>.</summary>
    public string Authority { get; }

    public TransportCertificates()
    {
        string[] names = ["localhost", "transport-test.invalid"];
        IPAddress[] addresses = [IPAddress.Loopback, IPAddress.IPv6Loopback];
        Server = Create("CN=transport-test", names, addresses);
        Untrusted = Create("CN=transport-untrusted", names, addresses);
        WrongName = Create("CN=transport-wrong-name", ["elsewhere.invalid"], []);
        Authority = directory.File("authority.crt");
        File.WriteAllText(Authority, Server.ExportCertificatePem() + "\n" + WrongName.ExportCertificatePem() + "\n");
    }

    private static X509Certificate2 Create(string subject, string[] names, IPAddress[] addresses)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var alternative = new SubjectAlternativeNameBuilder();
        foreach (var name in names) alternative.AddDnsName(name);
        foreach (var address in addresses) alternative.AddIpAddress(address);
        request.CertificateExtensions.Add(alternative.Build());
        // Like the Python fixture's certificate: its own authority.
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment | X509KeyUsageFlags.KeyCertSign, true));
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(2));
        // Loaded again from PKCS #12 so that Windows TLS can use the private key.
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pkcs12), null);
    }

    public void Dispose()
    {
        Server.Dispose();
        Untrusted.Dispose();
        WrongName.Dispose();
        directory.Dispose();
    }
}

/// <summary>What <see cref="IVaultTransfer.SendAsync"/> returned and left behind.</summary>
public sealed record TransportResult(int Code, int Status, string Headers, byte[] Body)
{
    public string Text => Encoding.UTF8.GetString(Body);
}

/// <summary>A request as an in-process test server read it.</summary>
public sealed record TransportReceived(string Head, byte[] Body)
{
    public string RequestLine => Head.Split("\r\n")[0];
    public string Text => Encoding.UTF8.GetString(Body);
}

/// <summary>
/// A loopback TCP server for one test. Each connection runs <c>handler</c>; when the handler returns, the
/// connection is closed. A connection that the other side breaks ends its handler quietly; any other exception
/// in a handler fails the test when the server is disposed.
/// </summary>
public sealed class TransportTestServer : IAsyncDisposable
{
    private readonly Socket listener;
    private readonly CancellationTokenSource stop = new();
    private readonly Func<Stream, CancellationToken, Task> handler;
    private readonly List<Task> connections = [];
    private readonly Task accepting;
    private int accepted;

    public TransportTestServer(Func<Stream, CancellationToken, Task> handler, bool ipv6 = false)
    {
        this.handler = handler;
        listener = new Socket(ipv6 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(ipv6 ? IPAddress.IPv6Loopback : IPAddress.Loopback, 0));
        listener.Listen(512);
        Port = ((IPEndPoint)listener.LocalEndPoint!).Port;
        accepting = Task.Run(AcceptAsync);
    }

    public int Port { get; }

    /// <summary>How many connections have arrived.</summary>
    public int Accepted => Volatile.Read(ref accepted);

    private async Task AcceptAsync()
    {
        while (true)
        {
            Socket socket;
            try
            {
                socket = await listener.AcceptAsync(stop.Token);
            }
            catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }
            Interlocked.Increment(ref accepted);
            lock (connections) connections.Add(Task.Run(() => ServeAsync(socket)));
        }
    }

    private async Task ServeAsync(Socket socket)
    {
        socket.NoDelay = true;
        await using var stream = new NetworkStream(socket, ownsSocket: true);
        try
        {
            await handler(stream, stop.Token);
        }
        catch (Exception error) when (error is IOException or SocketException or ObjectDisposedException or OperationCanceledException or AuthenticationException)
        {
            // The client went away, or the test is over.
        }
    }

    /// <summary>Waits until every connection that has arrived so far has been handled and closed; fails after 15 seconds.</summary>
    public async Task WhenIdleAsync()
    {
        Task[] running;
        lock (connections) running = [.. connections];
        await Task.WhenAll(running).WaitAsync(TimeSpan.FromSeconds(15));
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        listener.Dispose();
        await accepting;
        Task[] running;
        lock (connections) running = [.. connections];
        await Task.WhenAll(running).WaitAsync(TimeSpan.FromSeconds(15));
        stop.Dispose();
    }
}

/// <summary>Building blocks for the handlers of <see cref="TransportTestServer"/> and for calling the engine.</summary>
public static class TransportTesting
{
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    public static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    /// <summary>One transfer through the engine's public contract.</summary>
    public static async Task<TransportResult> SendAsync(string url, string proxy = "", string method = "GET", string headers = "",
        byte[]? body = null, string user = "", string password = "", int timeout = 15000, string? authority = null, IVaultTransfer? transfer = null)
    {
        var owned = transfer is null;
        transfer ??= VaultTransport.CreateTransfer();
        try
        {
            var code = await transfer.SendAsync(Bytes(url), method, Bytes(headers), body is null ? null : (ReadOnlyMemory<byte>?)body,
                proxy, Bytes(user), Bytes(password), timeout, authority).WaitAsync(Patience);
            return new TransportResult(code, transfer.Status, Encoding.Latin1.GetString(transfer.Headers.Span), transfer.Body.ToArray());
        }
        finally
        {
            if (owned) transfer.Dispose();
        }
    }

    /// <summary>Reads up to and including the empty line that ends a request or response head.</summary>
    public static async Task<string> ReadHeadAsync(Stream stream, CancellationToken token)
    {
        var head = new List<byte>();
        var one = new byte[1];
        while (true)
        {
            if (await stream.ReadAsync(one, token) == 0) throw new EndOfStreamException();
            head.Add(one[0]);
            var count = head.Count;
            if (count >= 4 && head[count - 4] == '\r' && head[count - 3] == '\n' && head[count - 2] == '\r' && head[count - 1] == '\n')
                return Encoding.Latin1.GetString(head.ToArray());
        }
    }

    public static async Task<byte[]> ReadExactAsync(Stream stream, int count, CancellationToken token)
    {
        var data = new byte[count];
        await stream.ReadExactlyAsync(data, token);
        return data;
    }

    /// <summary>Reads a request head and, when it announces one, its counted body.</summary>
    public static async Task<TransportReceived> ReadRequestAsync(Stream stream, CancellationToken token)
    {
        var head = await ReadHeadAsync(stream, token);
        var body = Array.Empty<byte>();
        foreach (var line in head.Split("\r\n"))
        {
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                body = await ReadExactAsync(stream, int.Parse(line["Content-Length:".Length..].Trim()), token);
        }
        return new TransportReceived(head, body);
    }

    /// <summary>Reads until the other side closes or breaks the connection. Fails when it has not after ten seconds.</summary>
    public static async Task UntilClosedAsync(Stream stream, CancellationToken token, int seconds = 10)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(seconds));
        var buffer = new byte[4096];
        try
        {
            while (await stream.ReadAsync(buffer, limit.Token) > 0) { }
        }
        catch (IOException)
        {
            // Reset: closed as well.
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("The engine left a connection open.");
        }
    }

    /// <summary>A handler that speaks TLS with <paramref name="certificate"/> and then runs <paramref name="inner"/>.</summary>
    public static Func<Stream, CancellationToken, Task> Tls(X509Certificate2 certificate, Func<Stream, CancellationToken, Task> inner) =>
        async (stream, token) =>
        {
            await using var tls = new SslStream(stream, leaveInnerStreamOpen: true);
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = certificate,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            }, token);
            await inner(tls, token);
        };

    /// <summary>A TLS origin that reads one request, records it and answers with <paramref name="respond"/>.</summary>
    public static Func<Stream, CancellationToken, Task> Origin(X509Certificate2 certificate, Func<Stream, TransportReceived, CancellationToken, Task> respond,
        List<TransportReceived>? received = null) =>
        Tls(certificate, async (tls, token) =>
        {
            var request = await ReadRequestAsync(tls, token);
            if (received is not null)
            {
                lock (received) received.Add(request);
            }
            await respond(tls, request, token);
        });

    /// <summary>A TLS origin that answers every request with the same bytes and closes.</summary>
    public static Func<Stream, CancellationToken, Task> Origin(X509Certificate2 certificate, string response, List<TransportReceived>? received = null) =>
        Origin(certificate, Latin1(response), received);

    public static Func<Stream, CancellationToken, Task> Origin(X509Certificate2 certificate, byte[] response, List<TransportReceived>? received = null) =>
        Origin(certificate, async (tls, _, token) => await tls.WriteAsync(response, token), received);

    public static byte[] Latin1(string text) => Encoding.Latin1.GetBytes(text);

    /// <summary>"HTTP/1.1 200 OK" with a counted body.</summary>
    public static byte[] Ok(byte[] body, string extraHeaders = "") =>
        [.. Latin1("HTTP/1.1 200 OK\r\n" + extraHeaders + "Content-Length: " + body.Length + "\r\n\r\n"), .. body];

    public static byte[] Ok(string body, string extraHeaders = "") => Ok(Bytes(body), extraHeaders);

    /// <summary>
    /// A handler for an HTTP proxy: reads the CONNECT request, records it, sends <paramref name="reply"/> and,
    /// when given, continues as <paramref name="tunnel"/> on the same connection (the proxy serves the destination itself).
    /// </summary>
    public static Func<Stream, CancellationToken, Task> HttpProxy(string reply, Func<Stream, CancellationToken, Task>? tunnel = null, List<string>? requests = null) =>
        async (stream, token) =>
        {
            var head = await ReadHeadAsync(stream, token);
            if (requests is not null)
            {
                lock (requests) requests.Add(head);
            }
            await stream.WriteAsync(Latin1(reply), token);
            if (tunnel is not null) await tunnel(stream, token);
        };

    /// <summary>What a SOCKS5 test proxy saw of one connection.</summary>
    public sealed record SocksRequest(byte[] Methods, string? User, string? Password, byte AddressType, string Host, int Port);

    /// <summary>
    /// A handler for a SOCKS5 proxy that accepts everything: no authentication, or user name and password when
    /// <paramref name="authenticate"/>. It records the request and continues as <paramref name="tunnel"/>.
    /// </summary>
    public static Func<Stream, CancellationToken, Task> SocksProxy(Func<Stream, CancellationToken, Task>? tunnel = null, List<SocksRequest>? requests = null,
        bool authenticate = false, byte[]? reply = null) =>
        async (stream, token) =>
        {
            var greeting = await ReadExactAsync(stream, 2, token);
            var methods = await ReadExactAsync(stream, greeting[1], token);
            string? user = null, password = null;
            if (authenticate)
            {
                await stream.WriteAsync(new byte[] { 5, 2 }, token);
                var version = await ReadExactAsync(stream, 2, token);
                user = Encoding.Latin1.GetString(await ReadExactAsync(stream, version[1], token));
                password = Encoding.Latin1.GetString(await ReadExactAsync(stream, (await ReadExactAsync(stream, 1, token))[0], token));
                await stream.WriteAsync(new byte[] { 1, 0 }, token);
            }
            else await stream.WriteAsync(new byte[] { 5, 0 }, token);
            var request = await ReadExactAsync(stream, 4, token);
            string host;
            switch (request[3])
            {
                case 1:
                    host = new IPAddress(await ReadExactAsync(stream, 4, token)).ToString();
                    break;
                case 4:
                    host = new IPAddress(await ReadExactAsync(stream, 16, token)).ToString();
                    break;
                default:
                    host = Encoding.Latin1.GetString(await ReadExactAsync(stream, (await ReadExactAsync(stream, 1, token))[0], token));
                    break;
            }
            var port = await ReadExactAsync(stream, 2, token);
            if (requests is not null)
            {
                lock (requests) requests.Add(new SocksRequest(methods, user, password, request[3], host, (port[0] << 8) | port[1]));
            }
            await stream.WriteAsync(reply ?? [5, 0, 0, 1, 127, 0, 0, 1, 0x01, 0xBB], token);
            if (tunnel is not null) await tunnel(stream, token);
        };

    /// <summary>The client side of a SOCKS5 CONNECT to a host name, for talking to the relay. Returns the ten reply bytes.</summary>
    public static async Task<byte[]> SocksConnectAsync(Stream stream, string host, int port, CancellationToken token = default)
    {
        await stream.WriteAsync(new byte[] { 5, 1, 0 }, token);
        var method = await ReadExactAsync(stream, 2, token).WaitAsync(Patience, token);
        Assert.Equal(new byte[] { 5, 0 }, method);
        byte[] request = [5, 1, 0, 3, (byte)host.Length, .. Encoding.ASCII.GetBytes(host), (byte)(port >> 8), (byte)port];
        await stream.WriteAsync(request, token);
        return await ReadExactAsync(stream, 10, token).WaitAsync(Patience, token);
    }

    /// <summary>Opens a TCP connection to a loopback port.</summary>
    public static async Task<NetworkStream> ConnectAsync(int port)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        var connected = false;
        try
        {
            await socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback, port)).WaitAsync(Patience);
            connected = true;
            return new NetworkStream(socket, ownsSocket: true);
        }
        finally
        {
            if (!connected) socket.Dispose();
        }
    }

    /// <summary>
    /// Reads until the connection ends and returns what came. A reset counts as the end. Fails when the
    /// connection is still open after ten seconds.
    /// </summary>
    public static async Task<byte[]> ReadToEndAsync(Stream stream, int seconds = 10)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        var all = new MemoryStream();
        var buffer = new byte[65536];
        try
        {
            int count;
            while ((count = await stream.ReadAsync(buffer, limit.Token)) > 0) all.Write(buffer, 0, count);
        }
        catch (IOException)
        {
            // Reset.
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException($"The connection was still open after {seconds} seconds.");
        }
        return all.ToArray();
    }
}
