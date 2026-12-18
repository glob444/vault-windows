using Vault.Core;

namespace Vault.App;

// Port of Sources/VaultApp/SteamGuardSetupService.swift. Only the members that other files use are declared.

/// <summary>Swift's <c>struct SteamGuardSetupPresentation: Identifiable</c>: the account whose setup sheet is up.</summary>
public sealed record SteamGuardSetupPresentation(Guid Id);

/// <summary>Adds a Steam Guard authenticator to an account, step by step. Owned lazily by the model; its sheet observes it.</summary>
public sealed class SteamGuardSetupService : ModelObject, IDisposable
{
    public enum Step { Working, LoginCode, Phone, PhoneEmail, PhoneCode, Activation, Done, Failed }

    public sealed record Input(string Value, string Country, string RevocationCode)
    {
        /// <summary>Never prints what the user typed (a record's generated <c>ToString</c> would).</summary>
        public override string ToString() => "<Input: redacted>";
    }

    /// <summary>
    /// Swift's injected sign-in <c>(String, String, @Sendable () async -> String?) async throws -> SteamAuth.Tokens</c>:
    /// login, password and the Guard code source.
    /// </summary>
    public delegate Task<SteamAuth.Tokens> Authenticate(string login, string password,
        Func<CancellationToken, Task<string?>> code, CancellationToken cancellationToken);

    public Step CurrentStep
    {
        get => throw new NotImplementedException();
        set => throw new NotImplementedException();
    }

    public string Message
    {
        get => throw new NotImplementedException();
        set => throw new NotImplementedException();
    }

    public string RecoveryCode
    {
        get => throw new NotImplementedException();
        set => throw new NotImplementedException();
    }

    public string AccountName
    {
        get => throw new NotImplementedException();
        set => throw new NotImplementedException();
    }

    public string Country
    {
        get => throw new NotImplementedException();
        set => throw new NotImplementedException();
    }

    public bool RecoverySaveVerified => throw new NotImplementedException();

    /// <summary>The backup file written by <see cref="SaveBackup"/> (Swift <c>backupURL</c>).</summary>
    public string? BackupURL => throw new NotImplementedException();

    public bool RequiresExternalBackup => throw new NotImplementedException();

    public bool HasActiveOperation => throw new NotImplementedException();

    public SteamGuardSetupService(VaultModel model, Func<SteamConnection, SteamAuthenticator>? makeAuthenticator = null,
        Authenticate? authenticate = null, bool? requiresExternalBackup = null) => throw new NotImplementedException();

    public void Start(Guid accountID) => throw new NotImplementedException();

    public void Submit(string value = "", string country = "", string revocationCode = "") => throw new NotImplementedException();

    public void Close() => throw new NotImplementedException();

    public void Lock() => throw new NotImplementedException();

    public void AccountChanged(Account old, Account? @new) => throw new NotImplementedException();

    /// <summary>Writes the revocation code backup and reads it back. Throws when the copy cannot be verified.</summary>
    public void SaveBackup(string url) => throw new NotImplementedException();

    /// <summary>Windows addition, called by <see cref="VaultModel.Dispose"/> at quit: as <see cref="Lock"/>.</summary>
    public void Dispose() => throw new NotImplementedException();
}
