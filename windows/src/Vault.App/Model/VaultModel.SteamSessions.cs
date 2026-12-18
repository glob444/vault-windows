using System.Globalization;
using System.Security.Cryptography;
using Vault.Core;

namespace Vault.App;

// Port of Sources/VaultApp/VaultModel.swift, "MARK: Steam sessions".
public sealed partial class VaultModel
{
    public ValueList<Account> SignedInAccounts => Accounts.Filter(account => account.WebSession is not null && !account.Archived);

    public int PendingCount(Account account) => Confirmations.Get(account.Id)?.Count ?? 0;

    public int TotalPending => SignedInAccounts.Sum(PendingCount);

    /// <summary>One-click sign-in: login, password and a fresh Guard code all come from the vault.</summary>
    public void SignIn(Account account)
    {
        ArgumentNullException.ThrowIfNull(account);
        if (!Unlocked || IsArchived(account.Id) || SigningIn.Contains(account.Id)) return;
        if (account.Password.Length == 0)
        {
            ConfirmationErrors = ConfirmationErrors.SetItem(account.Id, "Add the account password first.");
            return;
        }
        if (account.GuardSecrets?.SharedSecret is not { } secret)
        {
            ConfirmationErrors = ConfirmationErrors.SetItem(account.Id, "No Steam Guard secret on this account.");
            return;
        }
        SigningIn = SigningIn.Insert(account.Id);
        ConfirmationErrors = ConfirmationErrors.Remove(account.Id);
        var connection = SteamNetwork.Connection(account.Id);
        var login = account.Login;
        var password = account.Password;
        var id = account.Id;
        var generation = lockGeneration;
        _ = VaultTask.Run(async cancellation =>
        {
            try
            {
                var tokens = await new SteamAuth(connection).SignInAsync(login, password,
                    _ => Task.FromResult(SteamGuard.Code(secret, SteamTime.Shared.Now())), cancellation);
                if (!Unlocked || generation != lockGeneration) return;
                SetSession(new WebSession { SteamID = tokens.SteamID, AccessToken = tokens.AccessToken, RefreshToken = tokens.RefreshToken }, id);
                StatusMessage = $"Signed in {login}";
                SigningIn = SigningIn.Remove(id);
            }
            catch (Exception error)
            {
                if (!Unlocked || generation != lockGeneration) return;
                SigningIn = SigningIn.Remove(id);
                ConfirmationErrors = ConfirmationErrors.SetItem(id, error.Message);
            }
        });
    }

    public void SignOut(Account account)
    {
        ArgumentNullException.ThrowIfNull(account);
        SetSession(null, account.Id);
        Confirmations = Confirmations.Remove(account.Id);
        ConfirmationErrors = ConfirmationErrors.Remove(account.Id);
    }

    private async Task<SteamConfirmations> ClientAsync(Account account, CancellationToken cancellationToken = default)
    {
        var generation = lockGeneration;
        if (!Unlocked) throw SteamWebError.NotSignedIn;
        var connection = SteamNetwork.Connection(account.Id);
        if (account.WebSession is not { } session) throw SteamWebError.NotSignedIn;
        if (account.GuardSecrets?.IdentitySecretData is not { } secret) throw SteamWebError.Steam("No identity secret on this account.");
        try
        {
            if (session.RefreshTokenExpired)
            {
                SetSession(null, account.Id);
                throw SteamWebError.SessionExpired;
            }
            if (session.AccessTokenStale)
            {
                try
                {
                    var accessToken = await SteamAuth.RefreshAccessTokenAsync(session.RefreshToken, session.SteamID, connection, cancellationToken);
                    if (!Unlocked || generation != lockGeneration) throw new OperationCanceledException();
                    session = session with { AccessToken = accessToken, AccessTokenSetAt = DateTimeOffset.UtcNow };
                    SetSession(session, account.Id);
                }
                catch (SteamWebError error) when (error.Kind == SteamWebError.Case.SessionExpired)
                {
                    if (!Unlocked || generation != lockGeneration) throw new OperationCanceledException();
                    SetSession(null, account.Id);
                    throw SteamWebError.SessionExpired;
                }
            }
            var deviceID = account.GuardSecrets?.DeviceID ?? SteamGuard.DeviceID(session.SteamID);
            return new SteamConfirmations(session, secret, deviceID, connection);
        }
        finally
        {
            // The client keeps a copy of its own; this decoded copy of the identity secret is done with.
            CryptographicOperations.ZeroMemory(secret);
        }
    }

    /// <summary>
    /// Fetches the pending list for one account. Vault never does this on its own:
    /// it runs only when the Confirmations window opens, when Refresh is pressed
    /// there, and after an accept/deny. So the accounts are only seen hitting
    /// Steam through their selected routes while you are actually looking.
    /// </summary>
    public async Task RefreshConfirmationsAsync(Account account, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        if (account.WebSession is null || IsArchived(account.Id) || LoadingConfirmations.Contains(account.Id)) return;
        var generation = lockGeneration;
        LoadingConfirmations = LoadingConfirmations.Insert(account.Id);
        try
        {
            try
            {
                var c = await ClientAsync(account, cancellationToken);
                var list = await c.FetchAsync(SteamTime.Shared.Now(), cancellationToken);
                if (!Unlocked || generation != lockGeneration) return;
                Confirmations = Confirmations.SetItem(account.Id, list);
                ConfirmationErrors = ConfirmationErrors.Remove(account.Id);
            }
            catch (Exception error)
            {
                if (!Unlocked || generation != lockGeneration) return;
                ConfirmationErrors = ConfirmationErrors.SetItem(account.Id, error.Message);
                if (error is SteamWebError { Kind: SteamWebError.Case.SessionExpired })
                {
                    SetSession(null, account.Id);
                    Confirmations = Confirmations.Remove(account.Id);
                }
            }
        }
        finally
        {
            if (generation == lockGeneration) LoadingConfirmations = LoadingConfirmations.Remove(account.Id);
        }
    }

    public async Task<ConfirmationDetails> ConfirmationDetailsAsync(Confirmation confirmation, Guid accountID,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(confirmation);
        var generation = lockGeneration;
        if (!Unlocked || Accounts.FirstOrDefault(candidate => candidate.Id == accountID) is not { } account || account.Archived ||
            !IsPending(confirmation, accountID))
        {
            throw SteamWebError.Steam("This confirmation is no longer available. Refresh the list.");
        }
        var client = await ClientAsync(account, cancellationToken);
        var time = SteamTime.Shared.Now();
        cancellationToken.ThrowIfCancellationRequested();
        if (!Unlocked || generation != lockGeneration ||
            Accounts.FirstOrDefault(candidate => candidate.Id == accountID)?.WebSession?.SteamID != client.Session.SteamID)
        {
            throw SteamWebError.NotSignedIn;
        }
        var details = await client.DetailsAsync(confirmation, time, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (!Unlocked || generation != lockGeneration ||
            Accounts.FirstOrDefault(candidate => candidate.Id == accountID) is not { } current ||
            current.WebSession?.SteamID != client.Session.SteamID ||
            current.GuardSecrets != account.GuardSecrets || current.Login != account.Login || current.SteamID != account.SteamID ||
            !IsPending(confirmation, accountID))
        {
            throw SteamWebError.NotSignedIn;
        }
        return details;
    }

    /// <summary>Whether the list last fetched for the account still holds this confirmation (same id and nonce).</summary>
    private bool IsPending(Confirmation confirmation, Guid accountID) =>
        Confirmations.Get(accountID)?.Any(listed => listed.Id == confirmation.Id && listed.Nonce == confirmation.Nonce) == true;

    public async Task RespondAsync(ValueList<Confirmation> confs, Account account, bool accept,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(confs);
        ArgumentNullException.ThrowIfNull(account);
        if (!Unlocked || confs.IsEmpty || IsArchived(account.Id)) return;
        var generation = lockGeneration;
        try
        {
            var c = await ClientAsync(account, cancellationToken);
            var t = SteamTime.Shared.Now();
            if (t <= lastActionTime) t = lastActionTime + 1;   // Steam rejects a reused action timestamp
            lastActionTime = t;
            if (!Unlocked || generation != lockGeneration) return;
            await c.RespondAsync(confs, accept, t, cancellationToken);
            if (!Unlocked || generation != lockGeneration) return;
            var ids = confs.Select(conf => conf.Id).ToHashSet(StringComparer.Ordinal);
            if (Confirmations.Get(account.Id) is { } listed)
            {
                Confirmations = Confirmations.SetItem(account.Id, listed.RemoveAll(conf => ids.Contains(conf.Id)));
            }
            StatusMessage = string.Create(CultureInfo.InvariantCulture,
                $"{(accept ? "Accepted" : "Denied")} {confs.Count} for {account.DisplayName}");
            ConfirmationErrors = ConfirmationErrors.Remove(account.Id);
        }
        catch (Exception error)
        {
            if (!Unlocked || generation != lockGeneration) return;
            ConfirmationErrors = ConfirmationErrors.SetItem(account.Id, error.Message);
            if (error is SteamWebError { Kind: SteamWebError.Case.SessionExpired })
            {
                SetSession(null, account.Id);
                Confirmations = Confirmations.Remove(account.Id);
                return;
            }
        }
        if (!Unlocked || generation != lockGeneration) return;
        await RefreshConfirmationsAsync(account, cancellationToken);
    }

    /// <summary>For extensions in other files (the document setter is private).</summary>
    public void ReplaceDocument(VaultDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (Document == doc) return;
        foreach (var old in Accounts)
        {
            var current = doc.Accounts.FirstOrDefault(candidate => candidate.Id == old.Id);
            GuardSetup.AccountChanged(old, current);
            Cargo.AccountChanged(old, current);
            if (current is null || current.Login != old.Login || current.SteamID != old.SteamID ||
                current.Password != old.Password || current.GuardSecrets != old.GuardSecrets ||
                current.Archived != old.Archived || current.SteamDetailsOptions != old.SteamDetailsOptions ||
                current.SteamRegistration?.Pending != old.SteamRegistration?.Pending)
            {
                Browser.Revoke(old.Id);
            }
        }
        Document = doc;
        AccountsChangedTick += 1;
    }

    public bool Persist(VaultDocument proposed)
    {
        ArgumentNullException.ThrowIfNull(proposed);
        if (Key is not { } key || Document is not { } current) return false;
        // Account edits/imports/restores cannot replace routing. Only the atomic
        // saveProxySettings path is allowed to change the encrypted policy.
        var settings = current.ProxySettings;
        if (settings is not null)
        {
            // The one exception: an account without a proxy port of its own is given
            // one. No port already given moves, so no existing route changes. When
            // the range is full the account stays without one and is blocked.
            try
            {
                settings = settings.AssignPorts(proposed.Accounts.Select(account => account.Id));
            }
            catch (ProxyPortsExhausted error)
            {
                // Swift: try? on a mutating call keeps the ports given before the range ran out.
                settings = error.Partial;
            }
            catch (ProxyError)
            {
                // Swift: try?
            }
        }
        proposed = proposed with { ProxySettings = settings, CargoPairing = current.CargoPairing };
        if (proposed == current) return true;
        try
        {
            Store.Save(proposed, key);
        }
        catch (Exception error)
        {
            ErrorMessage = error.Message;
            return false;
        }
        if (proposed.ProxySettings is { } saved && saved != current.ProxySettings) _ = SteamNetwork.AdoptNewAccountPorts(saved);
        ReplaceDocument(proposed);
        return true;
    }
}
