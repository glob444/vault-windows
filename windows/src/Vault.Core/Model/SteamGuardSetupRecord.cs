using System.Text.Json.Serialization;

namespace Vault.Core;

// Port of `struct SteamGuardSetupRecord` from Sources/VaultCore/SteamAuthenticator.swift. The rest of that
// file belongs to another package.

/// <summary>Swift's nested <c>SteamGuardSetupRecord.Stage</c>, hoisted because the record has a <c>Stage</c> property.</summary>
public enum SteamGuardSetupRecordStage { Requesting, Phone, PhoneEmail, PhoneSMS, Activation }

/// <summary>
/// Persisted before requesting enrollment, and again before activation. Pending
/// secrets must never be advertised as an active authenticator or discarded.
/// </summary>
public sealed record SteamGuardSetupRecord
{
    [JsonPropertyName("stage")] public SteamGuardSetupRecordStage Stage { get; init; } = SteamGuardSetupRecordStage.Requesting;
    /// <summary>Defaults to "android:" and a new lower-case UUID, as Swift's <c>init(deviceID:)</c> does.</summary>
    [JsonPropertyName("deviceID")] public string DeviceID { get; init; } = "android:" + Guid.NewGuid().UuidString().ToLowerInvariant();
    [JsonPropertyName("secrets")] public GuardSecrets? Secrets { get; init; }
    [JsonPropertyName("serverTimeOffset")] public long ServerTimeOffset { get; init; }
    [JsonPropertyName("emailHint")] public string? EmailHint { get; init; }
    [JsonPropertyName("phoneNumber")] public string? PhoneNumber { get; init; }
    [JsonPropertyName("country")] public string? Country { get; init; }
    [JsonPropertyName("startedAt")] public DateTimeOffset StartedAt { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>Never prints the pending secrets (a record's generated <c>ToString</c> would).</summary>
    public override string ToString() => $"<SteamGuardSetupRecord: {Stage.RawValue()}>";
}
