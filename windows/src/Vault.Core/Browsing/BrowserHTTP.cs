using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Vault.Core;

// Port of Sources/VaultCore/BrowserHTTP.swift.
//
// Swift compares text by user-perceived character: a space or a colon that carries a combining mark is not a
// space or a colon to split(separator:), firstIndex(of:) and hasPrefix. The request line and the header lines
// are therefore read by text element here, so every request is accepted or refused as on the Mac.

public sealed class BrowserHTTPRequest
{
    internal BrowserHTTPRequest(string method, string path, IReadOnlyDictionary<string, string> headers, byte[] body)
    {
        Method = method;
        Path = path;
        Headers = headers;
        Body = body;
    }

    public string Method { get; }
    public string Path { get; }
    /// <summary>Header names are lower-case.</summary>
    public IReadOnlyDictionary<string, string> Headers { get; }
    public byte[] Body { get; }
}

public sealed class BrowserHTTPError : Exception, IEquatable<BrowserHTTPError>
{
    public enum Case { Malformed, TooLarge }

    public Case Kind { get; }

    private BrowserHTTPError(Case kind) => Kind = kind;

    public static BrowserHTTPError Malformed => new(Case.Malformed);
    public static BrowserHTTPError TooLarge => new(Case.TooLarge);

    public override string Message => Kind == Case.Malformed ? "The request is malformed." : "The request is too large.";

    public bool Equals(BrowserHTTPError? other) => other is not null && other.Kind == Kind;
    public override bool Equals(object? obj) => Equals(obj as BrowserHTTPError);
    public override int GetHashCode() => Kind.GetHashCode();
    public static bool operator ==(BrowserHTTPError? left, BrowserHTTPError? right) => left is null ? right is null : left.Equals(right);
    public static bool operator !=(BrowserHTTPError? left, BrowserHTTPError? right) => !(left == right);
}

/// <summary>
/// One bounded request per connection. No chunking, pipelining, duplicate headers,
/// or ambiguous framing is accepted by the credential endpoint.
/// </summary>
public static class BrowserHTTPParser
{
    public const int MaximumBytes = 24_576;

    private static readonly string[] Methods = ["GET", "POST", "OPTIONS"];

    /// <summary>The request, or null while more bytes are needed. Throws <see cref="BrowserHTTPError"/>.</summary>
    public static BrowserHTTPRequest? Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length > MaximumBytes) throw BrowserHTTPError.TooLarge;
        var end = data.IndexOf("\r\n\r\n"u8);
        if (end < 0)
        {
            if (data.Length > 8_192) throw BrowserHTTPError.TooLarge;
            return null;
        }
        if (end > 8_192) throw BrowserHTTPError.Malformed;
        if (ModelText.DecodeUtf8(data[..end]) is not { } head) throw BrowserHTTPError.Malformed;
        var lines = head.Split("\r\n", StringSplitOptions.None);
        var first = SplitOnSpaces(lines[0]);
        if (first.Count != 3 || first[2] != "HTTP/1.1" || !Methods.Contains(first[0], StringComparer.Ordinal)
            || !StartsWithSlashes(first[1], 1) || StartsWithSlashes(first[1], 2))
        {
            throw BrowserHTTPError.Malformed;
        }
        Dictionary<string, string> headers = new(StringComparer.Ordinal);
        foreach (var line in lines.AsSpan(1))
        {
            if (HeaderName(line) is not { } key) throw BrowserHTTPError.Malformed;
            var value = ModelText.TrimmingWhitespaces(line[(key.Length + 1)..]);
            if (headers.ContainsKey(key) || HasControl(value)) throw BrowserHTTPError.Malformed;
            headers[key] = value;
        }
        if (!headers.ContainsKey("host") || headers.ContainsKey("transfer-encoding")) throw BrowserHTTPError.Malformed;
        int length;
        if (headers.TryGetValue("content-length", out var raw))
        {
            if (raw.Length is < 1 or > 5 || raw.AsSpan().ContainsAnyExceptInRange('0', '9')) throw BrowserHTTPError.TooLarge;
            length = int.Parse(raw, NumberStyles.None, CultureInfo.InvariantCulture);
            if (length > 16_384) throw BrowserHTTPError.TooLarge;
        }
        else
        {
            if (first[0] == "POST") throw BrowserHTTPError.Malformed;
            length = 0;
        }
        var expected = end + 4 + length;
        if (data.Length > expected) throw BrowserHTTPError.Malformed;
        if (data.Length != expected) return null;
        return new BrowserHTTPRequest(first[0], first[1], headers, data[(end + 4)..].ToArray());
    }

    /// <summary><c>split(separator: " ", omittingEmptySubsequences: false)</c>: only a space that stands alone separates.</summary>
    private static List<string> SplitOnSpaces(string line)
    {
        List<string> parts = [];
        var start = 0;
        var index = 0;
        while (index < line.Length)
        {
            var size = StringInfo.GetNextTextElementLength(line, index);
            if (size == 1 && line[index] == ' ')
            {
                parts.Add(line[start..index]);
                start = index + 1;
            }
            index += size;
        }
        parts.Add(line[start..]);
        return parts;
    }

    /// <summary><c>hasPrefix("/")</c> and <c>hasPrefix("//")</c>: the first <paramref name="count"/> characters are each a slash and nothing more.</summary>
    private static bool StartsWithSlashes(string text, int count)
    {
        var index = 0;
        for (var found = 0; found < count; found++)
        {
            if (index >= text.Length || text[index] != '/' || StringInfo.GetNextTextElementLength(text, index) != 1) return false;
            index++;
        }
        return true;
    }

    /// <summary>
    /// The lower-case name of a header line, or null when the line is not <c>name:value</c> with a name of letters,
    /// digits and hyphens. The name always has as many characters as the line has before its colon.
    /// </summary>
    private static string? HeaderName(string line)
    {
        // A line that starts with a space or a tab has no valid name either, as has one without a colon.
        var colon = line.IndexOf(':', StringComparison.Ordinal);
        if (colon < 1) return null;
        // A colon that carries a combining mark is not a colon to Swift: the name would run on to a later colon,
        // through this one, and fail the check below.
        if (StringInfo.GetNextTextElementLength(line, colon) != 1) return null;
        return string.Create(colon, line, static (name, source) =>
        {
            for (var index = 0; index < name.Length; index++)
            {
                var c = source[index];
                name[index] = c switch
                {
                    >= 'A' and <= 'Z' => (char)(c + 32),
                    >= 'a' and <= 'z' or >= '0' and <= '9' or '-' => c,
                    // Swift lower-cases with the full Unicode table before it checks the name, and this one
                    // character outside ASCII, the Kelvin sign, becomes "k" there.
                    'K' => 'k',
                    _ => '\0',
                };
            }
        }) is { } name && !name.Contains('\0', StringComparison.Ordinal) ? name : null;
    }

    private static bool HasControl(string value)
    {
        foreach (var c in value)
        {
            if (c < 32 || c == 127) return true;
        }
        return false;
    }
}

public sealed record BrowserHTTPResponse
{
    public BrowserHTTPResponse(int status = 200, IReadOnlyDictionary<string, string>? headers = null, byte[]? body = null)
    {
        Status = status;
        Headers = headers ?? new Dictionary<string, string>(StringComparer.Ordinal);
        Body = body ?? [];
    }

    public int Status { get; init; }
    public IReadOnlyDictionary<string, string> Headers { get; init; }
    public byte[] Body { get; init; }

    public static BrowserHTTPResponse Json(JsonObject value, int status = 200)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new BrowserHTTPResponse(status, new Dictionary<string, string>(StringComparer.Ordinal) { ["Content-Type"] = "application/json" },
            VaultJson.Serialize(value));
    }

    public byte[] Encoded
    {
        get
        {
            Dictionary<string, string> h = new(StringComparer.Ordinal);
            foreach (var (key, value) in Headers) h[key] = value;
            h["Content-Length"] = Body.Length.ToString(CultureInfo.InvariantCulture);
            h["Connection"] = "close";
            h["Cache-Control"] = "no-store";
            h["X-Content-Type-Options"] = "nosniff";
            h["Referrer-Policy"] = "no-referrer";
            var reason = Status == 200 ? "OK" : Status == 204 ? "No Content" : "Rejected";
            var head = new StringBuilder("HTTP/1.1 ").Append(Status.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(reason).Append("\r\n");
            foreach (var (key, value) in h.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                _ = head.Append(key).Append(": ").Append(value).Append("\r\n");
            }
            return [.. Encoding.UTF8.GetBytes(head.Append("\r\n").ToString()), .. Body];
        }
    }
}
