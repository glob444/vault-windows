using Vault.Core;

namespace Vault.App;

// Port of Sources/VaultApp/VaultModel.swift, "MARK: Steam sessions".
public sealed partial class VaultModel
{
    public ValueList<Account> SignedInAccounts => Accounts.Filter(account => account.WebSession is not null && !account.Archived);

    public int PendingCount(Account account) => Confirmations.Get(account.Id)?.Count ?? 0;

    public int TotalPending => SignedInAccounts.Sum(PendingCount);

    /// <summary>One-click sign-in: login, password and a fresh Guard code all come from the vault.</summary>
    public void SignIn(Account account) => throw new NotImplementedException();

    public void SignOut(Account account) => throw new NotImplementedException();

    private Task<SteamConfirmations> ClientAsync(Account account, CancellationToken cancellationToken = default) =>
        throw new NotImplementedException();

    /// <summary>
    /// Fetches the pending list for one account. Vault never does this on its own:
    /// it runs only when the Confirmations window opens, when Refresh is pressed
    /// there, and after an accept/deny. So the accounts are only seen hitting
    /// Steam through their selected routes while you are actually looking.
    /// </summary>
    public Task RefreshConfirmationsAsync(Account account, CancellationToken cancellationToken = default) =>
        throw new NotImplementedException();

    public Task<ConfirmationDetails> ConfirmationDetailsAsync(Confirmation confirmation, Guid accountID,
        CancellationToken cancellationToken = default) => throw new NotImplementedException();

    public Task RespondAsync(ValueList<Confirmation> confs, Account account, bool accept,
        CancellationToken cancellationToken = default) => throw new NotImplementedException();

    /// <summary>For extensions in other files (the document setter is private).</summary>
    public void ReplaceDocument(VaultDocument doc) => throw new NotImplementedException();

    public bool Persist(VaultDocument proposed) => throw new NotImplementedException();
}
