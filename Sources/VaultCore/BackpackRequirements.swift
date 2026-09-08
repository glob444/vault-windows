import Foundation

/// Local readiness only: saved credentials have not yet been verified by Steam.
public struct BackpackRequirements: Equatable, Sendable {
    public private(set) var available: [String] = []
    public private(set) var missing: [String] = []
    public private(set) var invalid: [String] = []
    public var ready: Bool { missing.isEmpty && invalid.isEmpty }
    public var issueSummary: String {
        [missing.isEmpty ? nil : "Missing: \(missing.joined(separator: ", ")).",
         invalid.isEmpty ? nil : "Invalid: \(invalid.joined(separator: ", "))."]
            .compactMap { $0 }.joined(separator: " ")
    }
    public var availableSummary: String {
        available.isEmpty ? "No required account details saved." : "Available: \(available.joined(separator: ", "))."
    }

    public init(account: Account, helperAvailable: Bool = true) {
        check("Login", missing: account.login.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty,
              valid: BrowserPagePolicy.validAccountName(account.login))
        check("Password", missing: account.password.isEmpty, valid: true)
        let steamID = account.steamID ?? ""
        check("SteamID64", missing: steamID.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty,
              valid: BrowserPagePolicy.validSteamID(steamID))
        let secret = account.guardSecrets?.sharedSecret ?? ""
        check("Steam Guard", missing: secret.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty,
              valid: account.guardSecrets?.sharedSecretData?.isEmpty == false)
        if !helperAvailable { missing.append("TF2 connection helper") }
    }

    private mutating func check(_ name: String, missing isMissing: Bool, valid: Bool) {
        if isMissing { missing.append(name) }
        else if !valid { invalid.append(name) }
        else { available.append(name) }
    }
}
