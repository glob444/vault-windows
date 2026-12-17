using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Vault.Core;

// Managed port of Sources/VaultTransport/VaultTransport.c. The C file hands one HTTPS request to libcurl with a
// fixed set of options; this class does what libcurl does under those options: HTTP/1.1 only, a fresh
// connection for every request, no redirect followed, no cookie kept, no proxy but the one passed in.
// SendAsync returns the CURLcode libcurl would return, so that SteamNetwork.cs ports line for line.
internal sealed class ManagedTransfer : IVaultTransfer
{
    private const int BodyLimit = 8 * 1024 * 1024;
    private const int HeaderLimit = 128 * 1024;
    // libcurl's CURL_MAX_INPUT_LENGTH for string options.
    private const int InputLimit = 8_000_000;
    // libcurl's EXPECT_100_THRESHOLD and the time it waits for "100 Continue".
    private const int ExpectThreshold = 1024 * 1024;
    private const int ExpectWait = 1000;

    private readonly Lock gate = new();
    // Never disposed: Cancel may be called at any time, also after Dispose. It holds no handle.
    private readonly CancellationTokenSource cancellation = new();
    private readonly TransportBuffer body = new(BodyLimit);
    private readonly TransportBuffer headers = new(HeaderLimit);
    private volatile bool cancelled;
    private bool sending, disposed;
    private int status;

    public void Cancel()
    {
        cancelled = true;
        // On a pool thread, so that nothing that reacts to the cancellation runs on the caller's thread.
        _ = ThreadPool.QueueUserWorkItem(static source => source.Cancel(), cancellation, preferLocal: false);
    }

    public ReadOnlyMemory<byte> Body
    {
        get
        {
            lock (gate) return body.Memory;
        }
    }

    public ReadOnlyMemory<byte> Headers
    {
        get
        {
            lock (gate) return headers.Memory;
        }
    }

    public int Status => Volatile.Read(ref status);

    public Task<int> SendAsync(ReadOnlyMemory<byte> url, string method, ReadOnlyMemory<byte> headers, ReadOnlyMemory<byte>? body,
        string proxy, ReadOnlyMemory<byte> username, ReadOnlyMemory<byte> password, int timeoutMilliseconds, string? certificateAuthority)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            // The C function is not reentrant on one handle; a second call while one runs is a caller's error.
            if (sending) return Task.FromResult(TransportCode.BadFunctionArgument);
            sending = true;
        }
        // On the thread pool: no part of the transfer runs on, or returns to, the caller's thread.
        return Task.Run(() => RunAsync(url, method, headers, body, proxy, username, password, timeoutMilliseconds, certificateAuthority));
    }

    private async Task<int> RunAsync(ReadOnlyMemory<byte> url, string method, ReadOnlyMemory<byte> requestHeaders, ReadOnlyMemory<byte>? requestBody,
        string proxy, ReadOnlyMemory<byte> username, ReadOnlyMemory<byte> password, int timeoutMilliseconds, string? certificateAuthority)
    {
        try
        {
            return await SendCoreAsync(url, method, requestHeaders, requestBody, proxy, username, password, timeoutMilliseconds, certificateAuthority);
        }
        catch (TransportException error)
        {
            return error.Code;
        }
        catch (OperationCanceledException)
        {
            // Only the transfer's own token ends an await: cancelled by the owner, or out of time.
            return cancelled ? TransportCode.AbortedByCallback : TransportCode.OperationTimedOut;
        }
        finally
        {
            lock (gate)
            {
                sending = false;
                if (disposed) EraseBuffers();
            }
        }
    }

    private void EraseBuffers()
    {
        body.Erase();
        headers.Erase();
    }

    private sealed class BufferSink(ManagedTransfer owner, TransportBuffer buffer) : ITransportSink
    {
        public void Write(ReadOnlySpan<byte> data)
        {
            bool stored;
            lock (owner.gate) stored = buffer.Append(data);
            // The C receive callback returns 0 and libcurl stops with CURLE_WRITE_ERROR.
            if (!stored) throw new TransportException(TransportCode.WriteError);
        }
    }

    private static bool IsToken(string method)
    {
        if (method.Length == 0) return false;
        foreach (var c in method)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c, StringComparison.Ordinal))) return false;
        }
        return true;
    }

    private async Task<int> SendCoreAsync(ReadOnlyMemory<byte> url, string method, ReadOnlyMemory<byte> requestHeaders, ReadOnlyMemory<byte>? requestBody,
        string proxy, ReadOnlyMemory<byte> username, ReadOnlyMemory<byte> password, int timeoutMilliseconds, string? certificateAuthority)
    {
        if (cancelled) return TransportCode.AbortedByCallback;
        // Defense in depth: callers cannot request a locally resolved SOCKS variant.
        if (proxy is null || (proxy.Length > 0 && !TransportRoute.HasAcceptedScheme(proxy))) return TransportCode.BadFunctionArgument;
        // What libcurl's option setters refuse, and what a C string cannot express: the C caller could never
        // pass a NUL inside the URL, the headers or a credential, so one here is refused instead of cut off.
        if (timeoutMilliseconds < 0 || method is null || !IsToken(method)) return TransportCode.BadFunctionArgument;
        if (url.Length > InputLimit || requestHeaders.Length > InputLimit || username.Length > InputLimit || password.Length > InputLimit)
            return TransportCode.BadFunctionArgument;
        if (url.Span.Contains((byte)0) || requestHeaders.Span.Contains((byte)0) || username.Span.Contains((byte)0) || password.Span.Contains((byte)0))
            return TransportCode.BadFunctionArgument;
        var request = new RequestPlan(requestHeaders.Span, requestBody?.Length);
        if (!request.Valid) return TransportCode.BadFunctionArgument;

        byte[] head = [];
        byte[] retryHead = [];
        TransportUrl? target = null;
        using var credentials = new TransportCredentials(username.Span, password.Span);
        using var deadline = new TransportDeadline(cancellation.Token);
        try
        {
            target = TransportUrl.Parse(url.Span);
            // libcurl URL-decodes the proxy credentials when it sets up a connection and fails on "%00".
            if (!credentials.Valid) return TransportCode.UrlMalformat;
            var route = TransportRoute.Parse(proxy);
            if (route is null) return TransportCode.CouldntResolveProxy;
            // The request head is composed now, in pinned memory: from here on the caller's URL and header bytes
            // are not read again.
            head = request.Compose(method, target, requestHeaders.Span, allowExpect: true);
            if (request.Waits) retryHead = request.Compose(method, target, requestHeaders.Span, allowExpect: false);

            // CURLOPT_CONNECTTIMEOUT_MS: the smaller of the timeout and 8000 ms; 0 means libcurl's default of 300 s.
            // It covers name resolution, the TCP connection, the proxy handshake and every TLS handshake.
            long connectLimit = timeoutMilliseconds == 0 ? 300_000 : Math.Min(timeoutMilliseconds, 8000);
            var headerSink = new BufferSink(this, headers);
            var bodySink = new BufferSink(this, body);
            var waits = request.Waits;
            while (true)
            {
                var allowed = timeoutMilliseconds == 0 ? connectLimit : Math.Min(connectLimit, timeoutMilliseconds - deadline.Elapsed);
                deadline.LimitFromNow(allowed);
                var stream = await TransportConnector.OpenAsync(route, target.Endpoint, credentials, certificateAuthority, headerSink,
                    Environment.TickCount64 + allowed, deadline.Token);
                TransportChannel? channel = null;
                bool again;
                try
                {
                    stream = await TransportTls.HandshakeAsync(stream, target.Endpoint, certificateAuthority, deadline.Token);
                    // Connected: from here the total timeout alone applies (CURLOPT_TIMEOUT_MS; 0 is none).
                    if (timeoutMilliseconds == 0) deadline.Unlimited();
                    else deadline.LimitFromNow(timeoutMilliseconds - deadline.Elapsed);
                    channel = new TransportChannel(stream);
                    again = await ExchangeAsync(channel, waits || retryHead.Length == 0 ? head : retryHead, requestBody, waits,
                        string.Equals(method, "HEAD", StringComparison.Ordinal), headerSink, bodySink, deadline.Token);
                }
                finally
                {
                    // The connection first, so that a read still under way ends before its buffer is erased.
                    await stream.DisposeAsync();
                    channel?.Dispose();
                }
                if (!again) return TransportCode.Ok;
                // "417 Expectation Failed": once more on a new connection, without waiting for "100 Continue".
                waits = false;
            }
        }
        finally
        {
            TransportSecret.Erase(head);
            TransportSecret.Erase(retryHead);
            TransportSecret.Erase(target?.Target);
        }
    }

    /// <summary>
    /// Sends the request and reads the response on an established connection. Returns true when the server
    /// answered "417 Expectation Failed" to an "Expect: 100-continue" and the request must be sent again without
    /// waiting.
    /// </summary>
    private async Task<bool> ExchangeAsync(TransportChannel channel, byte[] head, ReadOnlyMemory<byte>? requestBody, bool waits, bool headRequest,
        ITransportSink headerSink, ITransportSink bodySink, CancellationToken token)
    {
        using var reader = new TransportResponseReader(channel, headerSink, headRequest);
        await TransportIo.WriteAsync(channel.Stream, head, TransportCode.SendError, token);
        var final = 0;
        var sendBody = requestBody is { Length: > 0 };
        if (waits && sendBody)
        {
            // libcurl sends the body when "100 Continue" arrives or after one second, whichever is first. A final
            // answer in that time stands for itself: the body is not sent.
            var started = Environment.TickCount64;
            while (final == 0)
            {
                if (channel.Buffered.IsEmpty)
                {
                    var remaining = ExpectWait - (Environment.TickCount64 - started);
                    if (remaining <= 0) break;
                    var fill = channel.BeginFill(token);
                    if (!fill.IsCompleted)
                    {
                        using var pause = CancellationTokenSource.CreateLinkedTokenSource(token);
                        _ = await Task.WhenAny(fill, Task.Delay(TimeSpan.FromMilliseconds(remaining), pause.Token));
                        pause.Cancel();
                        token.ThrowIfCancellationRequested();
                        if (!fill.IsCompleted) break;
                    }
                }
                var code = await reader.ReadBlockAsync(token);
                if (code == 100) break;
                if (code >= 200) final = code;
            }
            if (final == 417) return true;
            if (final != 0) sendBody = false;
        }
        if (sendBody) await TransportIo.WriteAsync(channel.Stream, requestBody!.Value, TransportCode.SendError, token);
        while (final < 200) final = await reader.ReadBlockAsync(token);
        await reader.ReadBodyAsync(bodySink, token);
        // curl_easy_getinfo(CURLINFO_RESPONSE_CODE) after CURLE_OK.
        Volatile.Write(ref status, final);
        return false;
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            // A transfer still under way is stopped and erases the buffers when it has ended.
            if (!sending) EraseBuffers();
        }
        Cancel();
    }

    /// <summary>
    /// The request as libcurl composes it from CURLOPT_HTTPHEADER (http.c, <c>Curl_add_custom_headers</c> and the
    /// headers libcurl adds itself unless a custom header of the same name replaces them).
    /// </summary>
    private readonly struct RequestPlan
    {
        private readonly int? bodyLength;
        private readonly bool customAccept, customAcceptEncoding, customContentLength, customContentType, customExpect;

        public RequestPlan(ReadOnlySpan<byte> lines, int? bodyLength)
        {
            this.bodyLength = bodyLength;
            Valid = true;
            var expectContinue = false;
            foreach (var range in lines.Split((byte)'\n'))
            {
                var line = lines[range];
                if (line.IsEmpty) continue; // strtok_r skips empty lines.
                // A carriage return inside a header line would end the line early on the wire.
                if (line.Contains((byte)'\r')) Valid = false;
                // libcurl would send the body chunked; this engine sends a counted body only.
                if (Names(line, "Transfer-Encoding"u8)) Valid = false;
                customAccept |= Names(line, "Accept"u8);
                customAcceptEncoding |= Names(line, "Accept-Encoding"u8);
                customContentLength |= Names(line, "Content-Length"u8);
                customContentType |= Names(line, "Content-Type"u8);
                if (!customExpect && Names(line, "Expect"u8))
                {
                    customExpect = true;
                    expectContinue = TransportText.HeaderContains(line, "Expect:"u8, "100-continue"u8);
                }
            }
            Waits = bodyLength is not null && (customExpect ? expectContinue : bodyLength > ExpectThreshold);
        }

        public bool Valid { get; }

        /// <summary>True when the request announces "Expect: 100-continue" and so waits before sending its body.</summary>
        public bool Waits { get; }

        /// <summary>libcurl's <c>Curl_checkheaders</c>: the line is the header <paramref name="name"/>, ended by ":" or ";".</summary>
        private static bool Names(ReadOnlySpan<byte> line, ReadOnlySpan<byte> name) =>
            line.Length > name.Length && TransportText.HasPrefix(line, name) && line[name.Length] is (byte)':' or (byte)';';

        /// <summary>The request line and headers, ending with the empty line, in a pinned buffer the caller erases.</summary>
        public byte[] Compose(string method, TransportUrl target, ReadOnlySpan<byte> lines, bool allowExpect)
        {
            var writer = new HeadWriter();
            try
            {
                writer.AppendText(method);
                writer.Append(" "u8);
                writer.Append(target.Target);
                writer.Append(" HTTP/1.1\r\n"u8);
                var hostSent = false;
                var hasCustomHost = false;
                foreach (var range in lines.Split((byte)'\n'))
                {
                    var line = lines[range];
                    if (!Names(line, "Host"u8)) continue;
                    hasCustomHost = true;
                    // The first custom Host header takes the place of libcurl's own; an empty one removes it.
                    if (!TransportText.EqualsIgnoreCase(line, "Host:"u8))
                    {
                        writer.Append("Host:"u8);
                        writer.Append(line[5..]);
                        writer.Append("\r\n"u8);
                        hostSent = true;
                    }
                    break;
                }
                if (!hasCustomHost)
                {
                    writer.Append("Host: "u8);
                    writer.AppendText(target.Endpoint.HostHeader(443));
                    writer.Append("\r\n"u8);
                    hostSent = true;
                }
                if (!customAccept) writer.Append("Accept: */*\r\n"u8);
                // CURLOPT_ACCEPT_ENCODING "": every encoding this build decodes, in libcurl's order.
                if (!customAcceptEncoding) writer.Append("Accept-Encoding: deflate, gzip\r\n"u8);

                foreach (var range in lines.Split((byte)'\n'))
                {
                    var line = lines[range];
                    if (line.IsEmpty) continue;
                    var separator = line.IndexOf((byte)':');
                    var semicolon = false;
                    if (separator < 0)
                    {
                        // "Name;" is how a header with an empty value is asked for; it is sent as "Name:".
                        separator = line.IndexOf((byte)';');
                        if (separator < 0) continue;
                        var after = separator + 1;
                        while (after < line.Length && TransportText.IsSpace(line[after])) after++;
                        if (after < line.Length) continue;
                        semicolon = line[^1] == ';';
                    }
                    // A colon is required, and not as the first character.
                    if (separator <= 0) continue;
                    var value = separator + 1;
                    while (value < line.Length && TransportText.IsSpace(line[value])) value++;
                    // Only sent when the value is not blank, or the header was asked for with a semicolon.
                    if (value >= line.Length && !semicolon) continue;
                    // A Host header was sent already; a second one must not follow.
                    if (hostSent && TransportText.HasPrefix(line, semicolon ? "Host;"u8 : "Host:"u8)) continue;
                    if (semicolon)
                    {
                        writer.Append(line[..^1]);
                        writer.Append(":"u8);
                    }
                    else writer.Append(line);
                    writer.Append("\r\n"u8);
                }

                if (bodyLength is { } length)
                {
                    // CURLOPT_POSTFIELDS: a counted body of type application/x-www-form-urlencoded unless the
                    // caller's headers say otherwise.
                    if (!customContentLength)
                    {
                        writer.Append("Content-Length: "u8);
                        writer.AppendText(length.ToString(CultureInfo.InvariantCulture));
                        writer.Append("\r\n"u8);
                    }
                    if (!customContentType) writer.Append("Content-Type: application/x-www-form-urlencoded\r\n"u8);
                    if (!customExpect && allowExpect && length > ExpectThreshold) writer.Append("Expect: 100-continue\r\n"u8);
                }
                writer.Append("\r\n"u8);
                return writer.ToArray();
            }
            finally
            {
                writer.Dispose();
            }
        }
    }

    /// <summary>Collects the request head in pinned memory that is erased whenever it moves.</summary>
    private ref struct HeadWriter
    {
        private byte[] buffer;
        private int length;

        public HeadWriter()
        {
            buffer = TransportSecret.Allocate(1024);
            length = 0;
        }

        public void Append(scoped ReadOnlySpan<byte> data)
        {
            if (length + data.Length > buffer.Length)
            {
                var grown = TransportSecret.Allocate(Math.Max(buffer.Length * 2, length + data.Length));
                buffer.AsSpan(0, length).CopyTo(grown);
                CryptographicOperations.ZeroMemory(buffer);
                buffer = grown;
            }
            data.CopyTo(buffer.AsSpan(length));
            length += data.Length;
        }

        /// <summary>Appends ASCII text that is not secret: the method, the host, a number.</summary>
        public void AppendText(string text)
        {
            Span<byte> bytes = text.Length <= 512 ? stackalloc byte[512] : new byte[text.Length];
            Append(bytes[..Encoding.ASCII.GetBytes(text, bytes)]);
        }

        public readonly byte[] ToArray() => TransportSecret.Copy(buffer.AsSpan(0, length));

        public void Dispose()
        {
            CryptographicOperations.ZeroMemory(buffer);
            length = 0;
        }
    }
}
