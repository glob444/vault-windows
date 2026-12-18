using Vault.Core;

namespace Vault.App;

// Port of Sources/VaultApp/SteamRegistrationCapture.swift.
public sealed partial class VaultModel
{
    public Guid? CreateSteamRegistrationDraft()
    {
        if (!Unlocked) return null;
        var account = new Account { DisplayName = "New Steam account", Login = "", GroupID = FilterGroupID, SteamRegistration = new SteamRegistration() };
        if (!Add(account)) return null;
        SearchText = "";
        ArchivedFilter = false;
        DeletedFilter = false;
        FavoritesFilter = false;
        UngroupedFilter = false;
        CustomersFilter = false;
        ShowDetails = true;
        return account.Id;
    }

    /// <summary>Throws <see cref="AssistError"/> or <see cref="SteamWebError"/>.</summary>
    public void CaptureSteamRegistration(Guid accountID, SteamRegistrationInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!Unlocked || Document is not { } doc) throw AssistError.Denied;
        var index = doc.Accounts.FirstIndex(candidate => candidate.Id == accountID);
        if (index < 0 || doc.Accounts[index].Archived || doc.Accounts[index].SteamRegistration is not { Pending: true } previous) throw AssistError.Denied;
        var draft = input.Applying(previous);
        if (draft == previous) return;
        draft = draft with { SavedAt = DateTimeOffset.UtcNow };
        doc = doc with { Accounts = doc.Accounts.SetItem(index, doc.Accounts[index] with { SteamRegistration = draft, UpdatedAt = DateTimeOffset.UtcNow }) };
        // Draft typing is saved immediately but does not create a password history
        // entry for every partial keystroke. The final promotion records history.
        if (!Persist(doc)) throw SteamWebError.Steam("Could not save signup details. Keep the signup tab open and check Vault’s storage.");
        StatusMessage = "Steam signup details saved in Vault";
    }

    /// <summary>Throws <see cref="AssistError"/> or <see cref="SteamWebError"/>.</summary>
    public void FinishSteamRegistration(Guid accountID, string? observedName = null, string? steamID = null)
    {
        if (!Unlocked || !FlushHistory(accountID) || Document is not { } doc) throw AssistError.Denied;
        var index = doc.Accounts.FirstIndex(candidate => candidate.Id == accountID);
        if (index < 0 || doc.Accounts[index].Archived || doc.Accounts[index].SteamRegistration is not { Pending: true } draft) throw AssistError.Denied;
        var previous = doc.Accounts[index];
        var (login, password) = previous.SignupCredentials;
        if (!BrowserPagePolicy.ValidAccountName(login) || password.Length == 0) throw AssistError.Denied;
        var verified = steamID is not null;
        if (steamID is not null)
        {
            if (!draft.Submitted || !BrowserPagePolicy.ValidSteamID(steamID)
                || observedName is null || !AccountImporter.SameIgnoringCase(observedName, login)
                || doc.Accounts.Any(other => other.Id != accountID && other.SteamID == steamID))
            {
                throw AssistError.Denied;
            }
        }
        if (LoginConflict(login, excluding: accountID) is not null)
        {
            throw SteamWebError.Steam("This login already exists in Vault. The signup draft was kept; existing accounts were not changed.");
        }
        // Account information may fill a blank the capture missed, but never
        // silently replaces a different captured login or password.
        if (!(previous.Login.Length == 0 || AccountImporter.SameIgnoringCase(previous.Login, login))
            || !(previous.Password.Length == 0 || previous.Password == password)
            || previous.SteamID is not null || previous.GuardSecrets is not null)
        {
            throw SteamWebError.Steam("This draft’s account information was edited. The captured details were kept for review.");
        }
        var account = previous with { Login = login, Password = password, SteamID = steamID };
        if (account.DisplayName == "New Steam account") account = account with { DisplayName = login };
        foreach (var (label, value) in new[] { ("Email", draft.Email), ("Country of residence", draft.Country), ("Parental email", draft.ParentalEmail) })
        {
            if (value.Length == 0) continue;
            // Never overwrite a field the user has added while signup is open.
            if (!account.Fields.Any(field => field.Label == label && field.Value == value))
            {
                account = account with { Fields = account.Fields.Add(new Field { Label = label, Value = value }) };
            }
        }
        // The usual password field becomes the single current copy.
        draft = draft with { Password = "", FinishedAt = DateTimeOffset.UtcNow, Verified = verified };
        account = account with { SteamRegistration = draft, UpdatedAt = DateTimeOffset.UtcNow };
        doc = doc with { Accounts = doc.Accounts.SetItem(index, account) };
        if (!Persist(doc, [ChangeEntry(previous, account)]))
        {
            throw SteamWebError.Steam("Could not finish saving this account. The signup draft is still available in Vault.");
        }
        MoveFolderAfterLoginChange(previous, account);
        StatusMessage = verified
            ? $"Created Steam account captured: {account.DisplayName}"
            : "Captured account details saved. Steam signup has not been verified.";
    }
}
