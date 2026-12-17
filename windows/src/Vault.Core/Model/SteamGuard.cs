using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Vault.Core;

// Port of Sources/VaultCore/SteamGuard.swift.

/// <summary>
/// Steam Guard code and confirmation-key math. Pure functions, no I/O.
/// Mirrors the reference implementation used by the engine (steam-totp).
/// </summary>
public static class SteamGuard
{
    /// <summary>Swift's <c>[Character]</c>; every member is ASCII, so the string indexes the same way.</summary>
    public const string Alphabet = "23456789BCDFGHJKMNPQRTVWXY";
    public const long Period = 30;

    /// <summary>Five-character login code for <paramref name="sharedSecret"/> at Unix <paramref name="time"/> (seconds).</summary>
    public static string Code(ReadOnlySpan<byte> sharedSecret, long time)
    {
        // Swift's `UInt64(time / period)` traps on a negative counter; `checked` throws instead of wrapping.
        Span<byte> message = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(message, checked((ulong)(time / Period)));
        Span<byte> mac = stackalloc byte[HMACSHA1.HashSizeInBytes];
        _ = HMACSHA1.HashData(sharedSecret, message, mac);
        var start = mac[19] & 0x0F;
        var full = ((uint)(mac[start] & 0x7F) << 24) | ((uint)mac[start + 1] << 16) | ((uint)mac[start + 2] << 8) | mac[start + 3];
        var output = new StringBuilder(5);
        for (var i = 0; i < 5; i++)
        {
            _ = output.Append(Alphabet[(int)(full % 26)]);
            full /= 26;
        }
        return output.ToString();
    }

    /// <summary>Same as <see cref="Code(ReadOnlySpan{byte}, long)"/> for a base64 secret as stored in a maFile.</summary>
    public static string? Code(string sharedSecretBase64, long time)
    {
        if (SwiftBase64.Decode(sharedSecretBase64) is not { } secret) return null;
        try { return Code(secret, time); }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }

    /// <summary>Seconds until the current code rolls over (1...30).</summary>
    public static int SecondsRemaining(long time) => (int)(Period - (time % Period));

    /// <summary>Key for the mobile confirmations endpoint. <paramref name="tag"/> is e.g. "conf", "allow", "cancel", "details".</summary>
    public static string ConfirmationKey(ReadOnlySpan<byte> identitySecret, long time, string tag)
    {
        var tagBytes = Encoding.UTF8.GetBytes(tag);
        var message = new byte[8 + Math.Min(tagBytes.Length, 32)];
        // Swift's `UInt64(time)` traps on a negative time; `checked` throws instead of wrapping.
        BinaryPrimitives.WriteUInt64BigEndian(message, checked((ulong)time));
        tagBytes.AsSpan(0, message.Length - 8).CopyTo(message.AsSpan(8));
        return Convert.ToBase64String(HMACSHA1.HashData(identitySecret, message));
    }

    /// <summary>Deterministic device id derived from the SteamID64, in the "android:" UUID form Steam expects.</summary>
    public static string DeviceID(string steamID)
    {
        var hex = SwiftString.Hex(SHA1.HashData(Encoding.UTF8.GetBytes(steamID)));
        return "android:" + string.Join("-", hex[0..8], hex[8..12], hex[12..16], hex[16..20], hex[20..32]);
    }
}
