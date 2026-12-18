using Vault.Core;

namespace Vault.App;

// Port of Sources/VaultApp/SteamDetailsCapture.swift.

public sealed record SteamDetailCaptureResult(SteamDetailCaptureResult.OutcomeKind Outcome, string Message)
{
    /// <summary>Swift's nested <c>enum Outcome: String</c>; its raw values are the member names with a lower-case first letter.</summary>
    public enum OutcomeKind { Saved, AlreadySaved, Kept, Conflict }
}

public sealed partial class VaultModel
{
    public void SetSteamDetailsOptions(SteamDetailsOptions options, Guid accountID)
    {
        if (Accounts.FirstOrDefault(candidate => candidate.Id == accountID) is not { } account) return;
        Update(account with { SteamDetailsOptions = options });
    }

    /// <summary>
    /// Called only after the browser capability, observed Steam identity and page
    /// have been verified. No Steam web session or network fetch is involved.
    /// Throws <see cref="AssistError"/> or <see cref="SteamWebError"/>.
    /// </summary>
    public SteamDetailCaptureResult CaptureSteamDetail(Guid accountID, string steamID, string page, SteamDetail detail, string value,
        bool redemptionConfirmed = false)
    {
        try
        {
            var result = SaveSteamDetail(accountID, steamID, page, detail, value, redemptionConfirmed);
            BrowserCaptureNotices = BrowserCaptureNotices.SetItem(accountID, new BrowserCaptureNotice(result.Message,
                Successful: result.Outcome is SteamDetailCaptureResult.OutcomeKind.Saved or SteamDetailCaptureResult.OutcomeKind.AlreadySaved));
            var fields = Accounts.FirstOrDefault(candidate => candidate.Id == accountID)?.Fields.Filter(candidate =>
                detail.Matches(candidate) && (!detail.IsRedemption() || WalletCode.Fingerprint(candidate.Value) == WalletCode.Fingerprint(value)))
                ?? ValueList<Field>.Empty;
            var field = fields.Count == 1 ? fields[0] : null;
            var receipt = new BrowserCaptureReceipt(detail, result.Outcome, result.Message,
                Value: field?.Value,
                ObservedValue: result.Outcome is SteamDetailCaptureResult.OutcomeKind.Kept or SteamDetailCaptureResult.OutcomeKind.Conflict ? value : null,
                FieldLabel: field?.Label);
            var receipts = BrowserCaptureReceipts.Get(accountID) ?? ValueList<BrowserCaptureReceipt>.Empty;
            // A reload that confirms the same saved value is not a new save.
            if (result.Outcome == SteamDetailCaptureResult.OutcomeKind.Saved || !receipts.Any(other =>
                other.Detail == detail && other.Value == receipt.Value && other.ObservedValue == receipt.ObservedValue
                && (other.Outcome == result.Outcome
                    || (result.Outcome == SteamDetailCaptureResult.OutcomeKind.AlreadySaved && other.Outcome == SteamDetailCaptureResult.OutcomeKind.Saved))))
            {
                receipts = receipts.Insert(0, receipt);
                BrowserCaptureReceipts = BrowserCaptureReceipts.SetItem(accountID, receipts.Take(20).ToValueList());
            }
            if (Accounts.FirstOrDefault(candidate => candidate.Id == accountID) is { } account) BrowserReceiptDidCapture?.Invoke(receipt, account);
            return result;
        }
        catch (SteamWebError)
        {
            BrowserCaptureNotices = BrowserCaptureNotices.SetItem(accountID, new BrowserCaptureNotice(
                $"Could not save {detail.Label()}. Keep the Steam page open; Vault will retry after the connection or storage issue is resolved.",
                Successful: false));
            throw;
        }
    }

    private SteamDetailCaptureResult SaveSteamDetail(Guid accountID, string steamID, string page, SteamDetail detail, string value,
        bool redemptionConfirmed)
    {
        if (!Unlocked || !FlushHistory(accountID) || Document is not { } doc) throw AssistError.Denied;
        var index = doc.Accounts.FirstIndex(candidate => candidate.Id == accountID);
        if (index < 0) throw AssistError.Denied;
        var previous = doc.Accounts[index];
        var options = previous.SteamDetailsOptions ?? new SteamDetailsOptions();
        // Autosave is always on: any verified detail for this account is saved.
        if (previous.SteamID != steamID || previous.Archived) throw AssistError.Denied;
        _ = BrowserProxyFor(accountID);
        if (detail.IsRedemption() && !redemptionConfirmed) throw AssistError.Denied;
        value = SteamCapturePolicy.ValidatedValue(value, detail, page, steamID);
        var matches = Enumerable.Range(0, previous.Fields.Count).Where(candidate => detail.Matches(previous.Fields[candidate])).ToList();
        var updated = previous;
        if (detail.IsRedemption())
        {
            // Redemptions accumulate; the replace-existing setting applies only
            // to single-value details such as the trade URL and API key.
            int? existing = null;
            foreach (var candidate in matches)
            {
                if (WalletCode.Fingerprint(previous.Fields[candidate].Value) != WalletCode.Fingerprint(value)) continue;
                existing = candidate;
                break;
            }
            if (existing is { } saved && previous.Fields[saved].Kind == FieldKind.Secret
                && previous.Fields[saved].Label.StartsWith(detail.RedeemedLabel(), StringComparison.Ordinal))
            {
                return new SteamDetailCaptureResult(SteamDetailCaptureResult.OutcomeKind.AlreadySaved,
                    $"This {ModelText.Lowercased(detail.Label())} is already saved in Vault for future reference.");
            }
            var label = detail.RedeemedLabel() + SwiftDate.Iso8601(DateTimeOffset.UtcNow)[..10];
            if (existing is { } replaced)
            {
                updated = updated with { Fields = updated.Fields.SetItem(replaced, updated.Fields[replaced] with { Label = label, Value = value, Kind = FieldKind.Secret }) };
            }
            else
            {
                updated = updated with { Fields = updated.Fields.Add(new Field { Label = label, Value = value, Kind = FieldKind.Secret }) };
            }
        }
        else if (matches.Count > 1)
        {
            return new SteamDetailCaptureResult(SteamDetailCaptureResult.OutcomeKind.Conflict,
                $"Multiple {detail.Label()} fields found. Remove the duplicate in Vault, then retry.");
        }
        else if (matches.Count == 1)
        {
            var fieldIndex = matches[0];
            var old = updated.Fields[fieldIndex];
            if (old.Value.TrimmingWhitespaceAndNewlines().Length != 0 && old.Value != value && !options.UpdateExisting)
            {
                return new SteamDetailCaptureResult(SteamDetailCaptureResult.OutcomeKind.Kept,
                    $"Kept your saved {detail.Label()}. Enable Update existing values in Vault to replace it.");
            }
            updated = updated with { Fields = updated.Fields.SetItem(fieldIndex, old with { Value = value, Kind = detail.Kind() }) };
        }
        else
        {
            updated = updated with { Fields = updated.Fields.Add(new Field { Label = detail.Label(), Value = value, Kind = detail.Kind() }) };
        }
        if (updated.Fields == previous.Fields)
        {
            return new SteamDetailCaptureResult(SteamDetailCaptureResult.OutcomeKind.AlreadySaved, $"{detail.Label()} is already saved in Vault.");
        }
        updated = updated with
        {
            SteamDetailsLastSavedAt = DateTimeOffset.UtcNow,
            SteamDetailsSummary = $"Saved {detail.Label()} from your account browser.",
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        doc = doc with { Accounts = doc.Accounts.SetItem(index, updated) };
        if (!Persist(doc, [ChangeEntry(previous, updated)]))
        {
            throw SteamWebError.Steam("Vault could not save this detail. Keep the Steam page open and check Vault; saving will retry automatically.");
        }
        StatusMessage = $"Saved {detail.Label()} for {updated.DisplayName}";
        return new SteamDetailCaptureResult(SteamDetailCaptureResult.OutcomeKind.Saved, detail.IsRedemption()
            ? $"{detail.Label()} saved to Vault for future reference. It is marked as {(detail == SteamDetail.GameKey ? "activated" : "redeemed")}."
            : $"{detail.Label()} saved to Vault for future reference.");
    }
}
