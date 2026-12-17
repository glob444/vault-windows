namespace Vault.Core;

internal enum TransportProxyKind
{
    /// <summary>No proxy: the host is resolved and reached from this PC.</summary>
    Direct,
    /// <summary>http://: a CONNECT tunnel over plain TCP.</summary>
    Http,
    /// <summary>https://: a CONNECT tunnel inside TLS with the proxy.</summary>
    Https,
    /// <summary>socks5h://: SOCKS5 with the proxy resolving names.</summary>
    Socks5,
}

/// <summary>A parsed proxy string. <see cref="Endpoint"/> is null for a direct route.</summary>
internal sealed record TransportRoute(TransportProxyKind Kind, TransportEndpoint? Endpoint)
{
    public static readonly TransportRoute Direct = new(TransportProxyKind.Direct, null);

    /// <summary>True when <paramref name="proxy"/> has one of the three prefixes the C code accepts.</summary>
    public static bool HasAcceptedScheme(string proxy) =>
        proxy.StartsWith("http://", StringComparison.Ordinal) || proxy.StartsWith("https://", StringComparison.Ordinal) ||
        proxy.StartsWith("socks5h://", StringComparison.Ordinal);

    /// <summary>
    /// Parses "" (direct) or "scheme://host[:port][/]". Stricter than libcurl, which would also take a user
    /// name, a path and other schemes: here those are refused, because Vault passes credentials separately and a
    /// proxy string that needs guessing must not be used. Null for anything else (libcurl: CURLE_COULDNT_RESOLVE_PROXY).
    /// </summary>
    public static TransportRoute? Parse(string proxy)
    {
        if (proxy.Length == 0) return Direct;
        TransportProxyKind kind;
        int prefix, defaultPort;
        if (proxy.StartsWith("http://", StringComparison.Ordinal)) (kind, prefix, defaultPort) = (TransportProxyKind.Http, 7, 1080);
        else if (proxy.StartsWith("https://", StringComparison.Ordinal)) (kind, prefix, defaultPort) = (TransportProxyKind.Https, 8, 443);
        else if (proxy.StartsWith("socks5h://", StringComparison.Ordinal)) (kind, prefix, defaultPort) = (TransportProxyKind.Socks5, 10, 1080);
        else return null;
        var authority = proxy.AsSpan(prefix);
        if (authority.Length > 0 && authority[^1] == '/') authority = authority[..^1];
        var endpoint = TransportUrl.ParseAuthority(authority, defaultPort);
        return endpoint is null ? null : new TransportRoute(kind, endpoint);
    }
}

/// <summary>An https URL split into where to connect and what to ask for.</summary>
internal sealed class TransportUrl
{
    private TransportUrl(TransportEndpoint endpoint, byte[] target)
    {
        Endpoint = endpoint;
        Target = target;
    }

    public TransportEndpoint Endpoint { get; }

    /// <summary>
    /// The request target (path and query) in a pinned buffer: a query can carry tokens, so it never becomes a
    /// managed string. The owner erases it.
    /// </summary>
    public byte[] Target { get; }

    // The characters libcurl's hostname_check refuses in a host name.
    private const string RefusedHostCharacters = " \r\n\t/:#?!@{}[]\\$'\"^`*<>=;,+&()%";

    /// <summary>
    /// Parses "host", "host:port", "[v6]" or "[v6]:port". Null when malformed.
    /// </summary>
    public static TransportEndpoint? ParseAuthority(ReadOnlySpan<char> authority, int defaultPort)
    {
        ReadOnlySpan<char> host, port;
        var hasPort = false;
        if (authority.Length > 0 && authority[0] == '[')
        {
            var close = authority.IndexOf(']');
            if (close < 0) return null;
            host = authority[..(close + 1)];
            var rest = authority[(close + 1)..];
            if (rest.IsEmpty) port = default;
            else if (rest[0] == ':')
            {
                port = rest[1..];
                hasPort = true;
            }
            else return null;
        }
        else
        {
            var colon = authority.IndexOf(':');
            host = colon < 0 ? authority : authority[..colon];
            port = colon < 0 ? default : authority[(colon + 1)..];
            hasPort = colon >= 0;
            if (host.IsEmpty) return null;
            foreach (var c in host)
            {
                // A non-ASCII name would need IDN conversion, which libcurl does and this engine refuses to guess at.
                if (c <= ' ' || c >= 0x7F || RefusedHostCharacters.Contains(c, StringComparison.Ordinal)) return null;
            }
        }
        var number = defaultPort;
        // "host:" with nothing after the colon means the default port, as in libcurl.
        if (hasPort && !port.IsEmpty)
        {
            number = 0;
            foreach (var c in port)
            {
                if (!char.IsAsciiDigit(c)) return null;
                number = number * 10 + (c - '0');
                if (number > 65535) return null;
            }
        }
        return TransportEndpoint.Create(host, number);
    }

    /// <summary>
    /// Parses an absolute https URL. Throws <see cref="TransportException"/> with CURLE_UNSUPPORTED_PROTOCOL when
    /// the URL is not https and CURLE_URL_MALFORMAT when it is malformed. Only the canonical form
    /// "https://host[:port][/path][?query][#fragment]" is taken; libcurl's leniencies (one or three slashes, a
    /// user name before the host, a missing scheme guessed as http) are refused.
    /// </summary>
    public static TransportUrl Parse(ReadOnlySpan<byte> url)
    {
        // An empty URL names no host at all, which libcurl reports before it looks for a scheme.
        if (url.IsEmpty) throw new TransportException(TransportCode.UrlMalformat);
        foreach (var value in url)
        {
            // libcurl refuses control characters and spaces anywhere in a URL.
            if (value <= 0x20 || value == 0x7F) throw new TransportException(TransportCode.UrlMalformat);
        }
        // scheme = ALPHA *( ALPHA / DIGIT / "+" / "-" / "." ) followed by ":/"; without one libcurl guesses http,
        // which this transfer does not allow.
        var schemeLength = 0;
        if (url.Length > 0 && IsAlpha(url[0]))
        {
            schemeLength = 1;
            while (schemeLength < url.Length && schemeLength < 40 &&
                   (IsAlpha(url[schemeLength]) || IsDigit(url[schemeLength]) || url[schemeLength] is (byte)'+' or (byte)'-' or (byte)'.'))
                schemeLength++;
        }
        if (schemeLength == 0 || schemeLength + 1 >= url.Length || url[schemeLength] != ':' || url[schemeLength + 1] != '/')
            throw new TransportException(TransportCode.UnsupportedProtocol);
        if (schemeLength != 5 || (url[0] | 0x20) != 'h' || (url[1] | 0x20) != 't' || (url[2] | 0x20) != 't' ||
            (url[3] | 0x20) != 'p' || (url[4] | 0x20) != 's')
            throw new TransportException(TransportCode.UnsupportedProtocol);
        var rest = url[(schemeLength + 1)..];
        if (rest.Length < 2 || rest[1] != '/' || (rest.Length > 2 && rest[2] == '/')) throw new TransportException(TransportCode.UrlMalformat);
        rest = rest[2..];

        var authorityEnd = rest.IndexOfAny((byte)'/', (byte)'?', (byte)'#');
        var authorityBytes = authorityEnd < 0 ? rest : rest[..authorityEnd];
        rest = authorityEnd < 0 ? default : rest[authorityEnd..];
        // The host is not secret; a URL with credentials before the host is refused whole.
        if (authorityBytes.IsEmpty || authorityBytes.Length > 512) throw new TransportException(TransportCode.UrlMalformat);
        Span<char> authority = stackalloc char[authorityBytes.Length];
        for (var i = 0; i < authorityBytes.Length; i++)
        {
            if (authorityBytes[i] >= 0x80) throw new TransportException(TransportCode.UrlMalformat);
            authority[i] = (char)authorityBytes[i];
        }
        var endpoint = ParseAuthority(authority, 443) ?? throw new TransportException(TransportCode.UrlMalformat);

        var fragment = rest.IndexOf((byte)'#');
        if (fragment >= 0) rest = rest[..fragment];
        var question = rest.IndexOf((byte)'?');
        var path = question < 0 ? rest : rest[..question];
        var query = question < 0 ? default : rest[question..]; // Includes the "?"; an empty query keeps it.

        // The path shrinks or keeps its size when dot segments are removed; "/" is the least it can be.
        var target = TransportSecret.Allocate(Math.Max(path.Length, 1) + query.Length);
        var length = RemoveDotSegments(path, target);
        if (length == 0) target[length++] = (byte)'/';
        query.CopyTo(target.AsSpan(length));
        length += query.Length;
        if (length == target.Length) return new TransportUrl(endpoint, target);
        var exact = TransportSecret.Copy(target.AsSpan(0, length));
        TransportSecret.Erase(target);
        return new TransportUrl(endpoint, exact);
    }

    private static bool IsAlpha(byte value) => (value | 0x20) is >= (byte)'a' and <= (byte)'z';
    private static bool IsDigit(byte value) => value is >= (byte)'0' and <= (byte)'9';

    /// <summary>libcurl's <c>is_dot</c>: a "." or its escaped form "%2e" at the start of <paramref name="text"/>.</summary>
    private static bool IsDot(ref ReadOnlySpan<byte> text)
    {
        if (text.Length >= 1 && text[0] == '.')
        {
            text = text[1..];
            return true;
        }
        if (text.Length >= 3 && text[0] == '%' && text[1] == '2' && (text[2] | 0x20) == 'e')
        {
            text = text[3..];
            return true;
        }
        return false;
    }

    /// <summary>
    /// Port of libcurl's <c>dedotdotify</c> (RFC 3986, 5.2.4 "Remove Dot Segments") for a path that is empty or
    /// starts with "/". Returns the number of bytes written to <paramref name="output"/>.
    /// </summary>
    internal static int RemoveDotSegments(ReadOnlySpan<byte> input, Span<byte> output)
    {
        var length = 0;
        if (input.Length < 2)
        {
            input.CopyTo(output);
            return input.Length;
        }
        while (!input.IsEmpty)
        {
            if (input[0] == '/')
            {
                var p = input[1..];
                // B. "/./" or a final "/." becomes "/".
                if (IsDot(ref p))
                {
                    if (p.IsEmpty)
                    {
                        output[length++] = (byte)'/';
                        break;
                    }
                    if (p[0] == '/')
                    {
                        input = p;
                        continue;
                    }
                    // C. "/../" or a final "/.." becomes "/" and removes the last output segment.
                    if (IsDot(ref p) && (p.IsEmpty || p[0] == '/'))
                    {
                        var last = output[..length].LastIndexOf((byte)'/');
                        if (last >= 0) length = last;
                        if (!p.IsEmpty)
                        {
                            input = p;
                            continue;
                        }
                        output[length++] = (byte)'/';
                        break;
                    }
                }
            }
            // E. Move one byte of the first path segment to the output.
            output[length++] = input[0];
            input = input[1..];
        }
        return length;
    }
}
