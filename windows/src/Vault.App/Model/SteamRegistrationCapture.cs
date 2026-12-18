using Vault.Core;

namespace Vault.App;

// Port of Sources/VaultApp/SteamRegistrationCapture.swift.
public sealed partial class VaultModel
{
    public Guid? CreateSteamRegistrationDraft() => throw new NotImplementedException();

    /// <summary>Throws <see cref="AssistError"/> or <see cref="SteamWebError"/>.</summary>
    public void CaptureSteamRegistration(Guid accountID, SteamRegistrationInput input) => throw new NotImplementedException();

    /// <summary>Throws <see cref="AssistError"/> or <see cref="SteamWebError"/>.</summary>
    public void FinishSteamRegistration(Guid accountID, string? observedName = null, string? steamID = null) =>
        throw new NotImplementedException();
}
