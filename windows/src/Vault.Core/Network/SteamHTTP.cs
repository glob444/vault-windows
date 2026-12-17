namespace Vault.Core;

// Port of `enum SteamHTTP` from Sources/VaultCore/SteamWebSession.swift (the rest of that file is
// Model/SteamWebSession.cs).

/// <summary>Auth and confirmations share the explicitly routed, cookie-less transport.</summary>
internal static class SteamHTTP
{
    internal const string MobileUA = "Dalvik/2.1.0 (Linux; U; Android 9; Valve Steam App Version/3)";

    /// <summary>
    /// <c>key=value</c> pairs joined with "&amp;". Values are percent-encoded outside
    /// <c>CharacterSet.alphanumerics</c> plus "-._~"; Foundation encodes every non-ASCII character whatever the set,
    /// so this is <see cref="SwiftString.IsUrlUnreserved"/>. Keys are written as given.
    /// </summary>
    internal static string FormEncode(IEnumerable<(string Key, string Value)> items) =>
        string.Join("&", items.Select(item => $"{item.Key}={SwiftString.AddingPercentEncoding(item.Value, SwiftString.IsUrlUnreserved)}"));

    internal static Task<(byte[] Data, HTTPURLResponse Response)> SendAsync(URLRequest request, SteamConnection connection,
        CancellationToken cancellationToken = default) =>
        connection.SendAsync(request, cancellationToken);
}
