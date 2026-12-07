import AppKit
import VaultCore
import LocalAuthentication

@MainActor
final class VaultSecurity {
    static func authenticate(reason: String) async throws -> Bool {
        let context = LAContext()
        context.localizedCancelTitle = "Cancel"
        context.touchIDAuthenticationAllowableReuseDuration = 0
        return try await context.evaluatePolicy(.deviceOwnerAuthentication, localizedReason: reason)
    }

    private weak var model: VaultModel?
    private let clock = ContinuousClock()
    private var lastActivity = ContinuousClock.now
    private var copiedAt: ContinuousClock.Instant?
    private var ownedClipboardChange: Int?
    private var monitor: Any?
    private var notifications: [NSObjectProtocol] = []

    init(model: VaultModel) {
        self.model = model
        monitor = NSEvent.addLocalMonitorForEvents(matching: [.keyDown, .leftMouseDown, .rightMouseDown, .otherMouseDown, .scrollWheel, .mouseMoved, .leftMouseDragged]) { [weak self] event in
            MainActor.assumeIsolated { self?.activity() }
            return event
        }
        for name in [NSWorkspace.willSleepNotification, NSWorkspace.screensDidSleepNotification, NSWorkspace.sessionDidResignActiveNotification] {
            notifications.append(NSWorkspace.shared.notificationCenter.addObserver(forName: name, object: nil, queue: .main) { [weak self] _ in
                MainActor.assumeIsolated {
                    guard let model = self?.model, model.preferences.lockOnSleep else { return }
                    model.lock()
                }
            })
        }
    }

    func activity() { lastActivity = clock.now }
    func unlocked() { activity() }
    func copied(changeCount: Int) { ownedClipboardChange = changeCount; copiedAt = clock.now }
    func preferencesChanged() {
        // A newly enabled/changed idle period begins now, rather than locking
        // halfway through choosing the setting.
        activity()
        clearClipboardIfNeeded()
    }
    func locked() { clearClipboardIfNeeded(locking: true) }
    func tick() {
        guard let model else { return }
        clearClipboardIfNeeded()
        // Idle lock would stop a running expander batch midway, leaving its
        // result uncertain. Manual lock and lock-on-sleep still apply.
        if model.backpacks.values.contains(where: \.usingItem) { activity() }
        if VaultSecurityPolicy.shouldLock(unlocked: model.unlocked, idleSeconds: elapsed(since: lastActivity), timeout: model.preferences.autoLockSeconds) {
            model.lock()
        }
    }
    private func elapsed(since instant: ContinuousClock.Instant) -> Double {
        let duration = instant.duration(to: clock.now).components
        return Double(duration.seconds) + Double(duration.attoseconds) / 1e18
    }
    private func clearClipboardIfNeeded(locking: Bool = false) {
        guard let model, let copiedAt, let ownedClipboardChange else { return }
        let pasteboard = NSPasteboard.general
        guard pasteboard.changeCount == ownedClipboardChange else {
            self.ownedClipboardChange = nil; self.copiedAt = nil; return
        }
        if VaultSecurityPolicy.shouldClearClipboard(ownedChangeCount: ownedClipboardChange, currentChangeCount: pasteboard.changeCount,
                                                   elapsedSeconds: elapsed(since: copiedAt), timeout: model.preferences.clearClipboardSeconds,
                                                   locking: locking, clearOnLock: model.preferences.clearClipboardOnLock) {
            pasteboard.clearContents()
            self.ownedClipboardChange = nil; self.copiedAt = nil
        }
    }
}
