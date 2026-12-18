using System.Text.Json.Nodes;
using Vault.Core;

namespace Vault.App;

// Port of Sources/VaultApp/BrowserCaptureNotice.swift.

/// <summary>Raw values (Swift <c>enum BrowserCaptureStatus: String, Decodable</c>): ready, signedOut, wrongAccount, unconfirmed.</summary>
public enum BrowserCaptureStatus { Ready, SignedOut, WrongAccount, Unconfirmed }

public sealed record BrowserCaptureNotice(string Message, bool Successful, bool WaitingForSignIn = false);

/// <summary>
/// Short-lived receipts stay in the unlocked native app. The browser can read
/// them only through its account-bound native grant, never through capture HTTP.
/// </summary>
public sealed record BrowserCaptureReceipt(SteamDetail Detail, SteamDetailCaptureResult.OutcomeKind Outcome, string Message,
    string? Value, string? ObservedValue, string? FieldLabel)
{
    public Guid Id { get; } = Guid.NewGuid();

    public DateTimeOffset RecordedAt { get; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// Cards shown at once in the browser overlay. One page can save several
    /// details back to back (backpack.tf shows its API key and access token
    /// together), so a new receipt must not hide the one before it.
    /// </summary>
    public const int VisibleLimit = 4;

    /// <summary>
    /// Adds <paramref name="receipt"/> as the newest card. A newer receipt replaces an older one
    /// for the same detail; redemptions are distinct codes, so each keeps its card.
    /// </summary>
    public static ValueList<BrowserCaptureReceipt> Merging(BrowserCaptureReceipt receipt, ValueList<BrowserCaptureReceipt> into) =>
        throw new NotImplementedException();

    /// <summary>Swift's <c>var json: [String: Any]</c>: what the browser extension receives.</summary>
    public JsonObject Json => throw new NotImplementedException();

    /// <summary>Never prints the captured value (a record's generated <c>ToString</c> would).</summary>
    public override string ToString() => "<BrowserCaptureReceipt: redacted>";
}

public sealed partial class VaultModel
{
    /// <summary>Throws <see cref="AssistError"/> denied.</summary>
    public void ReportBrowserCaptureStatus(BrowserCaptureStatus status, Guid accountID, SteamDetail detail, string observedSteamID) =>
        throw new NotImplementedException();
}
