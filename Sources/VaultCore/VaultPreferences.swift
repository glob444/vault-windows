import Foundation

public struct VaultPreferences: Codable, Equatable, Sendable {
    public enum Appearance: String, Codable, CaseIterable, Sendable { case system, light, dark }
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
    public static let deletedRetentionOptions = [0, 90, 365]
    public static let autoLockOptions = [0, 60, 300, 900, 1800, 3600]
    public static let clipboardOptions = [0, 15, 30, 60, 120]
    public init() {}
    private enum CodingKeys: CodingKey {
        case autoLockSeconds, lockOnSleep, clearClipboardSeconds, clearClipboardOnLock, appearance, keepInDock, hideListCodes, copyCodeOnClick, deletedRetentionDays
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
