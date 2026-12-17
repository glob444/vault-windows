using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Vault.Core;

// Port of Sources/VaultCore/CredentialHTTP.swift.
//
// As in CredentialBytes.cs: description becomes ToString(), the empty Mirror becomes a debugger view without
// members, deinit becomes a finalizer plus Dispose(). Swift's Foundation URL accessors (scheme, host, user,
// password, query, fragment) are answered by SwiftURL below from Uri.OriginalString, because System.Uri
// normalizes (it lower-cases the scheme and cannot tell "no query" from an empty one).

public sealed class CredentialHTTPError : Exception, IEquatable<CredentialHTTPError>
{
    public enum Case { InvalidRequest, Erased, InvalidResponse }

    public Case Kind { get; }

    private CredentialHTTPError(Case kind) => Kind = kind;

    public static CredentialHTTPError InvalidRequest => new(Case.InvalidRequest);
    public static CredentialHTTPError Erased => new(Case.Erased);
    public static CredentialHTTPError InvalidResponse => new(Case.InvalidResponse);

    /// <summary>
    /// The Swift enum is not a <c>LocalizedError</c>, so its <c>localizedDescription</c> is Foundation's generic
    /// text with the case number. It never contains request or response bytes.
    /// </summary>
    public override string Message =>
        string.Create(CultureInfo.InvariantCulture, $"The operation couldn’t be completed. (VaultCore.CredentialHTTPError error {(int)Kind}.)");

    public bool Equals(CredentialHTTPError? other) => other is not null && other.Kind == Kind;
    public override bool Equals(object? obj) => Equals(obj as CredentialHTTPError);
    public override int GetHashCode() => Kind.GetHashCode();
    public static bool operator ==(CredentialHTTPError? left, CredentialHTTPError? right) => left is null ? right is null : left.Equals(right);
    public static bool operator !=(CredentialHTTPError? left, CredentialHTTPError? right) => !(left == right);
}

/// <summary>Header names are public metadata; values can contain credentials.</summary>
[DebuggerDisplay("<CredentialHTTPHeader: redacted>")]
[DebuggerTypeProxy(typeof(RedactedDebugView))]
public readonly struct CredentialHTTPHeader
{
    public string Name { get; }
    public CredentialBytes Value { get; }

    public CredentialHTTPHeader(string name, CredentialBytes value) { Name = name; Value = value; }

    public override string ToString() => "<CredentialHTTPHeader: redacted>";
}

internal static class CredentialBytesExtensions
{
    internal static CredentialBytes IndependentCopy(this CredentialBytes bytes) => bytes.WithBytes(span => new CredentialBytes(span));

    /// <summary>Allocate once, before copying secrets; growing a buffer can leave old allocations.</summary>
    internal static CredentialBytes Joined(IReadOnlyList<CredentialBytes> parts)
    {
        var copies = parts.Select(part => part.IndependentCopy()).ToList();
        try
        {
            var data = CredentialBytes.Allocate(copies.Sum(copy => copy.Count));
            try
            {
                var offset = 0;
                foreach (var part in copies)
                {
                    part.WithBytes(bytes =>
                    {
                        bytes.CopyTo(data.AsSpan(offset));
                        offset += bytes.Length;
                    });
                }
                return new CredentialBytes(data);
            }
            finally { CryptographicOperations.ZeroMemory(data); }
        }
        finally { copies.ForEach(copy => copy.Zeroize()); }
    }

    /// <summary>
    /// The core of Swift's <c>withCString</c>: an independently owned copy in a pinned buffer. The caller erases it
    /// with <see cref="CryptographicOperations.ZeroMemory"/> as soon as the transport call returns. The managed
    /// transport takes lengths, so no terminating zero is added.
    /// </summary>
    internal static byte[] PinnedCopy(this CredentialBytes bytes) => bytes.WithBytes(span =>
    {
        var result = CredentialBytes.Allocate(span.Length);
        span.CopyTo(result);
        return result;
    });

    /// <summary>
    /// Swift's <c>withCString</c> for an asynchronous transport call: the transport borrows an independently owned
    /// copy only for this call, and the copy is erased afterwards.
    /// </summary>
    internal static async Task<T> WithIndependentCopyAsync<T>(this CredentialBytes bytes, Func<ReadOnlyMemory<byte>, Task<T>> body)
    {
        var copy = bytes.PinnedCopy();
        try { return await body(copy).ConfigureAwait(false); }
        finally { CryptographicOperations.ZeroMemory(copy); }
    }
}

/// <summary>
/// No Foundation URL or header dictionary ever receives the query or header secrets.
/// The base URL must contain public endpoint metadata only, without a query.
/// </summary>
[DebuggerDisplay("<CredentialHTTPRequest: redacted>")]
[DebuggerTypeProxy(typeof(RedactedDebugView))]
public sealed class CredentialHTTPRequest : IDisposable
{
    private readonly Lock mutex = new();
    private bool erased;
    internal CredentialBytes UrlBytes { get; }
    internal CredentialBytes HeaderBytes { get; }
    internal CredentialBytes BodyBytes { get; }
    internal bool HasBody { get; }
    internal string Method { get; }
    internal int TimeoutMilliseconds { get; }

    private static readonly string[] ReservedHeaders = ["host", "proxy-authorization", "content-length", "transfer-encoding"];

    public CredentialHTTPRequest(Uri url, CredentialBytes? query = null, string method = "GET",
        IReadOnlyList<CredentialHTTPHeader>? headers = null, CredentialBytes? body = null, double timeout = 30)
    {
        headers ??= [];
        var address = url.OriginalString;
        if (SwiftURL.Scheme(url) != "https" || !SwiftURL.HasHost(url) || SwiftURL.HasUserInfo(url)
            || SwiftURL.HasQuery(url) || SwiftURL.HasFragment(url) || method.Length == 0
            || !Encoding.UTF8.GetBytes(method).All(IsToken) || !double.IsFinite(timeout) || !(timeout > 0)
            || address.Utf8Count() > 65_536 || headers.Count > 256
            // Foundation's URL cannot hold a space, a control character or non-ASCII text in absoluteString;
            // System.Uri can. Those bytes would reach the wire unencoded, so they are refused here.
            || !address.All(c => c is >= '!' and <= '~'))
        {
            throw CredentialHTTPError.InvalidRequest;
        }
        CredentialBytes? urlBytes = null, headerBytes = null, bodyBytes = null;
        try
        {
            var queryCopy = query?.IndependentCopy();
            List<CredentialBytes> parts = [];
            try
            {
                if ((queryCopy?.Count ?? 0) > 65_536
                    || !(queryCopy?.WithBytes(bytes => !bytes.ContainsAnyExceptInRange((byte)33, (byte)126) && !bytes.Contains((byte)35)) ?? true))
                {
                    throw CredentialHTTPError.InvalidRequest;
                }
                parts.Add(new CredentialBytes(Encoding.UTF8.GetBytes(address)));
                if (queryCopy is not null) { parts.Add(new CredentialBytes("?"u8)); parts.Add(queryCopy); }
                urlBytes = CredentialBytesExtensions.Joined(parts);
            }
            finally
            {
                queryCopy?.Zeroize();
                parts.ForEach(part => part.Zeroize());
            }
            List<CredentialBytes> headerParts = [];
            try
            {
                var total = 0;
                foreach (var header in headers)
                {
                    var value = header.Value.IndependentCopy();
                    if (header.Name.Length == 0 || !Encoding.UTF8.GetBytes(header.Name).All(IsToken)
                        || ReservedHeaders.Contains(header.Name.ToLowerInvariant(), StringComparer.Ordinal)
                        || !value.WithBytes(bytes => !bytes.ContainsAny((byte)0, (byte)10, (byte)13)))
                    {
                        value.Zeroize();
                        throw CredentialHTTPError.InvalidRequest;
                    }
                    total += header.Name.Utf8Count() + value.Count + 3;
                    if (total > 128 * 1024) { value.Zeroize(); throw CredentialHTTPError.InvalidRequest; }
                    headerParts.AddRange([new CredentialBytes(Encoding.UTF8.GetBytes(header.Name + ": ")), value, new CredentialBytes("\n"u8)]);
                }
                headerBytes = CredentialBytesExtensions.Joined(headerParts);
            }
            finally { headerParts.ForEach(part => part.Zeroize()); }
            bodyBytes = body?.IndependentCopy() ?? new CredentialBytes([]);
            if (bodyBytes.Count > 8 * 1024 * 1024) throw CredentialHTTPError.InvalidRequest;
        }
        catch
        {
            // Swift releases (and so erases) the stored properties of an initializer that throws.
            urlBytes?.Zeroize(); headerBytes?.Zeroize(); bodyBytes?.Zeroize();
            GC.SuppressFinalize(this);
            throw;
        }
        UrlBytes = urlBytes; HeaderBytes = headerBytes; BodyBytes = bodyBytes;
        HasBody = body is not null; Method = method;
        TimeoutMilliseconds = (int)SwiftMath.Max(100, SwiftMath.Min(30_000, timeout * 1000));
    }

    private CredentialHTTPRequest(CredentialHTTPRequest snapshot)
    {
        UrlBytes = snapshot.UrlBytes.IndependentCopy(); HeaderBytes = snapshot.HeaderBytes.IndependentCopy();
        BodyBytes = snapshot.BodyBytes.IndependentCopy(); HasBody = snapshot.HasBody;
        Method = snapshot.Method; TimeoutMilliseconds = snapshot.TimeoutMilliseconds;
    }

    internal CredentialHTTPRequest Snapshot()
    {
        lock (mutex)
        {
            if (erased) throw CredentialHTTPError.Erased;
            return new CredentialHTTPRequest(this);
        }
    }

    public void Zeroize()
    {
        lock (mutex)
        {
            erased = true;
            // Null only when the constructor threw (the finalizer of a half-built object still runs).
            UrlBytes?.Zeroize(); HeaderBytes?.Zeroize(); BodyBytes?.Zeroize();
        }
    }

    public void Dispose()
    {
        Zeroize();
        GC.SuppressFinalize(this);
    }

    ~CredentialHTTPRequest() => Zeroize();

    private static bool IsToken(byte b) =>
        b is >= 48 and <= 57 or >= 65 and <= 90 or >= 97 and <= 122
            or 33 or 35 or 36 or 37 or 38 or 39 or 42 or 43 or 45 or 46 or 94 or 95 or 96 or 124 or 126;

    public override string ToString() => "<CredentialHTTPRequest: redacted>";
}

/// <summary>Raw response headers preserve separate Set-Cookie fields and interim blocks.</summary>
[DebuggerDisplay("<CredentialHTTPResponse: redacted>")]
[DebuggerTypeProxy(typeof(RedactedDebugView))]
public sealed class CredentialHTTPResponse : IDisposable
{
    public int StatusCode { get; }
    public CredentialBytes Body { get; }
    public CredentialBytes Headers { get; }

    internal CredentialHTTPResponse(int statusCode, CredentialBytes body, CredentialBytes headers)
    {
        StatusCode = statusCode; Body = body; Headers = headers;
    }

    public void Zeroize() { Body.Zeroize(); Headers.Zeroize(); }

    public void Dispose()
    {
        Zeroize();
        GC.SuppressFinalize(this);
    }

    ~CredentialHTTPResponse() => Zeroize();

    public override string ToString() => "<CredentialHTTPResponse: redacted>";

    /// <summary>Extract only the final HTTP block, keeping duplicate values as bytes.</summary>
    public IReadOnlyList<CredentialBytes> HeaderValues(string named)
    {
        var target = Encoding.UTF8.GetBytes(named.ToLowerInvariant());
        return Headers.WithBytes(bytes =>
        {
            List<CredentialBytes> values = [];
            int start = 0;
            var inBlock = false;
            try
            {
                while (start < bytes.Length)
                {
                    var end = start;
                    while (end + 1 < bytes.Length && !(bytes[end] == 13 && bytes[end + 1] == 10)) end++;
                    if (!(end + 1 < bytes.Length)) throw CredentialHTTPError.InvalidResponse;
                    var line = bytes[start..end];
                    start = end + 2;
                    if (line.StartsWith("HTTP/"u8))
                    {
                        values.ForEach(value => value.Zeroize()); values.Clear(); inBlock = true; continue;
                    }
                    if (line.IsEmpty) { inBlock = false; continue; }
                    if (!inBlock) continue; // Trailers cannot set response cookies.
                    var colon = line.IndexOf((byte)58);
                    if (colon <= 0) throw CredentialHTTPError.InvalidResponse;
                    var matches = colon == target.Length;
                    for (var i = 0; matches && i < colon; i++)
                    {
                        var b = line[i];
                        matches = (b is >= 65 and <= 90 ? (byte)(b + 32) : b) == target[i];
                    }
                    if (matches)
                    {
                        int first = colon + 1, last = line.Length;
                        while (first < last && (line[first] == 32 || line[first] == 9)) first++;
                        while (last > first && (line[last - 1] == 32 || line[last - 1] == 9)) last--;
                        values.Add(new CredentialBytes(line[first..last]));
                    }
                }
                return (IReadOnlyList<CredentialBytes>)values;
            }
            catch
            {
                values.ForEach(value => value.Zeroize());
                throw;
            }
        });
    }
}

/// <summary>Swift's <c>Swift.min</c>/<c>Swift.max</c>: unlike Math.Min/Max they never return NaN for one NaN argument.</summary>
internal static class SwiftMath
{
    /// <summary><c>min(x, y)</c> is <c>y &lt; x ? y : x</c>.</summary>
    internal static double Min(double x, double y) => y < x ? y : x;

    /// <summary><c>max(x, y)</c> is <c>y &gt;= x ? y : x</c>.</summary>
    internal static double Max(double x, double y) => y >= x ? y : x;
}

/// <summary>
/// Foundation <c>URL</c> accessors answered from the text the URL was made from. <see cref="Uri"/> lower-cases the
/// scheme, reports an empty query and no query alike, and may report an empty user name as none; Swift sees
/// the URL as written, so these read <see cref="Uri.OriginalString"/>.
/// </summary>
internal static class SwiftURL
{
    /// <summary><c>url.scheme</c>, as written (case preserved).</summary>
    internal static string? Scheme(Uri url)
    {
        if (!url.IsAbsoluteUri) return null;
        var text = url.OriginalString;
        var colon = text.IndexOf(':', StringComparison.Ordinal);
        return colon > 0 ? text[..colon] : null;
    }

    /// <summary>The authority ("user:password@host:port") when the URL has one ("scheme://...").</summary>
    private static string? Authority(Uri url)
    {
        if (Scheme(url) is not { } scheme) return null;
        var text = url.OriginalString;
        var start = scheme.Length + 1;
        if (!text.AsSpan(start).StartsWith("//", StringComparison.Ordinal)) return null;
        start += 2;
        var end = text.IndexOfAny(['/', '?', '#'], start);
        return end < 0 ? text[start..] : text[start..end];
    }

    /// <summary><c>url.host != nil</c>: there is an authority with a non-empty host.</summary>
    internal static bool HasHost(Uri url)
    {
        if (Authority(url) is not { } authority) return false;
        var host = authority[(authority.LastIndexOf('@') + 1)..];
        if (host.StartsWith('[')) return host.IndexOf(']', StringComparison.Ordinal) > 1;
        var colon = host.IndexOf(':', StringComparison.Ordinal);
        return (colon < 0 ? host : host[..colon]).Length > 0;
    }

    /// <summary><c>url.user != nil || url.password != nil</c>: the authority carries user information, even an empty one.</summary>
    internal static bool HasUserInfo(Uri url) => Authority(url)?.Contains('@', StringComparison.Ordinal) == true;

    /// <summary><c>url.query != nil</c>: a "?" before any fragment, even with nothing after it.</summary>
    internal static bool HasQuery(Uri url)
    {
        var text = url.OriginalString;
        var question = text.IndexOf('?', StringComparison.Ordinal);
        var hash = text.IndexOf('#', StringComparison.Ordinal);
        return question >= 0 && (hash < 0 || question < hash);
    }

    /// <summary><c>url.fragment != nil</c>: a "#", even with nothing after it.</summary>
    internal static bool HasFragment(Uri url) => url.OriginalString.Contains('#', StringComparison.Ordinal);
}
