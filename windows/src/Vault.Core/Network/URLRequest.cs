namespace Vault.Core;

/// <summary>
/// Foundation's <c>URLRequest</c> as Vault uses it, so Steam code ports line for line. Header names
/// are case-insensitive, as in Foundation. Send <c>Url.OriginalString</c>: <see cref="Uri.AbsoluteUri"/>
/// may re-encode a query that Steam signs.
/// </summary>
public sealed class URLRequest
{
    public URLRequest(Uri url) => Url = url;
    public URLRequest(string url) => Url = new Uri(url, UriKind.Absolute);

    public Uri Url { get; set; }
    public string HttpMethod { get; set; } = "GET";
    public byte[]? HttpBody { get; set; }
    /// <summary>Seconds. Foundation's default is 60.</summary>
    public double TimeoutInterval { get; set; } = 60;

    private readonly Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase);

    /// <summary><c>allHTTPHeaderFields</c>, in the order the fields were first set.</summary>
    public IReadOnlyDictionary<string, string> AllHTTPHeaderFields => headers;

    /// <summary><c>setValue(_:forHTTPHeaderField:)</c>: null removes the field.</summary>
    public void SetValue(string? value, string forHTTPHeaderField)
    {
        if (value is null) _ = headers.Remove(forHTTPHeaderField);
        else headers[forHTTPHeaderField] = value;
    }

    /// <summary><c>value(forHTTPHeaderField:)</c>.</summary>
    public string? Value(string forHTTPHeaderField) => headers.GetValueOrDefault(forHTTPHeaderField);
}

/// <summary>Foundation's <c>HTTPURLResponse</c> as Vault uses it. Header lookup is case-insensitive.</summary>
public sealed class HTTPURLResponse
{
    private readonly Dictionary<string, string> headers;

    public HTTPURLResponse(Uri url, int statusCode, IEnumerable<KeyValuePair<string, string>>? headerFields = null)
    {
        Url = url;
        StatusCode = statusCode;
        headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // Foundation joins a repeated field with ", ".
        foreach (var field in headerFields ?? [])
            headers[field.Key] = headers.TryGetValue(field.Key, out var existing) ? existing + ", " + field.Value : field.Value;
    }

    public Uri Url { get; }
    public int StatusCode { get; }
    public IReadOnlyDictionary<string, string> AllHeaderFields => headers;

    /// <summary><c>value(forHTTPHeaderField:)</c>.</summary>
    public string? Value(string forHTTPHeaderField) => headers.GetValueOrDefault(forHTTPHeaderField);
}
