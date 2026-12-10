import Foundation

/// Reads a Steam account out of whatever gets pasted: a SteamID64, a profile or
/// trade link, STEAM_0:Y:Z, [U:1:W], or a bare account number. All of them come
/// down to one SteamID64, so a customer saved in one form is found by any other.
/// Custom /id/ links cannot be turned into a number without asking Steam, so they
/// stay a key of their own.
public enum SteamIdentity {
    /// SteamID64 of account number 0 for an individual account.
    public static let individualBase: UInt64 = 76561197960265728

    /// The first Steam account the text names. `bareAccountNumber` lets plain digits
    /// count as an account number: only for a field or query that is meant to be a Steam ID.
    public static func id64(in text: String, bareAccountNumber: Bool = false) -> UInt64? {
        id64s(in: text, bareAccountNumber: bareAccountNumber).first
    }

    /// Keys to compare accounts by: "64:<SteamID64>" or "id:<custom url, lowercased>".
    public static func keys(in text: String, bareAccountNumber: Bool = false) -> Set<String> {
        var keys = Set(id64s(in: text, bareAccountNumber: bareAccountNumber).map { "64:\($0)" })
        for name in vanities(in: text) { keys.insert("id:" + name.lowercased()) }
        return keys
    }

    /// The custom name in a steamcommunity.com/id/<name> link, as typed.
    public static func vanity(in text: String) -> String? { vanities(in: text).first }

    /// The profile page for what was typed, or nil when it names no Steam account.
    public static func profileURL(_ text: String) -> URL? {
        if let id = id64(in: text, bareAccountNumber: true) {
            return URL(string: "https://steamcommunity.com/profiles/\(id)")
        }
        if let name = vanity(in: text) { return URL(string: "https://steamcommunity.com/id/\(name)") }
        let s = text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard let url = URL(string: s), let scheme = url.scheme?.lowercased(), scheme == "https" || scheme == "http",
              url.host?.isEmpty == false else { return nil }
        return url
    }

    /// The same account written the other common ways.
    public static func formats(_ id64: UInt64) -> (steam2: String, steam3: String, accountNumber: UInt64)? {
        guard isIndividual(id64) else { return nil }
        let account = id64 - individualBase
        return ("STEAM_0:\(account % 2):\(account / 2)", "[U:1:\(account)]", account)
    }

    // MARK: Parsing

    private static func id64s(in text: String, bareAccountNumber: Bool) -> [UInt64] {
        let s = text.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        guard !s.isEmpty else { return [] }
        var found: [UInt64] = []
        func add(_ id: UInt64?) { if let id, !found.contains(id) { found.append(id) } }

        for groups in matches(id64Pattern, in: s) { add(UInt64(groups[0]).flatMap { isIndividual($0) ? $0 : nil }) }
        for groups in matches(partnerPattern, in: s) { add(fromAccount(groups[0])) }
        for groups in matches(steam2Pattern, in: s) {
            guard let y = UInt64(groups[0]), let z = UInt64(groups[1]), z <= UInt64(UInt32.max) / 2 else { continue }
            add(fromAccount(String(z * 2 + y)))
        }
        for groups in matches(steam3Pattern, in: s) { add(fromAccount(groups[0])) }
        if bareAccountNumber, found.isEmpty, (1...10).contains(s.count), s.allSatisfy({ ("0"..."9").contains($0) }) {
            add(fromAccount(s))
        }
        return found
    }

    private static func vanities(in text: String) -> [String] {
        matches(vanityPattern, in: text.trimmingCharacters(in: .whitespacesAndNewlines)).map { $0[0] }
    }

    private static func isIndividual(_ id: UInt64) -> Bool {
        id > individualBase && id - individualBase <= UInt64(UInt32.max)
    }

    private static func fromAccount(_ digits: String) -> UInt64? {
        guard let account = UInt64(digits), account > 0, account <= UInt64(UInt32.max) else { return nil }
        return individualBase + account
    }

    /// The capture groups of every match.
    private static func matches(_ regex: NSRegularExpression, in s: String) -> [[String]] {
        let range = NSRange(s.startIndex..., in: s)
        return regex.matches(in: s, range: range).map { match in
            (1..<match.numberOfRanges).compactMap { Range(match.range(at: $0), in: s).map { String(s[$0]) } }
        }
    }

    private static func regex(_ pattern: String) -> NSRegularExpression {
        // The patterns are fixed, so a failure here is a typo caught by the tests.
        try! NSRegularExpression(pattern: pattern, options: [.caseInsensitive])
    }

    // Letters around a number rule out hex strings such as wallet addresses.
    private static let id64Pattern = regex(#"(?<![0-9a-z])(7656119[0-9]{10})(?![0-9a-z])"#)
    private static let partnerPattern = regex(#"[?&]partner=([0-9]{1,10})(?![0-9])"#)
    private static let steam2Pattern = regex(#"(?<![0-9a-z])steam_[0-5]:([01]):([0-9]{1,10})(?![0-9])"#)
    private static let steam3Pattern = regex(#"(?<![0-9a-z])u:1:([0-9]{1,10})(?![0-9])"#)
    private static let vanityPattern = regex(#"steamcommunity\.com/id/([A-Za-z0-9_-]+)"#)
}
