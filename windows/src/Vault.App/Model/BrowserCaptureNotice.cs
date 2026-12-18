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
    public static ValueList<BrowserCaptureReceipt> Merging(BrowserCaptureReceipt receipt, ValueList<BrowserCaptureReceipt> into)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        ArgumentNullException.ThrowIfNull(into);
        var rest = into.Filter(other => receipt.Detail.IsRedemption() ? other.Id != receipt.Id : other.Detail != receipt.Detail);
        return rest.Insert(0, receipt).Take(VisibleLimit).ToValueList();
    }

    /// <summary>Swift's <c>var json: [String: Any]</c>: what the browser extension receives.</summary>
    public JsonObject Json
    {
        get
        {
            var result = new JsonObject
            {
                ["id"] = Id.UuidString(),
                ["detail"] = Detail.RawValue(),
                ["label"] = Detail.Label(),
                ["outcome"] = Outcome.RawValue(),
                ["message"] = Message,
                ["recordedAt"] = RecordedAt.ToUnixSeconds() * 1000,
            };
            // Swift: assigning nil to a dictionary key leaves the key out.
            if (Value is not null) result["value"] = Value;
            if (ObservedValue is not null) result["observedValue"] = ObservedValue;
            if (FieldLabel is not null) result["fieldLabel"] = FieldLabel;
            return result;
        }
    }

    /// <summary>Never prints the captured value (a record's generated <c>ToString</c> would).</summary>
    public override string ToString() => "<BrowserCaptureReceipt: redacted>";
}

public sealed partial class VaultModel
{
    /// <summary>Throws <see cref="AssistError"/> denied.</summary>
    public void ReportBrowserCaptureStatus(BrowserCaptureStatus status, Guid accountID, SteamDetail detail, string observedSteamID)
    {
        if (!Unlocked || Accounts.FirstOrDefault(candidate => candidate.Id == accountID) is not { Archived: false } account) throw AssistError.Denied;
        string message;
        switch (status)
        {
            case BrowserCaptureStatus.Ready:
                if (observedSteamID != account.SteamID) throw AssistError.Denied;
                // A reconnect must not erase the previous save/failure notice.
                if (!(BrowserCaptureNotices.Get(accountID) is null || BrowserCaptureNotices.Get(accountID)?.WaitingForSignIn == true)) return;
                message = "Read-only autosave connected. Save confirmations appear here in Vault.";
                break;
            case BrowserCaptureStatus.SignedOut:
                if (observedSteamID.Length != 0) throw AssistError.Denied;
                message = $"Sign in to this account in Chrome to save {detail.Label()}.";
                break;
            case BrowserCaptureStatus.WrongAccount:
                if (observedSteamID.Length == 0 || observedSteamID == account.SteamID) throw AssistError.Denied;
                message = "Chrome is signed in to a different Steam account. Nothing was saved.";
                break;
            case BrowserCaptureStatus.Unconfirmed:
                if (observedSteamID != account.SteamID || !detail.IsRedemption()) throw AssistError.Denied;
                message = $"Steam did not confirm {(detail == SteamDetail.GameKey ? "activation" : "redemption")}. This {ModelText.Lowercased(detail.Label())} has not been saved.";
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(status), status, null);
        }
        BrowserCaptureNotices = BrowserCaptureNotices.SetItem(accountID, new BrowserCaptureNotice(message, Successful: false,
            WaitingForSignIn: status is BrowserCaptureStatus.SignedOut or BrowserCaptureStatus.WrongAccount));
    }
}
