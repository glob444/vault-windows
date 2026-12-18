using Vault.Core;

namespace Vault.App;

// Port of Sources/VaultApp/VaultModel.swift, "MARK: Lock state".
public sealed partial class VaultModel
{
    /// <summary>
    /// Asks Windows Hello (or the account password) and opens the vault. Returns at once; the prompt and
    /// the opening run in a <see cref="VaultTask"/> that checks <c>lockGeneration</c> after the prompt.
    /// </summary>
    public void Unlock() => throw new NotImplementedException();

    /// <summary>Swift's <c>openStore(context: LAContext)</c>: <paramref name="context"/> is the proof of the prompt that just succeeded.</summary>
    private void OpenStore(UserPresenceContext context) => throw new NotImplementedException();

    private void ApplyOpenedStore(VaultStorage.Opened opened) => throw new NotImplementedException();

    public void BeginRecovery(string? archiveURL = null) => throw new NotImplementedException();

    /// <summary>
    /// Authentication happens after the user reviews a fully decoded archive
    /// (or the reset warning). A sleep/lock during authentication invalidates it.
    /// </summary>
    public Task<VaultRecovery.Result> PerformRecoveryAsync(ArchiveRestore? archive, string confirmation,
        CancellationToken cancellationToken = default) => throw new NotImplementedException();

    public void Lock() => throw new NotImplementedException();
}
