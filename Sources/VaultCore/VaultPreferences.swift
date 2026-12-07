import Foundation

public struct VaultPreferences: Codable, Equatable, Sendable {
    public enum Appearance: String, Codable, CaseIterable, Sendable { case system, light, dark }
    /// Account list order. Date orders use `Account.createdAt`; equal dates fall back to name.
    public enum AccountSort: String, Codable, CaseIterable, Sendable {
        /// `custom` keeps the vault's own account order, which dragging in the sidebar sets.
        case name, newest, oldest, custom
        public var label: String {
            switch self {
            case .name: "Name"
            case .newest: "Newest added"
            case .oldest: "Oldest added"
            case .custom: "Custom order"
            }
        }
        public func sorted(_ accounts: [Account]) -> [Account] {
            guard self != .custom else { return accounts }
            return accounts.sorted { a, b in
                if self != .name, a.createdAt != b.createdAt {
                    return self == .newest ? a.createdAt > b.createdAt : a.createdAt < b.createdAt
                }
                return a.displayName.localizedStandardCompare(b.displayName) == .orderedAscending
            }
        }
    }
    public var accountSort: AccountSort = .name
    public var autoLockSeconds = 0
    public var lockOnSleep = false
    public var clearClipboardSeconds = 0
    public var clearClipboardOnLock = false
    public var appearance: Appearance = .system
    public var keepInDock = false
    public var hideListCodes = false
    public var copyCodeOnClick = true
    /// Zero keeps deleted accounts and their history indefinitely.
    public var deletedRetentionDays = 0
    /// Sidebar sections the user folded away: group UUID strings, plus "ungrouped".
    public var collapsedSections: Set<String> = []
    public static let deletedRetentionOptions = [0, 90, 365]
    public static let autoLockOptions = [0, 60, 300, 900, 1800, 3600]
    public static let clipboardOptions = [0, 15, 30, 60, 120]
    public init() {}
    private enum CodingKeys: CodingKey {
        case autoLockSeconds, lockOnSleep, clearClipboardSeconds, clearClipboardOnLock, appearance, keepInDock, hideListCodes, copyCodeOnClick, deletedRetentionDays, accountSort, collapsedSections
    }
    public init(from decoder: Decoder) throws {
        self.init()
        let values = try decoder.container(keyedBy: CodingKeys.self)
        let idle = try values.decodeIfPresent(Int.self, forKey: .autoLockSeconds) ?? 0
        autoLockSeconds = Self.autoLockOptions.contains(idle) ? idle : 0
        let clipboard = try values.decodeIfPresent(Int.self, forKey: .clearClipboardSeconds) ?? 0
        clearClipboardSeconds = Self.clipboardOptions.contains(clipboard) ? clipboard : 0
        lockOnSleep = try values.decodeIfPresent(Bool.self, forKey: .lockOnSleep) ?? false
        clearClipboardOnLock = try values.decodeIfPresent(Bool.self, forKey: .clearClipboardOnLock) ?? false
        appearance = (try? values.decode(Appearance.self, forKey: .appearance)) ?? .system
        keepInDock = try values.decodeIfPresent(Bool.self, forKey: .keepInDock) ?? false
        hideListCodes = try values.decodeIfPresent(Bool.self, forKey: .hideListCodes) ?? false
        copyCodeOnClick = try values.decodeIfPresent(Bool.self, forKey: .copyCodeOnClick) ?? true
        let retention = try values.decodeIfPresent(Int.self, forKey: .deletedRetentionDays) ?? 0
        deletedRetentionDays = Self.deletedRetentionOptions.contains(retention) ? retention : 0
        accountSort = (try? values.decode(AccountSort.self, forKey: .accountSort)) ?? .name
        collapsedSections = (try? values.decode(Set<String>.self, forKey: .collapsedSections)) ?? []
    }
    public static func load(from defaults: UserDefaults = .standard) -> Self {
        guard let data = defaults.data(forKey: "VaultPreferences"), let preferences = try? JSONDecoder().decode(Self.self, from: data) else { return Self() }
        return preferences
    }
    public func save(to defaults: UserDefaults = .standard) {
        guard let data = try? JSONEncoder().encode(self) else { return }
        defaults.set(data, forKey: "VaultPreferences")
    }
}

/// Decisions use monotonic elapsed time; clock changes cannot postpone a lock.
public enum VaultSecurityPolicy {
    public static func shouldLock(unlocked: Bool, idleSeconds: Double, timeout: Int) -> Bool {
        unlocked && timeout > 0 && idleSeconds >= Double(timeout)
    }
    public static func shouldClearClipboard(ownedChangeCount: Int?, currentChangeCount: Int, elapsedSeconds: Double, timeout: Int, locking: Bool, clearOnLock: Bool) -> Bool {
        guard let ownedChangeCount, ownedChangeCount == currentChangeCount else { return false }
        return (locking && clearOnLock) || (timeout > 0 && elapsedSeconds >= Double(timeout))
    }
}
