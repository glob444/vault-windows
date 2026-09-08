import SwiftUI
import AppKit

/// Native link-style button so mouse button 3 works alongside ordinary clicks,
/// Command-clicks, keyboard activation, and the contextual new-tab command.
struct BrowserLinkButton: NSViewRepresentable {
    @Environment(\.isEnabled) private var isEnabled
    let title: String
    let url: URL
    let open: () -> Void
    let copy: () -> Void

    func makeNSView(context: Context) -> AccountBrowserLinkButton {
        let button = AccountBrowserLinkButton(title: title, target: nil, action: nil)
        button.target = button
        button.action = #selector(AccountBrowserLinkButton.openInNewTab(_:))
        button.bezelStyle = .rounded
        button.controlSize = .small
        button.font = .systemFont(ofSize: 12)
        button.image = NSImage(systemSymbolName: "arrow.up.right", accessibilityDescription: nil)
        button.imagePosition = .imageLeading
        button.setContentHuggingPriority(.required, for: .horizontal)
        updateNSView(button, context: context)
        return button
    }

    func updateNSView(_ button: AccountBrowserLinkButton, context: Context) {
        button.title = title
        button.isEnabled = isEnabled
        button.openLink = open
        button.copyLink = copy
        button.toolTip = "Open in new tab · \(url.absoluteString)\nMiddle-click, Command-click, or right-click for options."
        button.setAccessibilityHelp("Open \(title) in a new tab in this account’s Chrome window.")
    }

    func sizeThatFits(_ proposal: ProposedViewSize, nsView: AccountBrowserLinkButton, context: Context) -> CGSize? {
        nsView.intrinsicContentSize
    }
}

final class AccountBrowserLinkButton: NSButton {
    var openLink: (() -> Void)?
    var copyLink: (() -> Void)?
    private var middlePressed = false

    @objc func openInNewTab(_ sender: Any?) { if isEnabled { openLink?() } }
    @objc private func copyURL(_ sender: Any?) { if isEnabled { copyLink?() } }

    override func otherMouseDown(with event: NSEvent) {
        guard event.buttonNumber == 2 else { super.otherMouseDown(with: event); return }
        middlePressed = isEnabled && bounds.contains(convert(event.locationInWindow, from: nil))
    }

    override func otherMouseUp(with event: NSEvent) {
        guard event.buttonNumber == 2 else { super.otherMouseUp(with: event); return }
        defer { middlePressed = false }
        if middlePressed && isEnabled && bounds.contains(convert(event.locationInWindow, from: nil)) { performClick(nil) }
    }

    override func menu(for event: NSEvent) -> NSMenu? {
        guard isEnabled else { return nil }
        let menu = NSMenu()
        let open = NSMenuItem(title: "Open in new tab", action: #selector(openInNewTab(_:)), keyEquivalent: "")
        open.target = self; menu.addItem(open)
        let copy = NSMenuItem(title: "Copy link", action: #selector(copyURL(_:)), keyEquivalent: "")
        copy.target = self; menu.addItem(copy)
        return menu
    }
}
