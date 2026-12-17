using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace Vault.Core;

internal enum TransportHostKind
{
    /// <summary>A DNS name. On a proxy route only the proxy ever resolves it.</summary>
    Name,
    IPv4,
    IPv6,
}

/// <summary>
/// A host and port as libcurl holds them after parsing a URL: a name exactly as written, or an IP address
/// in the text form that goes on the wire (IPv4 in dotted decimal, IPv6 without its brackets).
/// </summary>
internal sealed class TransportEndpoint
{
    private TransportEndpoint(TransportHostKind kind, string host, byte[] address, int port)
    {
        Kind = kind;
        Host = host;
        Address = address;
        Port = port;
    }

    public TransportHostKind Kind { get; }
    public string Host { get; }
    /// <summary>The 4 or 16 address bytes of an IP literal; empty for a name.</summary>
    public byte[] Address { get; }
    public int Port { get; }

    /// <summary>"host:port" as libcurl writes it in a CONNECT request line; IPv6 in brackets.</summary>
    public string Authority =>
        (Kind == TransportHostKind.IPv6 ? "[" + Host + "]" : Host) + ":" + Port.ToString(CultureInfo.InvariantCulture);

    /// <summary>The value of a Host header: the port is left out when it is <paramref name="defaultPort"/>.</summary>
    public string HostHeader(int defaultPort)
    {
        var host = Kind == TransportHostKind.IPv6 ? "[" + Host + "]" : Host;
        return Port == defaultPort ? host : host + ":" + Port.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The name a TLS certificate must match: libcurl drops one trailing dot and TLS compares in lower case.
    /// IP literals are matched against the certificate's IP addresses and are never sent as SNI.
    /// </summary>
    public string TlsName
    {
        get
        {
            if (Kind != TransportHostKind.Name) return Host;
            var name = Host.Length > 1 && Host[^1] == '.' ? Host[..^1] : Host;
            return name.ToLowerInvariant();
        }
    }

    /// <summary>
    /// Classifies host text the way libcurl's URL parser does. <paramref name="host"/> is "[v6]", a numeric IPv4
    /// form (which libcurl rewrites to dotted decimal) or a name. Null for a malformed IPv6 literal.
    /// The caller has already checked the characters of a name.
    /// </summary>
    public static TransportEndpoint? Create(ReadOnlySpan<char> host, int port)
    {
        if (host.Length > 0 && host[0] == '[')
        {
            if (host.Length < 4 || host[^1] != ']') return null;
            var inner = host[1..^1];
            foreach (var c in inner)
            {
                // No zone identifiers: a scope has no meaning to a proxy, and none of Vault's URLs carries one.
                if (!(char.IsAsciiHexDigit(c) || c == ':' || c == '.')) return null;
            }
            if (!IPAddress.TryParse(inner, out var parsed) || parsed.AddressFamily != AddressFamily.InterNetworkV6) return null;
            return new TransportEndpoint(TransportHostKind.IPv6, new string(inner), parsed.GetAddressBytes(), port);
        }
        Span<byte> quad = stackalloc byte[4];
        if (TransportAddress.NormalizeIPv4(host, quad))
            return new TransportEndpoint(TransportHostKind.IPv4, TransportAddress.FormatIPv4(quad), quad.ToArray(), port);
        return new TransportEndpoint(TransportHostKind.Name, new string(host), [], port);
    }

    /// <summary>An endpoint from raw address bytes (a SOCKS5 request), in <c>inet_ntop</c> text.</summary>
    public static TransportEndpoint FromAddress(ReadOnlySpan<byte> address, int port) => address.Length == 4
        ? new TransportEndpoint(TransportHostKind.IPv4, TransportAddress.FormatIPv4(address), address.ToArray(), port)
        : new TransportEndpoint(TransportHostKind.IPv6, TransportAddress.FormatIPv6(address), address.ToArray(), port);
}

/// <summary>Ports of the C library functions the two C files and libcurl's URL parser use on addresses.</summary>
internal static class TransportAddress
{
    /// <summary>
    /// Port of libcurl's <c>ipv4_normalize</c> (urlapi.c): accepts what <c>inet_aton</c> accepts — one to four
    /// parts, each decimal, octal ("0" prefix) or hexadecimal ("0x" prefix) — and yields the four address bytes.
    /// False means "this is a host name".
    /// </summary>
    public static bool NormalizeIPv4(ReadOnlySpan<char> host, Span<byte> address)
    {
        Span<ulong> parts = stackalloc ulong[4];
        parts.Clear();
        int n = 0, c = 0;
        while (true)
        {
            // Most importantly this does not allow a leading plus or minus.
            if (c >= host.Length || !char.IsAsciiDigit(host[c])) return false;
            // strtoul(c, &endp, 0)
            var radix = 10;
            if (host[c] == '0')
            {
                if (c + 2 < host.Length && (host[c + 1] is 'x' or 'X') && char.IsAsciiHexDigit(host[c + 2]))
                {
                    radix = 16;
                    c += 2;
                }
                else radix = 8;
            }
            ulong value = 0;
            while (c < host.Length)
            {
                var digit = host[c] switch
                {
                    >= '0' and <= '9' => host[c] - '0',
                    >= 'a' and <= 'f' => host[c] - 'a' + 10,
                    >= 'A' and <= 'F' => host[c] - 'A' + 10,
                    _ => 99,
                };
                if (digit >= radix) break;
                value = value * (ulong)radix + (ulong)digit;
                // A value larger than 32 bits (libcurl: errno from strtoul, or l > UINT_MAX).
                if (value > uint.MaxValue) return false;
                c++;
            }
            parts[n] = value;
            if (c == host.Length) break;
            if (host[c] != '.' || n == 3) return false;
            n++;
            c++;
        }
        switch (n)
        {
            case 0: // a -- 32 bits
                address[0] = (byte)(parts[0] >> 24);
                address[1] = (byte)(parts[0] >> 16);
                address[2] = (byte)(parts[0] >> 8);
                address[3] = (byte)parts[0];
                break;
            case 1: // a.b -- 8.24 bits
                if (parts[0] > 0xFF || parts[1] > 0xFFFFFF) return false;
                address[0] = (byte)parts[0];
                address[1] = (byte)(parts[1] >> 16);
                address[2] = (byte)(parts[1] >> 8);
                address[3] = (byte)parts[1];
                break;
            case 2: // a.b.c -- 8.8.16 bits
                if (parts[0] > 0xFF || parts[1] > 0xFF || parts[2] > 0xFFFF) return false;
                address[0] = (byte)parts[0];
                address[1] = (byte)parts[1];
                address[2] = (byte)(parts[2] >> 8);
                address[3] = (byte)parts[2];
                break;
            default: // a.b.c.d -- 8.8.8.8 bits
                if (parts[0] > 0xFF || parts[1] > 0xFF || parts[2] > 0xFF || parts[3] > 0xFF) return false;
                address[0] = (byte)parts[0];
                address[1] = (byte)parts[1];
                address[2] = (byte)parts[2];
                address[3] = (byte)parts[3];
                break;
        }
        return true;
    }

    /// <summary>
    /// Port of BSD <c>inet_pton(AF_INET, …)</c>: exactly four decimal octets up to 255, no leading zeros.
    /// </summary>
    public static bool IsStrictIPv4(ReadOnlySpan<char> source)
    {
        var sawDigit = false;
        var octets = 0;
        var current = 0;
        foreach (var ch in source)
        {
            if (ch is >= '0' and <= '9')
            {
                var next = current * 10 + (ch - '0');
                if (sawDigit && current == 0) return false;
                if (next > 255) return false;
                current = next;
                if (!sawDigit)
                {
                    if (++octets > 4) return false;
                    sawDigit = true;
                }
            }
            else if (ch == '.' && sawDigit)
            {
                if (octets == 4) return false;
                current = 0;
                sawDigit = false;
            }
            else return false;
        }
        return octets >= 4;
    }

    /// <summary>Port of <c>inet_ntop(AF_INET, …)</c>.</summary>
    public static string FormatIPv4(ReadOnlySpan<byte> address) => string.Create(CultureInfo.InvariantCulture,
        $"{address[0]}.{address[1]}.{address[2]}.{address[3]}");

    /// <summary>
    /// Port of BSD <c>inet_ntop(AF_INET6, …)</c>: lower-case groups without leading zeros, the longest run of
    /// two or more zero groups written as "::", and the dotted form for IPv4-compatible and IPv4-mapped addresses.
    /// </summary>
    public static string FormatIPv6(ReadOnlySpan<byte> address)
    {
        Span<int> words = stackalloc int[8];
        for (var i = 0; i < 8; i++) words[i] = (address[2 * i] << 8) | address[2 * i + 1];
        int bestBase = -1, bestLength = 0, currentBase = -1, currentLength = 0;
        for (var i = 0; i < 8; i++)
        {
            if (words[i] == 0)
            {
                if (currentBase == -1)
                {
                    currentBase = i;
                    currentLength = 1;
                }
                else currentLength++;
            }
            else if (currentBase != -1)
            {
                if (bestBase == -1 || currentLength > bestLength)
                {
                    bestBase = currentBase;
                    bestLength = currentLength;
                }
                currentBase = -1;
            }
        }
        if (currentBase != -1 && (bestBase == -1 || currentLength > bestLength))
        {
            bestBase = currentBase;
            bestLength = currentLength;
        }
        if (bestBase != -1 && bestLength < 2) bestBase = -1;

        var text = new System.Text.StringBuilder(46);
        for (var i = 0; i < 8; i++)
        {
            // Are we inside the best run of zero groups?
            if (bestBase != -1 && i >= bestBase && i < bestBase + bestLength)
            {
                if (i == bestBase) _ = text.Append(':');
                continue;
            }
            // Are we following an initial run of zero groups or any real hex?
            if (i != 0) _ = text.Append(':');
            // Is this address an encapsulated IPv4?
            if (i == 6 && bestBase == 0 && (bestLength == 6 || (bestLength == 5 && words[5] == 0xFFFF)))
            {
                _ = text.Append(FormatIPv4(address[12..]));
                break;
            }
            _ = text.Append(words[i].ToString("x", CultureInfo.InvariantCulture));
        }
        // Was it a trailing run of zero groups?
        if (bestBase != -1 && bestBase + bestLength == 8) _ = text.Append(':');
        return text.ToString();
    }
}

/// <summary>Ports of the host policy functions of BrowserProxy.c. They never resolve a name.</summary>
internal static class TransportHostRules
{
    /// <summary>
    /// Port of <c>normalize_host</c>: canonicalizes a DNS name without resolving it. Null where the C function
    /// returns false: empty labels, URL syntax, anything that is not a letter, digit, hyphen or dot (so also a NUL
    /// or a non-ASCII character), and dotted-decimal IPv4 addresses.
    /// </summary>
    public static string? NormalizeHost(ReadOnlySpan<char> source)
    {
        var length = source.Length;
        if (length > 0 && source[length - 1] == '.') length--;
        if (length == 0 || length > 253) return null;
        Span<char> result = stackalloc char[253];
        var label = 0;
        for (var i = 0; i < length; i++)
        {
            var c = source[i];
            if (c is >= 'A' and <= 'Z') c = (char)(c + ('a' - 'A'));
            if (c == '.')
            {
                if (label == 0 || result[i - 1] == '-') return null;
                label = 0;
            }
            else
            {
                if (!(c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-')) return null;
                if ((label == 0 && c == '-') || ++label > 63) return null;
            }
            result[i] = c;
        }
        if (label == 0 || result[length - 1] == '-') return null;
        return TransportAddress.IsStrictIPv4(result[..length]) ? null : new string(result[..length]);
    }

    /// <summary>Port of <c>valid_rules</c>: newline-separated names, each optionally prefixed "*.", no empty line.</summary>
    public static bool ValidRules(string? rules)
    {
        if (string.IsNullOrEmpty(rules)) return true;
        var rest = rules.AsSpan();
        while (!rest.IsEmpty)
        {
            var end = rest.IndexOf('\n');
            var rule = end < 0 ? rest : rest[..end];
            if (rule.Length >= 2 && rule[0] == '*' && rule[1] == '.') rule = rule[2..];
            if (NormalizeHost(rule) is null) return false;
            if (end < 0) return true;
            rest = rest[(end + 1)..];
            if (rest.IsEmpty) return false;
        }
        return true;
    }

    /// <summary>
    /// Port of <c>matches_rules</c>: an exact rule matches that name only; "*.domain" matches every subdomain
    /// of domain but not domain itself.
    /// </summary>
    public static bool MatchesRules(string rules, string normalized)
    {
        var rest = rules.AsSpan();
        while (!rest.IsEmpty)
        {
            var end = rest.IndexOf('\n');
            var rule = end < 0 ? rest : rest[..end];
            var wildcard = rule.Length >= 2 && rule[0] == '*' && rule[1] == '.';
            if (wildcard) rule = rule[2..];
            var suffix = NormalizeHost(rule);
            if (suffix is null) return false;
            if (!wildcard && string.Equals(normalized, suffix, StringComparison.Ordinal)) return true;
            if (wildcard && normalized.Length > suffix.Length + 1 &&
                normalized[normalized.Length - suffix.Length - 1] == '.' &&
                normalized.AsSpan(normalized.Length - suffix.Length).SequenceEqual(suffix)) return true;
            if (end < 0) break;
            rest = rest[(end + 1)..];
        }
        return false;
    }

    /// <summary>
    /// Port of <c>host_allowed</c>. Blocked names lose even on an unrestricted relay. With an allow list, an
    /// IP address (which provides no host name to authorize) and a name that cannot be normalized are refused.
    /// </summary>
    public static bool HostAllowed(string? allowedHosts, string? blockedHosts, byte addressType, string host)
    {
        var normalized = addressType == 3 ? NormalizeHost(host) : null;
        if (normalized is not null && blockedHosts is not null && MatchesRules(blockedHosts, normalized)) return false;
        if (allowedHosts is null) return true;
        return normalized is not null && MatchesRules(allowedHosts, normalized);
    }
}
