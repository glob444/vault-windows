import Foundation
import VaultCore

extension VaultModel {
    @discardableResult
    func createSteamRegistrationDraft() -> UUID? {
        guard unlocked else { return nil }
        var account = Account(displayName: "New Steam account", login: "", groupID: filterGroupID)
        account.steamRegistration = SteamRegistration()
        guard add(account) else { return nil }
        searchText = ""; archivedFilter = false; deletedFilter = false; favoritesFilter = false; ungroupedFilter = false; customersFilter = false; showDetails = true
        return account.id
    }

    func captureSteamRegistration(accountID: UUID, input: SteamRegistrationInput) throws {
        guard unlocked, var doc = document, let index = doc.accounts.firstIndex(where: { $0.id == accountID }),
              !doc.accounts[index].archived, let previous = doc.accounts[index].steamRegistration,
              previous.pending else { throw AssistError.denied }
        var draft = try input.applying(to: previous)
        guard draft != previous else { return }
        draft.savedAt = Date()
        doc.accounts[index].steamRegistration = draft
        doc.accounts[index].updatedAt = Date()
        // Draft typing is saved immediately but does not create a password history
        // entry for every partial keystroke. The final promotion records history.
        guard persist(doc) else { throw SteamWebError.steam("Could not save signup details. Keep the signup tab open and check Vault’s storage.") }
        statusMessage = "Steam signup details saved in Vault"
    }

    func finishSteamRegistration(accountID: UUID, observedName: String? = nil, steamID: String? = nil) throws {
        guard unlocked, flushHistory(for: accountID), var doc = document,
              let index = doc.accounts.firstIndex(where: { $0.id == accountID }), !doc.accounts[index].archived,
              var draft = doc.accounts[index].steamRegistration, draft.pending else { throw AssistError.denied }
        let previous = doc.accounts[index]
        let (login, password) = previous.signupCredentials
        guard BrowserPagePolicy.validAccountName(login), !password.isEmpty else { throw AssistError.denied }
        let verified = steamID != nil
        if let steamID {
            guard draft.submitted, BrowserPagePolicy.validSteamID(steamID),
                  observedName?.caseInsensitiveCompare(login) == .orderedSame,
                  !doc.accounts.contains(where: { $0.id != accountID && $0.steamID == steamID }) else { throw AssistError.denied }
        }
        guard loginConflict(login, excluding: accountID) == nil else {
            throw SteamWebError.steam("This login already exists in Vault. The signup draft was kept; existing accounts were not changed.")
        }
        // Account information may fill a blank the capture missed, but never
        // silently replaces a different captured login or password.
        guard previous.login.isEmpty || previous.login.caseInsensitiveCompare(login) == .orderedSame,
              previous.password.isEmpty || previous.password == password,
              previous.steamID == nil, previous.guardSecrets == nil else {
            throw SteamWebError.steam("This draft’s account information was edited. The captured details were kept for review.")
        }
        var account = previous
        account.login = login; account.password = password; account.steamID = steamID
        if account.displayName == "New Steam account" { account.displayName = login }
        for (label, value) in [("Email", draft.email), ("Country of residence", draft.country), ("Parental email", draft.parentalEmail)] where !value.isEmpty {
            // Never overwrite a field the user has added while signup is open.
            if !account.fields.contains(where: { $0.label == label && $0.value == value }) {
                account.fields.append(Field(label: label, value: value))
            }
        }
        draft.password = "" // The usual password field becomes the single current copy.
        draft.finishedAt = Date(); draft.verified = verified
        account.steamRegistration = draft; account.updatedAt = Date()
        doc.accounts[index] = account
        guard persist(doc, recording: [changeEntry(before: previous, after: account)]) else {
            throw SteamWebError.steam("Could not finish saving this account. The signup draft is still available in Vault.")
        }
        moveFolderAfterLoginChange(from: previous, to: account)
        statusMessage = verified ? "Created Steam account captured: \(account.displayName)" : "Captured account details saved. Steam signup has not been verified."
    }
}
