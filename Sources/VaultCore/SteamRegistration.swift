import Foundation

/// Signup values are encrypted with the account, including before Steam accepts
/// them. A draft is never mistaken for an existing, signed-in Steam account.
public struct SteamRegistration: Codable, Equatable, Sendable {
    public var login = ""
    public var password = ""
    public var email = ""
    public var country = ""
    public var parentalEmail = ""
    public var submitted = false
    public var savedAt: Date?
    public var finishedAt: Date?
    public var verified = false
    public init() {}
    public var pending: Bool { finishedAt == nil }
}

public struct SteamRegistrationInput: Decodable, Sendable {
    public var login: String?
    public var password: String?
    public var email: String?
    public var country: String?
    public var parentalEmail: String?
    public var submitted: Bool?

    public init(login: String? = nil, password: String? = nil, email: String? = nil,
                country: String? = nil, parentalEmail: String? = nil, submitted: Bool? = nil) {
        self.login = login; self.password = password; self.email = email
        self.country = country; self.parentalEmail = parentalEmail; self.submitted = submitted
    }

    public func applying(to previous: SteamRegistration) throws -> SteamRegistration {
        guard previous.pending else { throw AssistError.denied }
        var draft = previous
        // Explicit allowlist and bounds; no arbitrary page fields, tokens or HTML.
        for (value, limit) in [(login, 64), (password, 256), (email, 255), (country, 2), (parentalEmail, 255)] {
            if let value, value.utf8.count > limit || value.contains("\0") { throw AssistError.denied }
        }
        if let country, !country.isEmpty, country.range(of: "^[A-Z]{2}$", options: .regularExpression) == nil { throw AssistError.denied }
        if let login { draft.login = login }
        if let password { draft.password = password }
        if let email { draft.email = email }
        if let country { draft.country = country }
        if let parentalEmail { draft.parentalEmail = parentalEmail }
        if draft.login != previous.login || draft.password != previous.password { draft.submitted = false }
        if let submitted { draft.submitted = submitted }
        if draft.submitted {
            guard BrowserPagePolicy.validAccountName(draft.login), draft.login.count >= 3,
                  !draft.password.isEmpty, !draft.email.isEmpty else { throw AssistError.denied }
        }
        return draft
    }
}

extension Account {
    /// Login and password that finishing signup or Steam Guard setup will use.
    /// Captured draft values win; a blank draft value falls back to what was typed
    /// into the account itself (for example after capture disconnected).
    public var signupCredentials: (login: String, password: String) {
        guard let draft = steamRegistration, draft.pending else { return (login, password) }
        return (draft.login.isEmpty ? login : draft.login, draft.password.isEmpty ? password : draft.password)
    }
}

public enum SteamRegistrationPolicy {
    public static let url = URL(string: "https://store.steampowered.com/join/")!
    public static func isSignupPage(_ value: String) -> Bool {
        guard BrowserPagePolicy.isSteamPage(value), let url = URLComponents(string: value),
              url.host == "store.steampowered.com", url.fragment == nil else { return false }
        return ["/join", "/join/", "/join/completesignup", "/join/completesignup/"].contains(url.path)
    }
}
