using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vault.Core;

// Port of Sources/VaultCore/SteamTime.swift. The Swift actor's state (offset and last sync) is guarded by a
// lock; its members are synchronous here because each one only reads or writes that state. As with the actor,
// two syncs may overlap while they wait for Steam, and the last to finish sets the offset.

/// <summary>Keeps the offset between this PC's clock and Steam's clock so codes line up.</summary>
public sealed class SteamTime
{
    public static SteamTime Shared { get; } = new();

    private readonly Lock mutex = new();
    private long offset;
    private DateTimeOffset? lastSync;

    /// <summary>Unix seconds as Steam sees them.</summary>
    public long Now()
    {
        lock (mutex) return UnixNow() + offset;
    }

    public long CurrentOffset
    {
        get { lock (mutex) return offset; }
    }

    public DateTimeOffset? LastSyncedAt
    {
        get { lock (mutex) return lastSync; }
    }

    /// <summary><c>Int64(Date().timeIntervalSince1970)</c>: whole seconds, rounded toward zero.</summary>
    private static long UnixNow() => (long)DateTimeOffset.UtcNow.ToUnixSeconds();

    private sealed record Envelope
    {
        [JsonPropertyName("response")] public required EnvelopeResponse Response { get; init; }
    }

    private sealed record EnvelopeResponse
    {
        [JsonPropertyName("server_time")] public required string ServerTime { get; init; }
    }

    /// <summary>Asks Steam for its clock and stores the difference. Failure leaves the old offset in place.</summary>
    public async Task<bool> SyncAsync(SteamConnection connection, CancellationToken cancellationToken = default)
    {
        var request = new URLRequest("https://api.steampowered.com/ITwoFactorService/QueryTime/v1/")
        {
            HttpMethod = "POST",
            HttpBody = Encoding.UTF8.GetBytes("steamid=0"),
        };
        request.SetValue("application/x-www-form-urlencoded", forHTTPHeaderField: "Content-Type");
        request.TimeoutInterval = 8;
        try
        {
            var (data, response) = await connection.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode != 200) return false;
            var decoded = VaultJson.Decode<Envelope>(data);
            if (SwiftNumber.ParseInt64(decoded.Response.ServerTime) is not { } serverTime) return false;
            lock (mutex)
            {
                offset = serverTime - UnixNow();
                lastSync = DateTimeOffset.UtcNow;
            }
            return true;
        }
        // Swift's `catch { return false }`: every error a send or a decode reports, cancellation included.
        catch (Exception error) when (error is ProxyError or SteamWebError or CredentialHTTPError or JsonException or OperationCanceledException)
        {
            return false;
        }
    }
}
