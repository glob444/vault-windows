import Foundation

/// Steam holds trades for a while after a new mobile authenticator. The hold
/// counts from the later of Vault's own activation stamp and the maFile's
/// `server_time` (its AddAuthenticator time), so a stale stamp cannot outlive a
/// replaced maFile. An unknown link time shows no hold.
public enum TradeHold {
    public static let days = 15
    public static let duration = TimeInterval(days * 86_400)

    public static func start(for account: Account, now: Date = Date()) -> Date? {
        guard account.hasGuard else { return nil }
        let linked = account.guardSecrets?.maFileJSON.flatMap { serverTime(maFileJSON: $0, now: now) }
        switch (account.guardAddedAt, linked) {
        case let (stamped?, linked?): return max(stamped, linked)
        case let (stamped, linked): return stamped ?? linked
        }
    }

    /// Hold starts by account, for accounts whose link time is known.
    public static func starts(in accounts: [Account], now: Date = Date()) -> [UUID: Date] {
        var result: [UUID: Date] = [:]
        for account in accounts { if let date = start(for: account, now: now) { result[account.id] = date } }
        return result
    }

    /// SDA writes `server_time` as a number or a string. Out-of-range or
    /// future values are ignored rather than shown as a hold that never ends.
    public static func serverTime(maFileJSON: String, now: Date = Date()) -> Date? {
        guard let object = try? JSONSerialization.jsonObject(with: Data(maFileJSON.utf8)) as? [String: Any] else { return nil }
        let seconds: Int64?
        switch object["server_time"] {
        case let number as NSNumber where CFGetTypeID(number) != CFBooleanGetTypeID(): seconds = number.int64Value
        case let text as String: seconds = Int64(text.trimmingCharacters(in: .whitespaces))
        default: seconds = nil
        }
        guard let seconds, (946_684_800...4_102_444_800).contains(seconds) else { return nil }
        let date = Date(timeIntervalSince1970: TimeInterval(seconds))
        return date <= now.addingTimeInterval(86_400) ? date : nil
    }

    /// Seconds left, or nil once the hold is over.
    public static func remaining(from start: Date, now: Date) -> TimeInterval? {
        let left = start.addingTimeInterval(duration).timeIntervalSince(now)
        return left > 0 ? left : nil
    }

    /// "15d", "5h", "12m": rounded up so an active hold never reads zero.
    public static func shortLabel(_ remaining: TimeInterval) -> String {
        if remaining >= 86_400 { return "\(Int((remaining / 86_400).rounded(.up)))d" }
        if remaining >= 3_600 { return "\(Int((remaining / 3_600).rounded(.up)))h" }
        return "\(max(1, Int((remaining / 60).rounded(.up))))m"
    }
}
