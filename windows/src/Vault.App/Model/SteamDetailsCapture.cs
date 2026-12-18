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
    public void SetSteamDetailsOptions(SteamDetailsOptions options, Guid accountID) => throw new NotImplementedException();

    /// <summary>
    /// Called only after the browser capability, observed Steam identity and page
    /// have been verified. No Steam web session or network fetch is involved.
    /// Throws <see cref="AssistError"/> or <see cref="SteamWebError"/>.
    /// </summary>
    public SteamDetailCaptureResult CaptureSteamDetail(Guid accountID, string steamID, string page, SteamDetail detail, string value,
        bool redemptionConfirmed = false) => throw new NotImplementedException();

    private SteamDetailCaptureResult SaveSteamDetail(Guid accountID, string steamID, string page, SteamDetail detail, string value,
        bool redemptionConfirmed) => throw new NotImplementedException();
}
