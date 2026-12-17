using System.Security.Cryptography;

namespace Vault.Core;

// Shared pieces of the managed transport engine (the Windows stand-in for libcurl behind
// Sources/VaultTransport/VaultTransport.c and BrowserProxy.c).

/// <summary>The libcurl <c>CURLcode</c> values the engine returns, so that callers see what libcurl would have returned.</summary>
internal static class TransportCode
{
    public const int Ok = 0;
    /// <summary>CURLE_UNSUPPORTED_PROTOCOL: the URL is not https, or the reply is not HTTP/1.x.</summary>
    public const int UnsupportedProtocol = 1;
    /// <summary>CURLE_URL_MALFORMAT.</summary>
    public const int UrlMalformat = 3;
    /// <summary>CURLE_COULDNT_RESOLVE_PROXY: the proxy string is malformed or its host does not resolve.</summary>
    public const int CouldntResolveProxy = 5;
    /// <summary>CURLE_COULDNT_RESOLVE_HOST (direct route only: a proxy resolves the destination otherwise).</summary>
    public const int CouldntResolveHost = 6;
    /// <summary>CURLE_COULDNT_CONNECT: no TCP connection to the proxy (or, on a direct route, to the host).</summary>
    public const int CouldntConnect = 7;
    /// <summary>CURLE_WEIRD_SERVER_REPLY.</summary>
    public const int WeirdServerReply = 8;
    /// <summary>CURLE_PARTIAL_FILE: the connection closed before the announced body was complete.</summary>
    public const int PartialFile = 18;
    /// <summary>CURLE_WRITE_ERROR: the body or header limit was reached, or data followed a compressed stream.</summary>
    public const int WriteError = 23;
    /// <summary>CURLE_OPERATION_TIMEDOUT.</summary>
    public const int OperationTimedOut = 28;
    /// <summary>CURLE_SSL_CONNECT_ERROR: a TLS handshake failed for a reason other than certificate verification.</summary>
    public const int SslConnectError = 35;
    /// <summary>CURLE_ABORTED_BY_CALLBACK: cancelled.</summary>
    public const int AbortedByCallback = 42;
    /// <summary>CURLE_BAD_FUNCTION_ARGUMENT.</summary>
    public const int BadFunctionArgument = 43;
    /// <summary>CURLE_GOT_NOTHING: the connection closed before any reply.</summary>
    public const int GotNothing = 52;
    /// <summary>CURLE_SEND_ERROR.</summary>
    public const int SendError = 55;
    /// <summary>CURLE_RECV_ERROR: receive failure, refused CONNECT, bad chunk framing.</summary>
    public const int RecvError = 56;
    /// <summary>CURLE_PEER_FAILED_VERIFICATION: certificate chain or host name not verified.</summary>
    public const int PeerFailedVerification = 60;
    /// <summary>CURLE_BAD_CONTENT_ENCODING.</summary>
    public const int BadContentEncoding = 61;
    /// <summary>CURLE_SSL_CACERT_BADFILE.</summary>
    public const int SslCacertBadFile = 77;
    /// <summary>CURLE_PROXY: the SOCKS5 handshake failed.</summary>
    public const int Proxy = 97;
    /// <summary>CURLE_TOO_LARGE: one header line longer than libcurl accepts.</summary>
    public const int TooLarge = 100;
}

/// <summary>Carries a <see cref="TransportCode"/> out of the engine's internals. Never carries request or response data.</summary>
internal sealed class TransportException(int code) : Exception("Transport failure " + code.ToString(System.Globalization.CultureInfo.InvariantCulture))
{
    public int Code { get; } = code;
}

/// <summary>
/// Pinned byte buffers for data that may be secret (credentials, request heads, response data): the garbage
/// collector never copies them, so that erasing them leaves no stray copy behind.
/// </summary>
internal static class TransportSecret
{
    public static byte[] Allocate(int length) => length == 0 ? [] : GC.AllocateUninitializedArray<byte>(length, pinned: true);

    public static byte[] Copy(ReadOnlySpan<byte> source)
    {
        var result = Allocate(source.Length);
        source.CopyTo(result);
        return result;
    }

    public static void Erase(byte[]? buffer)
    {
        if (buffer is not null) CryptographicOperations.ZeroMemory(buffer);
    }
}

/// <summary>
/// The C <c>buffer</c> of VaultTransport.c with its <c>receive</c> callback: a bounded, growing, pinned byte
/// buffer. A piece that does not fit is refused whole, as the C callback refuses it.
/// </summary>
internal sealed class TransportBuffer(int limit)
{
    private byte[]? bytes;
    private int size;

    public int Size => size;

    public ReadOnlyMemory<byte> Memory => bytes is null ? default : new ReadOnlyMemory<byte>(bytes, 0, size);

    /// <summary>Port of <c>receive</c>: false where the C function returns 0 (libcurl then fails with CURLE_WRITE_ERROR).</summary>
    public bool Append(ReadOnlySpan<byte> data)
    {
        if (data.Length > limit - size) return false;
        var needed = size + data.Length + 1;
        if (bytes is null || needed > bytes.Length)
        {
            var capacity = bytes is null ? 4096L : bytes.Length * 2L;
            if (capacity < needed) capacity = needed;
            if (capacity > limit + 1L) capacity = limit + 1L;
            var grown = GC.AllocateUninitializedArray<byte>((int)capacity, pinned: true);
            if (bytes is not null)
            {
                bytes.AsSpan(0, size).CopyTo(grown);
                CryptographicOperations.ZeroMemory(bytes);
            }
            bytes = grown;
        }
        data.CopyTo(bytes.AsSpan(size));
        size += data.Length;
        bytes[size] = 0;
        return true;
    }

    public void Erase()
    {
        if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
        bytes = null;
        size = 0;
    }
}

/// <summary>Receives decoded bytes. Implementations throw <see cref="TransportException"/> to stop the transfer.</summary>
internal interface ITransportSink
{
    void Write(ReadOnlySpan<byte> data);
}

/// <summary>The end of a sink chain: one of the transfer's two buffers. A refused piece is CURLE_WRITE_ERROR.</summary>
internal sealed class TransportBufferSink(TransportBuffer buffer) : ITransportSink
{
    public void Write(ReadOnlySpan<byte> data)
    {
        if (!buffer.Append(data)) throw new TransportException(TransportCode.WriteError);
    }
}

/// <summary>
/// One deadline at a time for a chain of awaits, combined with the owner's cancellation. An await that is
/// abandoned because of it throws <see cref="OperationCanceledException"/>; the owner then reports "cancelled"
/// when it was cancelled and "timed out" otherwise.
/// </summary>
internal sealed class TransportDeadline : IDisposable
{
    private readonly CancellationTokenSource source;
    private readonly long started = Environment.TickCount64;

    public TransportDeadline(CancellationToken owner) => source = CancellationTokenSource.CreateLinkedTokenSource(owner);

    public CancellationToken Token => source.Token;

    /// <summary>Milliseconds since this deadline was created.</summary>
    public long Elapsed => Environment.TickCount64 - started;

    /// <summary>Replaces the current limit: the token fires <paramref name="milliseconds"/> from now.</summary>
    public void LimitFromNow(long milliseconds)
    {
        if (milliseconds <= 0) throw new TransportException(TransportCode.OperationTimedOut);
        source.CancelAfter(TimeSpan.FromMilliseconds(milliseconds));
    }

    /// <summary>Removes the limit. A limit that has already fired stays fired.</summary>
    public void Unlimited() => source.CancelAfter(Timeout.InfiniteTimeSpan);

    public void Dispose() => source.Dispose();
}

/// <summary>CRC-32 (gzip) and Adler-32 (zlib), as RFC 1952 and RFC 1950 define them.</summary>
internal static class TransportChecksum
{
    private static readonly uint[] Table = BuildTable();

    private static uint[] BuildTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }

    /// <summary>Continues a CRC-32. Start with 0.</summary>
    public static uint Crc32(uint crc, ReadOnlySpan<byte> data)
    {
        var c = ~crc;
        foreach (var value in data) c = Table[(c ^ value) & 0xFF] ^ (c >> 8);
        return ~c;
    }

    /// <summary>Continues an Adler-32. Start with 1.</summary>
    public static uint Adler32(uint adler, ReadOnlySpan<byte> data)
    {
        uint a = adler & 0xFFFF, b = adler >> 16;
        while (!data.IsEmpty)
        {
            // 5552 is the most bytes that can be summed before b can overflow 32 bits.
            var piece = data[..Math.Min(data.Length, 5552)];
            foreach (var value in piece)
            {
                a += value;
                b += a;
            }
            a %= 65521;
            b %= 65521;
            data = data[piece.Length..];
        }
        return (b << 16) | a;
    }
}
