using System.Buffers.Text;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Vault.Core;

/// <summary>
/// Proxy credentials in pinned memory, in the two forms libcurl uses: as given for an HTTP proxy's Basic
/// authorization, and percent-decoded for a SOCKS5 proxy (libcurl URL-decodes CURLOPT_PROXYUSERNAME and
/// CURLOPT_PROXYPASSWORD for the SOCKS5 sub-negotiation). No managed string is ever made of them.
/// </summary>
internal sealed class TransportCredentials : IDisposable
{
    private readonly byte[] username, password, socksUsername, socksPassword;
    private int socksUsernameLength, socksPasswordLength;

    public TransportCredentials(ReadOnlySpan<byte> username, ReadOnlySpan<byte> password)
    {
        this.username = TransportSecret.Copy(username);
        this.password = TransportSecret.Copy(password);
        socksUsername = TransportSecret.Allocate(username.Length);
        socksPassword = TransportSecret.Allocate(password.Length);
        Valid = Decode(username, socksUsername, out socksUsernameLength) && Decode(password, socksPassword, out socksPasswordLength);
    }

    /// <summary>False when a credential decodes to a NUL byte ("%00"), which libcurl refuses with CURLE_URL_MALFORMAT.</summary>
    public bool Valid { get; }

    public ReadOnlySpan<byte> Username => username;
    public ReadOnlySpan<byte> Password => password;
    public ReadOnlySpan<byte> SocksUsername => socksUsername.AsSpan(0, socksUsernameLength);
    public ReadOnlySpan<byte> SocksPassword => socksPassword.AsSpan(0, socksPasswordLength);

    /// <summary>Port of libcurl's <c>Curl_urldecode(…, REJECT_ZERO)</c>: "%XX" becomes one byte, anything else stays.</summary>
    private static bool Decode(ReadOnlySpan<byte> source, Span<byte> target, out int length)
    {
        length = 0;
        var index = 0;
        while (index < source.Length)
        {
            var value = source[index];
            if (value == '%' && source.Length - index > 2 && char.IsAsciiHexDigit((char)source[index + 1]) && char.IsAsciiHexDigit((char)source[index + 2]))
            {
                value = (byte)((HexValue(source[index + 1]) << 4) | HexValue(source[index + 2]));
                index += 3;
            }
            else index++;
            if (value == 0) return false;
            target[length++] = value;
        }
        return true;
    }

    private static int HexValue(byte digit) => digit <= '9' ? digit - '0' : (digit | 0x20) - 'a' + 10;

    public void Dispose()
    {
        TransportSecret.Erase(username);
        TransportSecret.Erase(password);
        TransportSecret.Erase(socksUsername);
        TransportSecret.Erase(socksPassword);
        socksUsernameLength = 0;
        socksPasswordLength = 0;
    }
}

/// <summary>
/// Reads and writes on a stream with every failure turned into the libcurl code of the current phase.
/// Cancellation and deadlines surface as <see cref="OperationCanceledException"/> for the owner to name.
/// </summary>
internal static class TransportIo
{
    public static async ValueTask WriteAsync(Stream stream, ReadOnlyMemory<byte> data, int failure, CancellationToken token)
    {
        try
        {
            await stream.WriteAsync(data, token);
        }
        catch (IOException)
        {
            token.ThrowIfCancellationRequested();
            throw new TransportException(failure);
        }
        catch (SocketException)
        {
            token.ThrowIfCancellationRequested();
            throw new TransportException(failure);
        }
        catch (ObjectDisposedException)
        {
            token.ThrowIfCancellationRequested();
            throw new TransportException(failure);
        }
    }

    /// <summary>Reads some bytes; 0 at the end of the stream.</summary>
    public static async ValueTask<int> ReadAsync(Stream stream, Memory<byte> target, int failure, CancellationToken token)
    {
        try
        {
            return await stream.ReadAsync(target, token);
        }
        catch (IOException)
        {
            token.ThrowIfCancellationRequested();
            throw new TransportException(failure);
        }
        catch (SocketException)
        {
            token.ThrowIfCancellationRequested();
            throw new TransportException(failure);
        }
        catch (ObjectDisposedException)
        {
            token.ThrowIfCancellationRequested();
            throw new TransportException(failure);
        }
    }

    /// <summary>Fills <paramref name="target"/> and never reads past it. The end of the stream is a failure.</summary>
    public static async ValueTask ReadExactAsync(Stream stream, Memory<byte> target, int failure, CancellationToken token)
    {
        while (!target.IsEmpty)
        {
            var count = await ReadAsync(stream, target, failure, token);
            if (count == 0) throw new TransportException(failure);
            target = target[count..];
        }
    }
}

/// <summary>
/// Buffered reading for the HTTP parsers. One read may be started ahead and awaited later, which is how the
/// transfer waits for "100 Continue" without giving up the bytes that arrive meanwhile.
/// </summary>
internal sealed class TransportChannel(Stream stream) : IDisposable
{
    private readonly byte[] buffer = TransportSecret.Allocate(16384);
    private int start, end;
    private Task<int>? pending;

    public Stream Stream => stream;

    /// <summary>The libcurl code for a failed read.</summary>
    public int ReceiveFailure { get; set; } = TransportCode.RecvError;

    /// <summary>The bytes read and not yet consumed.</summary>
    public ReadOnlySpan<byte> Buffered => buffer.AsSpan(start, end - start);

    public void Consume(int count)
    {
        start += count;
        if (start == end && pending is null) start = end = 0;
    }

    /// <summary>Starts a read unless one is under way. The task is consumed by <see cref="FillAsync"/>.</summary>
    public Task<int> BeginFill(CancellationToken token)
    {
        if (pending is not null) return pending;
        if (start == end) start = end = 0;
        else if (end == buffer.Length)
        {
            if (start == 0) throw new InvalidOperationException("The transport read buffer is full of unconsumed data.");
            buffer.AsSpan(start, end - start).CopyTo(buffer);
            end -= start;
            start = 0;
        }
        pending = stream.ReadAsync(buffer.AsMemory(end), token).AsTask();
        return pending;
    }

    /// <summary>Waits for more bytes. False at the end of the stream.</summary>
    public async ValueTask<bool> FillAsync(CancellationToken token)
    {
        var read = BeginFill(token);
        int count;
        try
        {
            count = await read;
        }
        catch (IOException)
        {
            token.ThrowIfCancellationRequested();
            throw new TransportException(ReceiveFailure);
        }
        catch (SocketException)
        {
            token.ThrowIfCancellationRequested();
            throw new TransportException(ReceiveFailure);
        }
        catch (ObjectDisposedException)
        {
            token.ThrowIfCancellationRequested();
            throw new TransportException(ReceiveFailure);
        }
        pending = null;
        end += count;
        return count > 0;
    }

    /// <summary>
    /// Erases the buffer. The stream is the owner's: it must already be closed when a read is still under way,
    /// so that the read ends; its failure is taken here, where nobody else will ask for it.
    /// </summary>
    public void Dispose()
    {
        _ = pending?.ContinueWith(static task => _ = task.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        TransportSecret.Erase(buffer);
        start = end = 0;
    }
}

/// <summary>
/// A tunnel whose first bytes were already read together with the proxy's CONNECT reply: those are served
/// first, then the stream beneath.
/// </summary>
internal sealed class TransportTunnelStream(Stream inner, byte[] prefix) : Stream
{
    private int offset;

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    private int TakePrefix(Span<byte> target)
    {
        var count = Math.Min(target.Length, prefix.Length - offset);
        prefix.AsSpan(offset, count).CopyTo(target);
        offset += count;
        if (offset == prefix.Length) TransportSecret.Erase(prefix);
        return count;
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer) =>
        offset < prefix.Length && !buffer.IsEmpty ? TakePrefix(buffer) : inner.Read(buffer);

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        offset < prefix.Length && !buffer.IsEmpty ? new ValueTask<int>(TakePrefix(buffer.Span)) : inner.ReadAsync(buffer, cancellationToken);

    public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
    public override void Write(ReadOnlySpan<byte> buffer) => inner.Write(buffer);

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        inner.WriteAsync(buffer, offset, count, cancellationToken);

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
        inner.WriteAsync(buffer, cancellationToken);

    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            TransportSecret.Erase(prefix);
            inner.Dispose();
        }
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        TransportSecret.Erase(prefix);
        await inner.DisposeAsync();
        GC.SuppressFinalize(this);
    }
}

/// <summary>TLS as the C code configures libcurl: TLS 1.2 or later, certificate and host name always verified.</summary>
internal static class TransportTls
{
    /// <summary>
    /// Wraps <paramref name="inner"/> in TLS with <paramref name="peer"/>. On failure <paramref name="inner"/> is
    /// closed and a <see cref="TransportException"/> says why: CURLE_SSL_CACERT_BADFILE for an unusable
    /// <paramref name="certificateAuthority"/> file, CURLE_PEER_FAILED_VERIFICATION when the certificate chain or
    /// the host name does not verify, CURLE_SSL_CONNECT_ERROR for every other handshake failure.
    /// </summary>
    public static async Task<SslStream> HandshakeAsync(Stream inner, TransportEndpoint peer, string? certificateAuthority, CancellationToken token)
    {
        X509Certificate2Collection? roots = null;
        var tls = new SslStream(inner, leaveInnerStreamOpen: false);
        var established = false;
        try
        {
            // The peer is verified without any connection of its own: no revocation query and no download of
            // missing intermediate certificates, which would leave this PC outside the account's proxy.
            var policy = new X509ChainPolicy
            {
                RevocationMode = X509RevocationMode.NoCheck,
                DisableCertificateDownloads = true,
            };
            if (certificateAuthority is not null)
            {
                // CURLOPT_CAINFO replaces the system's roots: only the file's certificates are trusted.
                roots = LoadRoots(certificateAuthority);
                policy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                policy.CustomTrustStore.AddRange(roots);
            }
            var rejected = false;
            var options = new SslClientAuthenticationOptions
            {
                TargetHost = peer.TlsName,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                ApplicationProtocols = [SslApplicationProtocol.Http11],
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                CertificateChainPolicy = policy,
                // Every transfer is a fresh session, as with libcurl's fresh handle: a resumed session would let a
                // server link two connections of one PC that arrive through different proxies.
                AllowTlsResume = false,
                RemoteCertificateValidationCallback = (_, _, _, errors) =>
                {
                    if (errors == SslPolicyErrors.None) return true;
                    rejected = true;
                    return false;
                },
            };
            try
            {
                await tls.AuthenticateAsClientAsync(options, token);
            }
            catch (AuthenticationException)
            {
                token.ThrowIfCancellationRequested();
                throw new TransportException(rejected ? TransportCode.PeerFailedVerification : TransportCode.SslConnectError);
            }
            catch (IOException)
            {
                token.ThrowIfCancellationRequested();
                throw new TransportException(TransportCode.SslConnectError);
            }
            catch (SocketException)
            {
                token.ThrowIfCancellationRequested();
                throw new TransportException(TransportCode.SslConnectError);
            }
            catch (ObjectDisposedException)
            {
                token.ThrowIfCancellationRequested();
                throw new TransportException(TransportCode.SslConnectError);
            }
            catch (ArgumentException)
            {
                // The name is not one a certificate could be checked against (an empty or over-long label).
                throw new TransportException(TransportCode.PeerFailedVerification);
            }
            established = true;
            return tls;
        }
        finally
        {
            if (roots is not null)
            {
                foreach (var root in roots) root.Dispose();
            }
            if (!established) await tls.DisposeAsync();
        }
    }

    private static X509Certificate2Collection LoadRoots(string path)
    {
        var roots = new X509Certificate2Collection();
        try
        {
            roots.ImportFromPem(File.ReadAllText(path));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or ArgumentException or NotSupportedException)
        {
            foreach (var root in roots) root.Dispose();
            throw new TransportException(TransportCode.SslCacertBadFile);
        }
        if (roots.Count == 0) throw new TransportException(TransportCode.SslCacertBadFile);
        return roots;
    }
}

/// <summary>
/// Opens the byte pipe to a destination: straight, or through the one proxy of the route. On a proxy route this
/// PC resolves only the proxy's own host name; the destination's name travels to the proxy as text.
/// </summary>
internal static class TransportConnector
{
    /// <summary>
    /// Returns a stream whose bytes go to and come from <paramref name="destination"/>. The caller owns it;
    /// closing it closes everything beneath. <paramref name="connectHeaders"/> receives an HTTP proxy's reply
    /// lines, as libcurl passes them to the header callback. <paramref name="deadline"/> is the
    /// <see cref="Environment.TickCount64"/> at which <paramref name="token"/> fires for the connect phase.
    /// Throws <see cref="TransportException"/> with the libcurl code of the failure.
    /// </summary>
    public static async Task<Stream> OpenAsync(TransportRoute route, TransportEndpoint destination, TransportCredentials credentials,
        string? certificateAuthority, ITransportSink? connectHeaders, long deadline, CancellationToken token)
    {
        var firstHop = route.Endpoint ?? destination;
        var addresses = await ResolveAsync(firstHop,
            route.Kind == TransportProxyKind.Direct ? TransportCode.CouldntResolveHost : TransportCode.CouldntResolveProxy, token);
        var socket = await ConnectAsync(addresses, firstHop.Port, deadline, token);
        Stream stream = new NetworkStream(socket, ownsSocket: true);
        var opened = false;
        try
        {
            switch (route.Kind)
            {
                case TransportProxyKind.Socks5:
                    await Socks5Async(stream, destination, credentials, token);
                    break;
                case TransportProxyKind.Http:
                    stream = await TunnelAsync(stream, destination, credentials, connectHeaders, token);
                    break;
                case TransportProxyKind.Https:
                    // The proxy itself is verified, against the same roots as the destination.
                    stream = await TransportTls.HandshakeAsync(stream, firstHop, certificateAuthority, token);
                    stream = await TunnelAsync(stream, destination, credentials, connectHeaders, token);
                    break;
                default:
                    break;
            }
            opened = true;
            return stream;
        }
        finally
        {
            if (!opened) await stream.DisposeAsync();
        }
    }

    private static async Task<IPAddress[]> ResolveAsync(TransportEndpoint endpoint, int failure, CancellationToken token)
    {
        if (endpoint.Kind != TransportHostKind.Name) return [new IPAddress(endpoint.Address)];
        var host = endpoint.Host;
        // libcurl answers "localhost" and every name under ".localhost" itself, IPv6 first.
        if (IsLocalhost(host)) return Socket.OSSupportsIPv6 ? [IPAddress.IPv6Loopback, IPAddress.Loopback] : [IPAddress.Loopback];
        IPAddress[] addresses;
        try
        {
            addresses = await Dns.GetHostAddressesAsync(host, token);
        }
        catch (SocketException)
        {
            token.ThrowIfCancellationRequested();
            throw new TransportException(failure);
        }
        catch (ArgumentException)
        {
            // Not a name the resolver takes (too long, for one).
            throw new TransportException(failure);
        }
        addresses = [.. addresses.Where(address => address.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)];
        return addresses.Length == 0 ? throw new TransportException(failure) : addresses;
    }

    private static bool IsLocalhost(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host.Equals("localhost.", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".localhost.", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// libcurl's connection race: the addresses of the first family in turn and, 200 ms later or as soon as those
    /// have failed, the addresses of the other family. The first connection wins; none is CURLE_COULDNT_CONNECT.
    /// </summary>
    private static async Task<Socket> ConnectAsync(IPAddress[] addresses, int port, long deadline, CancellationToken token)
    {
        var family = addresses[0].AddressFamily;
        IPAddress[] primary = [.. addresses.Where(address => address.AddressFamily == family)];
        IPAddress[] secondary = [.. addresses.Where(address => address.AddressFamily != family)];
        using var race = CancellationTokenSource.CreateLinkedTokenSource(token);
        var attempts = new List<Task<Socket?>>(2) { AttemptAsync(primary, port, deadline, race.Token) };
        Socket? winner = null;
        try
        {
            if (secondary.Length > 0)
            {
                var head = attempts[0];
                _ = await Task.WhenAny(head, Task.Delay(200, race.Token));
                token.ThrowIfCancellationRequested();
                if (!(head.IsCompletedSuccessfully && head.Result is not null)) attempts.Add(AttemptAsync(secondary, port, deadline, race.Token));
            }
            var open = new List<Task<Socket?>>(attempts);
            while (open.Count > 0 && winner is null)
            {
                var done = await Task.WhenAny(open);
                _ = open.Remove(done);
                winner = await done;
            }
        }
        finally
        {
            race.Cancel();
            foreach (var attempt in attempts)
            {
                Socket? other = null;
                try
                {
                    other = await attempt;
                }
                catch (OperationCanceledException)
                {
                    // The loser of the race, stopped above: it has closed its own socket.
                }
                if (other is not null && !ReferenceEquals(other, winner)) other.Dispose();
            }
        }
        return winner ?? throw new TransportException(TransportCode.CouldntConnect);
    }

    private static async Task<Socket?> AttemptAsync(IPAddress[] addresses, int port, long deadline, CancellationToken token)
    {
        for (var index = 0; index < addresses.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            Socket? socket = null;
            var connected = false;
            try
            {
                socket = new Socket(addresses[index].AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                using var single = CancellationTokenSource.CreateLinkedTokenSource(token);
                // libcurl allows an address half of the time that is left when another address of its family follows.
                if (index + 1 < addresses.Length) single.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(1, (deadline - Environment.TickCount64) / 2)));
                await socket.ConnectAsync(new IPEndPoint(addresses[index], port), single.Token);
                connected = true;
                return socket;
            }
            catch (SocketException)
            {
                // Refused or unreachable: the next address, if any.
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                // This address used up its share of the time: the next address.
            }
            finally
            {
                if (!connected) socket?.Dispose();
            }
        }
        return null;
    }

    /// <summary>
    /// The client side of SOCKS5 as libcurl's socks.c speaks it for socks5h://: the proxy is given the host name
    /// and resolves it. Every failure is CURLE_PROXY.
    /// </summary>
    private static async Task Socks5Async(Stream stream, TransportEndpoint destination, TransportCredentials credentials, CancellationToken token)
    {
        const int failure = TransportCode.Proxy;
        // The name must fit SOCKS5's one length byte; libcurl refuses before it sends anything.
        if (destination.Kind == TransportHostKind.Name && destination.Host.Length > 255) throw new TransportException(failure);
        var buffer = TransportSecret.Allocate(600);
        try
        {
            // Offer "no authentication" and "user name and password". (A libcurl built with GSS-API, as on macOS,
            // also offers method 1; this engine cannot perform it and so does not offer it.)
            buffer[0] = 5;
            buffer[1] = 2;
            buffer[2] = 0;
            buffer[3] = 2;
            await TransportIo.WriteAsync(stream, buffer.AsMemory(0, 4), failure, token);
            await TransportIo.ReadExactAsync(stream, buffer.AsMemory(0, 2), failure, token);
            if (buffer[0] != 5) throw new TransportException(failure);
            if (buffer[1] == 2)
            {
                int userLength = credentials.SocksUsername.Length, passwordLength = credentials.SocksPassword.Length;
                if (userLength > 255 || passwordLength > 255) throw new TransportException(failure);
                var length = 0;
                buffer[length++] = 1;
                buffer[length++] = (byte)userLength;
                credentials.SocksUsername.CopyTo(buffer.AsSpan(length));
                length += userLength;
                buffer[length++] = (byte)passwordLength;
                credentials.SocksPassword.CopyTo(buffer.AsSpan(length));
                length += passwordLength;
                await TransportIo.WriteAsync(stream, buffer.AsMemory(0, length), failure, token);
                CryptographicOperations.ZeroMemory(buffer);
                await TransportIo.ReadExactAsync(stream, buffer.AsMemory(0, 2), failure, token);
                // libcurl ignores the version byte of this reply and looks at the status only.
                if (buffer[1] != 0) throw new TransportException(failure);
            }
            else if (buffer[1] != 0) throw new TransportException(failure);

            var request = 0;
            buffer[request++] = 5;
            buffer[request++] = 1; // CONNECT
            buffer[request++] = 0;
            switch (destination.Kind)
            {
                case TransportHostKind.IPv6:
                    buffer[request++] = 4;
                    destination.Address.CopyTo(buffer.AsSpan(request));
                    request += 16;
                    break;
                case TransportHostKind.IPv4:
                    buffer[request++] = 1;
                    destination.Address.CopyTo(buffer.AsSpan(request));
                    request += 4;
                    break;
                default:
                    buffer[request++] = 3;
                    buffer[request++] = (byte)destination.Host.Length;
                    request += Encoding.ASCII.GetBytes(destination.Host, buffer.AsSpan(request));
                    break;
            }
            buffer[request++] = (byte)(destination.Port >> 8);
            buffer[request++] = (byte)destination.Port;
            await TransportIo.WriteAsync(stream, buffer.AsMemory(0, request), failure, token);

            // libcurl reads ten bytes, the length of a reply with an IPv4 address, and then what a longer address needs.
            await TransportIo.ReadExactAsync(stream, buffer.AsMemory(0, 10), failure, token);
            if (buffer[0] != 5 || buffer[1] != 0) throw new TransportException(failure);
            var expected = buffer[3] switch
            {
                1 => 10,
                3 => 5 + buffer[4] + 2,
                4 => 22,
                _ => throw new TransportException(failure),
            };
            if (expected > 10) await TransportIo.ReadExactAsync(stream, buffer.AsMemory(10, expected - 10), failure, token);
        }
        finally
        {
            TransportSecret.Erase(buffer);
        }
    }

    /// <summary><c>sscanf</c>'s "%d": optional white space, an optional sign, digits. False when there is no digit.</summary>
    private static bool ScanInteger(ref ReadOnlySpan<byte> text, out int value)
    {
        value = 0;
        var index = 0;
        while (index < text.Length && TransportText.IsSpace(text[index])) index++;
        var negative = false;
        if (index < text.Length && text[index] is (byte)'+' or (byte)'-')
        {
            negative = text[index] == '-';
            index++;
        }
        var digits = 0;
        long number = 0;
        while (index < text.Length && text[index] is >= (byte)'0' and <= (byte)'9')
        {
            if (number < int.MaxValue) number = number * 10 + (text[index] - '0');
            digits++;
            index++;
        }
        if (digits == 0) return false;
        number = Math.Min(number, int.MaxValue);
        value = (int)(negative ? -number : number);
        text = text[index..];
        return true;
    }

    /// <summary>
    /// Asks an HTTP proxy for a tunnel, as libcurl's cf-h1-proxy.c does with CURLOPT_HTTPPROXYTUNNEL, and reads
    /// its reply. Anything but a 2xx reply is CURLE_RECV_ERROR. Bytes that follow the reply belong to the tunnel
    /// and are kept for it.
    /// </summary>
    private static async Task<Stream> TunnelAsync(Stream stream, TransportEndpoint destination, TransportCredentials credentials,
        ITransportSink? connectHeaders, CancellationToken token)
    {
        var authority = destination.Authority;
        // libcurl sends Proxy-Authorization whenever CURLOPT_PROXYUSERNAME is set, and the C code always sets it,
        // to an empty string when there is no user: the header is then "Basic Og==".
        var plain = TransportSecret.Allocate(credentials.Username.Length + 1 + credentials.Password.Length);
        var encoded = TransportSecret.Allocate(Base64.GetMaxEncodedToUtf8Length(plain.Length));
        byte[] request = [];
        try
        {
            credentials.Username.CopyTo(plain);
            plain[credentials.Username.Length] = (byte)':';
            credentials.Password.CopyTo(plain.AsSpan(credentials.Username.Length + 1));
            _ = Base64.EncodeToUtf8(plain, encoded, out _, out var encodedLength);
            var head = Encoding.ASCII.GetBytes("CONNECT " + authority + " HTTP/1.1\r\nHost: " + authority + "\r\nProxy-Authorization: Basic ");
            var tail = "\r\nProxy-Connection: Keep-Alive\r\n\r\n"u8;
            request = TransportSecret.Allocate(head.Length + encodedLength + tail.Length);
            head.CopyTo(request, 0);
            encoded.AsSpan(0, encodedLength).CopyTo(request.AsSpan(head.Length));
            tail.CopyTo(request.AsSpan(head.Length + encodedLength));
            await TransportIo.WriteAsync(stream, request, TransportCode.SendError, token);
        }
        finally
        {
            TransportSecret.Erase(plain);
            TransportSecret.Erase(encoded);
            TransportSecret.Erase(request);
        }

        using var channel = new TransportChannel(stream);
        var line = TransportSecret.Allocate(16384);
        var lineLength = 0;
        var status = 0;
        long contentLength = 0, ignore = 0;
        var chunked = false;
        var authenticationProblem = false;
        TransportChunkedDecoder? ignoredBody = null;
        var done = false;
        try
        {
            while (!done)
            {
                if (channel.Buffered.IsEmpty && !await channel.FillAsync(token)) throw new TransportException(TransportCode.RecvError);
                var data = channel.Buffered;
                var used = 0;
                while (used < data.Length && !done)
                {
                    if (ignoredBody is not null)
                    {
                        // A 407 with a chunked body: read it to its end before giving up, as libcurl does.
                        used += ignoredBody.Read(data[used..]);
                        done = ignoredBody.Done;
                        continue;
                    }
                    if (ignore > 0)
                    {
                        var skipped = (int)Math.Min(ignore, data.Length - used);
                        used += skipped;
                        ignore -= skipped;
                        done = ignore == 0;
                        continue;
                    }
                    var value = data[used++];
                    // libcurl holds a line of the reply in a buffer of 16384 bytes including its terminator.
                    if (lineLength + 1 > 16383) throw new TransportException(TransportCode.RecvError);
                    line[lineLength++] = value;
                    if (value != '\n') continue;
                    var text = line.AsSpan(0, lineLength);
                    lineLength = 0;
                    connectHeaders?.Write(text);
                    if (text[0] is (byte)'\r' or (byte)'\n')
                    {
                        // End of the reply's headers.
                        // After a 407 that is no verdict on the credentials, libcurl reads past the reply's body
                        // (to answer on the same connection) before it gives up.
                        if (status == 407 && !authenticationProblem)
                        {
                            if (contentLength > 0)
                            {
                                ignore = contentLength;
                                continue;
                            }
                            if (chunked)
                            {
                                ignoredBody = new TransportChunkedDecoder(null, connectHeaders);
                                continue;
                            }
                        }
                        done = true;
                        continue;
                    }
                    if (TransportText.HasPrefix(text, "Proxy-authenticate:"u8) && status == 407)
                    {
                        // Basic was already sent with the request: the proxy does not accept these credentials.
                        if (OffersBasic(text["Proxy-authenticate:".Length..])) authenticationProblem = true;
                    }
                    else if (TransportText.HasPrefix(text, "WWW-Authenticate:"u8) && status == 401)
                    {
                        // libcurl hands this to its authentication code, which has nothing to answer a proxy's 401 with.
                    }
                    else if (TransportText.HasPrefix(text, "Content-Length:"u8))
                    {
                        // Ignored in a 2xx reply (RFC 9110, 9.3.6); otherwise the length of a body to read past.
                        if (status / 100 != 2) contentLength = ParseLength(text["Content-Length:".Length..]);
                    }
                    else if (TransportText.HeaderContains(text, "Connection:"u8, "close"u8))
                    {
                        // The connection is not kept in any case.
                    }
                    else if (TransportText.HasPrefix(text, "Transfer-Encoding:"u8))
                    {
                        if (status / 100 != 2 && TransportText.HeaderContains(text, "Transfer-Encoding:"u8, "chunked"u8)) chunked = true;
                    }
                    else if (TransportText.HeaderContains(text, "Proxy-Connection:"u8, "close"u8))
                    {
                        // As above.
                    }
                    else if (text.Length > 7 && text[..7].SequenceEqual("HTTP/1."u8))
                    {
                        // sscanf(header, "HTTP/1.%d %d", &subversion, &code) == 2
                        var rest = (ReadOnlySpan<byte>)text[7..];
                        if (ScanInteger(ref rest, out _) && ScanInteger(ref rest, out var code)) status = code;
                    }
                }
                channel.Consume(used);
            }
            if (status / 100 != 2) throw new TransportException(TransportCode.RecvError);
            if (channel.Buffered.IsEmpty) return stream;
            return new TransportTunnelStream(stream, TransportSecret.Copy(channel.Buffered));
        }
        finally
        {
            TransportSecret.Erase(line);
            ignoredBody?.Dispose();
        }
    }

    /// <summary>The value of a body length libcurl reads past: blanks, then digits. Anything else is no body.</summary>
    private static long ParseLength(ReadOnlySpan<byte> value)
    {
        var index = 0;
        while (index < value.Length && value[index] is (byte)' ' or (byte)'\t') index++;
        long length = 0;
        while (index < value.Length && value[index] is >= (byte)'0' and <= (byte)'9')
        {
            if (length > (long.MaxValue - 9) / 10) return long.MaxValue;
            length = length * 10 + (value[index] - '0');
            index++;
        }
        return length;
    }

    /// <summary>libcurl's scan of an authenticate header for the Basic scheme among comma-separated challenges.</summary>
    private static bool OffersBasic(ReadOnlySpan<byte> value)
    {
        var index = 0;
        while (index < value.Length && value[index] is (byte)' ' or (byte)'\t') index++;
        while (index < value.Length)
        {
            var rest = value[index..];
            if (TransportText.HasPrefix(rest, "Basic"u8) && (rest.Length == 5 || rest[5] == ',' || TransportText.IsSpace(rest[5]))) return true;
            while (index < value.Length && value[index] != ',') index++;
            if (index < value.Length) index++;
            while (index < value.Length && TransportText.IsSpace(value[index])) index++;
        }
        return false;
    }
}
