using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Vault.Core;

/// <summary>
/// Foundation's <c>URLComponents(string:)</c>, which the page policies depend on. .NET's <see cref="Uri"/> is not a
/// substitute: it normalizes (lower-cases the host, drops default ports, resolves dot segments, accepts spaces and
/// backslashes), while Foundation parses strictly by RFC 3986 and returns nil for any character a component may
/// not hold. Every getter returns what Foundation's does: the component percent-decoded, nil when it is absent
/// (an empty component that is present, such as the query of "x?", is ""), and nil when it does not decode to UTF-8.
/// </summary>
public sealed partial class SwiftURLComponents
{
    public string? Scheme { get; }
    public string? PercentEncodedUser { get; }
    public string? PercentEncodedPassword { get; }
    public string? PercentEncodedHost { get; }
    /// <summary>Swift's <c>Int?</c>: nil when the URL has no port digits ("https://host:/" has none).</summary>
    public long? Port { get; }
    public string PercentEncodedPath { get; }
    public string? PercentEncodedQuery { get; }
    public string? PercentEncodedFragment { get; }

    public string? User => PercentEncodedUser is { } user ? PercentDecode(user) : null;
    public string? Password => PercentEncodedPassword is { } password ? PercentDecode(password) : null;
    public string? Host => PercentEncodedHost is { } host ? PercentDecode(host) : null;
    /// <summary>Non-optional in Swift: "" when the path does not decode.</summary>
    public string Path => PercentDecode(PercentEncodedPath) ?? "";
    public string? Query => PercentEncodedQuery is { } query ? PercentDecode(query) : null;
    public string? Fragment => PercentEncodedFragment is { } fragment ? PercentDecode(fragment) : null;

    /// <summary>
    /// <c>queryItems</c>: nil without a query; otherwise one item per "&amp;"-separated piece (empty pieces included),
    /// split at the first "=", each side percent-decoded ("+" stays "+"). A piece without "=" has a nil value.
    /// </summary>
    public ValueList<SwiftURLQueryItem>? QueryItems
    {
        get
        {
            if (PercentEncodedQuery is not { } query) return null;
            var items = new List<SwiftURLQueryItem>();
            foreach (var piece in query.Split('&'))
            {
                var equals = piece.IndexOf('=', StringComparison.Ordinal);
                items.Add(equals < 0
                    ? new SwiftURLQueryItem(PercentDecode(piece) ?? "", null)
                    : new SwiftURLQueryItem(PercentDecode(piece[..equals]) ?? "", PercentDecode(piece[(equals + 1)..])));
            }
            return items.ToValueList();
        }
    }

    private SwiftURLComponents(string? scheme, string? user, string? password, string? host, long? port, string path, string? query, string? fragment)
    {
        Scheme = scheme; PercentEncodedUser = user; PercentEncodedPassword = password; PercentEncodedHost = host;
        Port = port; PercentEncodedPath = path; PercentEncodedQuery = query; PercentEncodedFragment = fragment;
    }

    // RFC 3986, appendix B. It matches every string; the components are validated afterwards.
    [GeneratedRegex(@"\A(?:([^:/?#]+):)?(?://([^/?#]*))?([^?#]*)(?:\?([^#]*))?(?:#(.*))?\z", RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex Reference();

    /// <summary><c>URLComponents(string:)</c>: null when the string is not a valid RFC 3986 URI reference.</summary>
    public static SwiftURLComponents? Parse(string text)
    {
        var match = Reference().Match(text);
        if (!match.Success) return null;
        string? scheme = match.Groups[1].Success ? match.Groups[1].Value : null;
        if (scheme is not null && !ValidScheme(scheme)) return null;
        string? user = null, password = null, host = null;
        long? port = null;
        if (match.Groups[2].Success)
        {
            if (!SplitAuthority(match.Groups[2].Value, out user, out password, out var hostText, out var portText)) return null;
            if (user is not null && !Valid(user, Component.UserInfo)) return null;
            if (password is not null && !Valid(password, Component.UserInfo)) return null;
            if (hostText.StartsWith('['))
            {
                if (!ValidIPLiteral(hostText)) return null;
            }
            else if (!Valid(hostText, Component.Host))
            {
                return null;
            }
            host = hostText;
            if (portText is { Length: > 0 })
            {
                foreach (var c in portText) if (!char.IsAsciiDigit(c)) return null;
                if (!long.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out var number)) return null;
                port = number;
            }
            else if (portText is not null)
            {
                foreach (var c in portText) if (!char.IsAsciiDigit(c)) return null;
            }
        }
        var path = match.Groups[3].Value;
        if (!Valid(path, Component.Path)) return null;
        string? query = match.Groups[4].Success ? match.Groups[4].Value : null;
        if (query is not null && !Valid(query, Component.Query)) return null;
        string? fragment = match.Groups[5].Success ? match.Groups[5].Value : null;
        if (fragment is not null && !Valid(fragment, Component.Query)) return null;
        return new SwiftURLComponents(scheme, user, password, host, port, path, query, fragment);
    }

    /// <summary>
    /// The string <c>URL(string:)</c> builds on macOS 14 and later, where it percent-encodes the characters a component
    /// may not hold and IDNA-encodes a non-ASCII host instead of failing. Null where Foundation still fails: an invalid
    /// scheme, a port that is not all digits, an invalid IP literal or a host IDNA cannot encode.
    /// </summary>
    public static string? EncodingInvalidCharacters(string text)
    {
        var match = Reference().Match(text);
        if (!match.Success) return null;
        var result = new StringBuilder(text.Length + 16);
        if (match.Groups[1].Success)
        {
            if (!ValidScheme(match.Groups[1].Value)) return null;
            _ = result.Append(match.Groups[1].Value).Append(':');
        }
        if (match.Groups[2].Success)
        {
            if (!SplitAuthority(match.Groups[2].Value, out var user, out var password, out var host, out var port)) return null;
            _ = result.Append("//");
            if (user is not null)
            {
                _ = result.Append(Encode(user, Component.UserInfo));
                if (password is not null) _ = result.Append(':').Append(Encode(password, Component.UserInfo));
                _ = result.Append('@');
            }
            if (host.StartsWith('['))
            {
                if (!ValidIPLiteral(host)) return null;
                _ = result.Append(host);
            }
            else
            {
                if (!Ascii.IsValid(host))
                {
                    try { host = new IdnMapping { AllowUnassigned = true, UseStd3AsciiRules = false }.GetAscii(host); }
                    catch (ArgumentException) { return null; }
                }
                _ = result.Append(Encode(host, Component.Host));
            }
            if (port is not null)
            {
                foreach (var c in port) if (!char.IsAsciiDigit(c)) return null;
                _ = result.Append(':').Append(port);
            }
        }
        _ = result.Append(Encode(match.Groups[3].Value, Component.Path));
        if (match.Groups[4].Success) _ = result.Append('?').Append(Encode(match.Groups[4].Value, Component.Query));
        if (match.Groups[5].Success) _ = result.Append('#').Append(Encode(match.Groups[5].Value, Component.Query));
        return result.ToString();
    }

    /// <summary>userinfo "@" host [ ":" port ]. The userinfo ends at the last "@"; the port starts after the host's last ":".</summary>
    private static bool SplitAuthority(string authority, out string? user, out string? password, out string host, out string? port)
    {
        user = null; password = null; port = null;
        var at = authority.LastIndexOf('@');
        if (at >= 0)
        {
            var userInfo = authority[..at];
            var colon = userInfo.IndexOf(':', StringComparison.Ordinal);
            user = colon < 0 ? userInfo : userInfo[..colon];
            password = colon < 0 ? null : userInfo[(colon + 1)..];
            authority = authority[(at + 1)..];
        }
        if (authority.StartsWith('['))
        {
            var close = authority.IndexOf(']', StringComparison.Ordinal);
            if (close < 0) { host = authority; return false; }
            host = authority[..(close + 1)];
            var rest = authority[(close + 1)..];
            if (rest.Length == 0) return true;
            if (rest[0] != ':') return false;
            port = rest[1..];
            return true;
        }
        var portColon = authority.IndexOf(':', StringComparison.Ordinal);
        host = portColon < 0 ? authority : authority[..portColon];
        port = portColon < 0 ? null : authority[(portColon + 1)..];
        return true;
    }

    private enum Component { UserInfo, Host, Path, Query }

    private static bool ValidScheme(string scheme)
    {
        if (scheme.Length == 0 || !char.IsAsciiLetter(scheme[0])) return false;
        foreach (var c in scheme) if (!(char.IsAsciiLetterOrDigit(c) || c is '+' or '-' or '.')) return false;
        return true;
    }

    private static bool Allowed(char c, Component component)
    {
        // unreserved / sub-delims, then what each component adds.
        if (char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '~' or '!' or '$' or '&' or '\'' or '(' or ')' or '*' or '+' or ',' or ';' or '=') return true;
        return component switch
        {
            Component.UserInfo => c == ':',
            Component.Host => false,
            Component.Path => c is ':' or '@' or '/',
            _ => c is ':' or '@' or '/' or '?',
        };
    }

    private static bool Valid(string text, Component component)
    {
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '%')
            {
                if (i + 2 >= text.Length || !char.IsAsciiHexDigit(text[i + 1]) || !char.IsAsciiHexDigit(text[i + 2])) return false;
                i += 2;
            }
            else if (!Allowed(c, component))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>"[" ( IPv6address / IPvFuture ) "]", checked by character class as Foundation does.</summary>
    private static bool ValidIPLiteral(string host)
    {
        if (host.Length < 3 || host[0] != '[' || host[^1] != ']') return false;
        var inner = host[1..^1];
        if (inner[0] is 'v' or 'V')
        {
            var dot = inner.IndexOf('.', StringComparison.Ordinal);
            if (dot < 2 || dot == inner.Length - 1) return false;
            for (var i = 1; i < dot; i++) if (!char.IsAsciiHexDigit(inner[i])) return false;
            for (var i = dot + 1; i < inner.Length; i++) if (!(Allowed(inner[i], Component.UserInfo))) return false;
            return true;
        }
        foreach (var c in inner) if (!(char.IsAsciiHexDigit(c) || c is ':' or '.')) return false;
        return true;
    }

    private static string Encode(string text, Component component)
    {
        var result = new StringBuilder(text.Length + 8);
        Span<byte> utf8 = stackalloc byte[4];
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '%' && i + 2 < text.Length && char.IsAsciiHexDigit(text[i + 1]) && char.IsAsciiHexDigit(text[i + 2]))
            {
                _ = result.Append(text, i, 3);
                i += 2;
                continue;
            }
            if (c != '%' && Allowed(c, component)) { _ = result.Append(c); continue; }
            var rune = Rune.TryGetRuneAt(text, i, out var value) ? value : Rune.ReplacementChar;
            var count = rune.EncodeToUtf8(utf8);
            for (var b = 0; b < count; b++) _ = result.Append('%').Append(utf8[b].ToString("X2", CultureInfo.InvariantCulture));
            if (rune.Utf16SequenceLength == 2) i++;
        }
        return result.ToString();
    }

    /// <summary>Foundation's <c>removingPercentEncoding</c>: null when an escape is malformed or the bytes are not UTF-8.</summary>
    public static string? PercentDecode(string text)
    {
        if (!text.Contains('%', StringComparison.Ordinal)) return text;
        var bytes = new List<byte>(text.Length);
        Span<byte> utf8 = stackalloc byte[4];
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '%')
            {
                if (i + 2 >= text.Length || !char.IsAsciiHexDigit(text[i + 1]) || !char.IsAsciiHexDigit(text[i + 2])) return null;
                bytes.Add(byte.Parse(text.AsSpan(i + 1, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture));
                i += 2;
                continue;
            }
            if (!Rune.TryGetRuneAt(text, i, out var rune)) return null;
            var count = rune.EncodeToUtf8(utf8);
            for (var b = 0; b < count; b++) bytes.Add(utf8[b]);
            if (rune.Utf16SequenceLength == 2) i++;
        }
        return ModelText.DecodeUtf8(bytes.ToArray());
    }
}

/// <summary>Foundation's <c>URLQueryItem</c>.</summary>
public sealed record SwiftURLQueryItem(string Name, string? Value);
