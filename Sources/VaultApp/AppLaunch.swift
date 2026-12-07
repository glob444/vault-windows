import AppKit
import Foundation

/// Opens the main window when Vault is launched or reopened (Finder, Dock,
/// Spotlight, `open Vault.app`) instead of leaving only the menu bar icon.
@MainActor
final class VaultAppDelegate: NSObject, NSApplicationDelegate {
    func applicationDidFinishLaunching(_ notification: Notification) {
        // SwiftUI normally opens the main window itself at launch. This only
        // covers a launch where it did not, so an open window is never re-sent
        // the request (which would make it twitch).
        Task { @MainActor in
            try? await Task.sleep(for: .milliseconds(800))
            MainWindowRequest.show()
        }
    }

    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool {
        MainWindowRequest.show()
        return false
    }
}

/// Routes `<scheme>://main` to one specific copy of the app; the main window
/// scene handles it with `handlesExternalEvents(matching: ["main"])`.
enum MainWindowRequest {
    /// The main window once its view has appeared (set by `VaultModel.attach`).
    @MainActor static weak var window: NSWindow?

    /// `vault://main` for Vault, `vault-test://main` for the test app.
    static var url: URL? {
        let types = Bundle.main.object(forInfoDictionaryKey: "CFBundleURLTypes") as? [[String: Any]]
        guard let scheme = (types?.first?["CFBundleURLSchemes"] as? [String])?.first else { return nil }
        return URL(string: scheme + "://main")
    }

    /// Brings the main window forward. A window that is already open is raised
    /// directly: sending `vault://main` to it makes SwiftUI play the close
    /// animation and snap the window back.
    @MainActor static func show() {
        if NSApp.isHidden { NSApp.unhide(nil) }
        if let window, window.isVisible || window.isMiniaturized {
            if window.isMiniaturized { window.deminiaturize(nil) }
            window.makeKeyAndOrderFront(nil)
            NSApp.activate(ignoringOtherApps: true)
        } else {
            send(to: Bundle.main.bundleURL)
        }
    }

    /// Targets the app by location, never by URL scheme, so a second copy of
    /// Vault elsewhere on disk is never launched to handle the request.
    static func send(to appURL: URL, completion: (@Sendable () -> Void)? = nil) {
        guard let url, appURL.pathExtension == "app" else { completion?(); return }
        let configuration = NSWorkspace.OpenConfiguration()
        configuration.activates = true
        configuration.addsToRecentItems = false
        NSWorkspace.shared.open([url], withApplicationAt: appURL, configuration: configuration) { _, _ in completion?() }
    }

    /// Reopens a running copy the way Finder or the Dock does, so that copy
    /// decides itself whether its main window needs opening or only raising.
    static func reopen(_ appURL: URL, completion: @escaping @Sendable () -> Void) {
        guard appURL.pathExtension == "app" else { completion(); return }
        let configuration = NSWorkspace.OpenConfiguration()
        configuration.activates = true
        configuration.addsToRecentItems = false
        NSWorkspace.shared.openApplication(at: appURL, configuration: configuration) { _, _ in completion() }
    }
}

/// Only one copy of Vault may run at a time, so two processes never hold the
/// same vault open. A later copy shows the running one's main window and quits.
enum SingleInstance {
    /// Runs before the vault model exists, so a second copy touches no vault state.
    static func handOffIfAlreadyRunning() {
        guard let bundleID = Bundle.main.bundleIdentifier else { return }
        let current = NSRunningApplication.current
        let others = NSRunningApplication.runningApplications(withBundleIdentifier: bundleID)
            .filter { $0.processIdentifier != current.processIdentifier && !$0.isTerminated }
        // The oldest copy stays, so two copies started together never both quit.
        guard let running = others.min(by: launchedEarlier), launchedEarlier(running, current) else { return }
        if let appURL = running.bundleURL {
            let sent = DispatchSemaphore(value: 0)
            MainWindowRequest.reopen(appURL) { sent.signal() }
            _ = sent.wait(timeout: .now() + 5)
        }
        exit(0)
    }

    private static func launchedEarlier(_ a: NSRunningApplication, _ b: NSRunningApplication) -> Bool {
        let first = a.launchDate ?? .distantPast, second = b.launchDate ?? .distantPast
        return first == second ? a.processIdentifier < b.processIdentifier : first < second
    }
}
