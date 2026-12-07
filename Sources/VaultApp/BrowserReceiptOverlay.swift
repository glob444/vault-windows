import AppKit
import SwiftUI
import VaultCore

/// A native window above the account browser, not a Steam DOM element.
@MainActor final class BrowserReceiptOverlay {
    private(set) var panel: NSPanel?
    private var hostingController: NSViewController?
    private var timer: Timer?
    private var accountID: UUID?
    private var profile: URL?
    private var executable: URL?
    private var preferredSize = NSSize(width: 360, height: 300)
    private var measureContent: (() -> NSSize)?
    private var contentIsCurrent: (() -> Bool)?
    private var recentSignature = ""
    private var recentAt: TimeInterval = 0
    /// Receipts on screen for `accountID`, newest first.
    private(set) var receipts: [BrowserCaptureReceipt] = []
    #if DEBUG
    private var lastDiagnostic = ""
    #endif

    private func diagnose(_ reason: String) {
        #if DEBUG
        guard ProcessInfo.processInfo.environment["VAULT_RECEIPT_DEBUG"] == "1", reason != lastDiagnostic else { return }
        lastDiagnostic = reason
        // Layout/lifecycle only: never log account names, values, or grants.
        FileHandle.standardError.write(Data(("Receipt overlay: " + reason + "\n").utf8))
        #endif
    }

    func show(_ receipt: BrowserCaptureReceipt, account: Account, profile: URL, executable: URL) {
        let signature = [account.id.uuidString, receipt.detail.rawValue, receipt.outcome.rawValue, receipt.value ?? "", receipt.observedValue ?? ""].joined(separator: "\n")
        let now = ProcessInfo.processInfo.systemUptime
        guard signature != recentSignature || now - recentAt > 8 else { return }
        // Keep the cards already shown for this account; another account starts fresh.
        let shown = accountID == account.id && contentIsCurrent == nil ? receipts : []
        let list = BrowserCaptureReceipt.merging(receipt, into: shown)
        presentReceipts(list, account: account, profile: profile, executable: executable)
        recentSignature = signature; recentAt = now
    }

    private func presentReceipts(_ list: [BrowserCaptureReceipt], account: Account, profile: URL, executable: URL) {
        let view = ReceiptStackView(receipts: list, accountName: account.login, displayName: account.displayName,
            close: { [weak self] id in
                guard let self else { return }
                let rest = self.receipts.filter { $0.id != id }
                if rest.isEmpty { self.dismiss() } else { self.presentReceipts(rest, account: account, profile: profile, executable: executable) }
            })
        present(view, accountID: account.id, profile: profile, executable: executable, title: "Vault save receipt")
        receipts = list
    }

    func present<Content: View>(_ view: Content, accountID: UUID, profile: URL, executable: URL,
                               title: String, isCurrent: (() -> Bool)? = nil) {
        dismiss()
        self.accountID = accountID; self.profile = profile; self.executable = executable
        contentIsCurrent = isCurrent
        let panel = ReceiptPanel(contentRect: .zero, styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        panel.title = title
        panel.isReleasedWhenClosed = false
        panel.isFloatingPanel = true; panel.hidesOnDeactivate = false
        panel.level = .floating
        panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .ignoresCycle]
        panel.backgroundColor = .clear; panel.isOpaque = false; panel.hasShadow = true
        let controller = NSHostingController(rootView: view)
        let hosting = controller.view
        let size = controller.sizeThatFits(in: NSSize(width: 360, height: 10_000))
        hostingController = controller
        measureContent = { [weak controller] in controller?.sizeThatFits(in: NSSize(width: 360, height: 10_000)) ?? .zero }
        hosting.setFrameSize(NSSize(width: 360, height: size.height))
        let scroll = NSScrollView(frame: NSRect(x: 0, y: 0, width: 360, height: min(size.height, 480)))
        scroll.drawsBackground = false; scroll.hasVerticalScroller = true; scroll.autohidesScrollers = true
        scroll.documentView = hosting
        // Assigning contentView resizes it to the window's current (zero) size.
        // Keep the measured size before attachment rather than reading it back.
        preferredSize = NSSize(width: 360, height: min(size.height, 480))
        panel.contentView = scroll
        panel.setContentSize(preferredSize)
        diagnose("prepared \(Int(preferredSize.width))x\(Int(preferredSize.height))")
        self.panel = panel
        tick()
        timer = Timer.scheduledTimer(withTimeInterval: 0.5, repeats: true) { [weak self] _ in
            Task { @MainActor in self?.tick() }
        }
        if let timer { RunLoop.main.add(timer, forMode: .common) }
    }

    func dismiss(accountID: UUID? = nil) {
        if let accountID, accountID != self.accountID { return }
        timer?.invalidate(); timer = nil
        panel?.orderOut(nil); panel?.contentView = nil; panel?.close(); panel = nil
        hostingController = nil; contentIsCurrent = nil; measureContent = nil
        self.accountID = nil; profile = nil; executable = nil
        recentSignature = ""; recentAt = 0; receipts = []
    }

    private func tick() {
        guard let panel, let profile, let executable else { return }
        guard contentIsCurrent?() != false else { panel.orderOut(nil); return }
        // This timer only follows the browser; receipts never expire with time.
        // Match the frontmost process to this exact isolated account profile.
        // No Accessibility, page inspection, screenshots, or window titles.
        guard let front = NSWorkspace.shared.frontmostApplication,
              Self.matchesAccount(arguments: AccountBrowser.processArguments(pid: front.processIdentifier) ?? [], profile: profile, executable: executable) else {
            diagnose("hidden: frontmost app is not the bound account browser")
            panel.orderOut(nil)
            return
        }
        guard let frame = Self.browserFrame(pid: front.processIdentifier) else {
            diagnose("hidden: no browser window to pin to, or a file dialog is in front"); panel.orderOut(nil)
            return
        }
        if let size = measureContent?(), size.height > 0 {
            preferredSize = NSSize(width: 360, height: min(size.height, 480))
            (panel.contentView as? NSScrollView)?.documentView?.setFrameSize(NSSize(width: 360, height: size.height))
        }
        let visible = NSScreen.screens.max(by: { $0.frame.intersection(frame).area < $1.frame.intersection(frame).area })?.visibleFrame ?? frame
        let placement = Self.placement(browser: frame, visible: visible, size: preferredSize)
        guard !placement.isEmpty else { panel.orderOut(nil); return }
        panel.setFrame(placement, display: true)
        if !panel.isVisible { panel.orderFrontRegardless() }
        diagnose("visible \(Int(placement.width))x\(Int(placement.height))")
    }

    static func matchesAccount(arguments: [String], profile: URL, executable: URL) -> Bool {
        arguments.first == executable.path && arguments.contains("--user-data-dir=\(profile.path)")
    }

    static func placement(browser: NSRect, visible: NSRect, size: NSSize) -> NSRect {
        let area = browser.intersection(visible)
        guard !area.isNull, area.width > 24, area.height > 24 else { return .zero }
        let width = min(size.width, max(1, area.width - 24))
        let height = min(size.height, max(1, area.height - 24))
        return NSRect(x: area.maxX - width - 12, y: area.minY + 12, width: width, height: height)
    }

    /// The browser window the receipt is pinned to, or nil to hide it.
    /// `windows` are the browser's own windows, front to back. macOS draws an
    /// open or save dialog through its file-panel service, which keeps a window
    /// with exactly the dialog's bounds: a front window with such a twin is a
    /// file dialog, and the receipt would cover its buttons.
    static func hostWindow(windows: [CGRect], filePanels: [CGRect]) -> CGRect? {
        guard let front = windows.first else { return nil }
        let isFileDialog = filePanels.contains {
            abs($0.minX - front.minX) <= 1 && abs($0.minY - front.minY) <= 1 &&
                abs($0.width - front.width) <= 1 && abs($0.height - front.height) <= 1
        }
        return isFileDialog ? nil : front
    }

    private static let filePanelService = "com.apple.appkit.xpc.openAndSavePanelService"
    private static func bounds(_ window: [String: Any], minimum: CGSize) -> CGRect? {
        guard (window[kCGWindowLayer as String] as? NSNumber)?.intValue == 0,
              let bounds = window[kCGWindowBounds as String] as? [String: Any],
              let rect = CGRect(dictionaryRepresentation: bounds as CFDictionary),
              rect.width >= minimum.width, rect.height >= minimum.height else { return nil }
        return rect
    }
    private static func browserFrame(pid: pid_t) -> NSRect? {
        let minimum = CGSize(width: 360, height: 240)
        guard let screens = NSScreen.screens.first,
              let onScreen = CGWindowListCopyWindowInfo([.optionOnScreenOnly, .excludeDesktopElements], kCGNullWindowID) as? [[String: Any]] else { return nil }
        let windows = onScreen.compactMap { window in
            (window[kCGWindowOwnerPID as String] as? NSNumber)?.int32Value == pid ? bounds(window, minimum: minimum) : nil
        }
        guard !windows.isEmpty else { return nil }
        // The service's twin window is not marked on screen, so it needs the full list.
        var services: [pid_t: Bool] = [:]
        let filePanels = (CGWindowListCopyWindowInfo([.optionAll], kCGNullWindowID) as? [[String: Any]] ?? []).compactMap { window -> CGRect? in
            guard let owner = (window[kCGWindowOwnerPID as String] as? NSNumber)?.int32Value, owner != pid,
                  let rect = bounds(window, minimum: minimum) else { return nil }
            if services[owner] == nil {
                services[owner] = NSRunningApplication(processIdentifier: owner)?.bundleIdentifier == filePanelService
            }
            return services[owner] == true ? rect : nil
        }
        guard let rect = hostWindow(windows: windows, filePanels: filePanels) else { return nil }
        // Window Server uses a top-left origin; AppKit uses bottom-left.
        return NSRect(x: rect.minX, y: screens.frame.maxY - rect.maxY, width: rect.width, height: rect.height)
    }
}

private extension NSRect { var area: CGFloat { isNull ? 0 : width * height } }

private final class ReceiptPanel: NSPanel {
    override var canBecomeKey: Bool { false }
    override var canBecomeMain: Bool { false }
}

/// Every receipt still on screen for one account, newest first. Only the top
/// card repeats the account, so two saves read as one group.
struct ReceiptStackView: View {
    let receipts: [BrowserCaptureReceipt]
    let accountName: String
    let displayName: String
    let close: (UUID) -> Void
    var body: some View {
        VStack(spacing: 8) {
            ForEach(Array(receipts.enumerated()), id: \.element.id) { index, receipt in
                ReceiptOverlayView(receipt: receipt, accountName: accountName, displayName: displayName,
                                   showsAccount: index == 0, close: { close(receipt.id) })
            }
        }
        .frame(width: 360).fixedSize(horizontal: false, vertical: true)
    }
}

struct ReceiptOverlayView: View {
    let receipt: BrowserCaptureReceipt
    let accountName: String
    let displayName: String
    var showsAccount = true
    let close: () -> Void
    @State private var copiedValue: String?
    private var warning: Bool { receipt.outcome == .kept || receipt.outcome == .conflict }
    private var accent: Color {
        warning ? .orange : .green
    }
    private var outcome: String {
        switch receipt.outcome {
        case .saved: return "Saved to your account"
        case .alreadySaved: return "Already saved in Vault"
        case .kept: return "Your saved value was kept"
        case .conflict: return "Not saved · review needed"
        }
    }
    var body: some View {
        VStack(alignment: .leading, spacing: 16) {
            HStack(alignment: .top, spacing: 11) {
                Image(systemName: warning ? "exclamationmark.circle.fill" : "checkmark.circle.fill")
                    .font(.system(size: 21, weight: .regular)).foregroundStyle(accent)
                    .frame(width: 32, height: 32)
                VStack(alignment: .leading, spacing: 4) {
                    Text(receipt.detail.label).font(.ui(13, .semibold))
                    Text(outcome).font(.ui(11)).foregroundStyle(.secondary)
                }.padding(.top, 1)
                Spacer(minLength: 0)
                Button(action: close) {
                    Image(systemName: "xmark").font(.system(size: 11, weight: .medium))
                        .foregroundStyle(.secondary).frame(width: 28, height: 28).contentShape(Rectangle())
                }.buttonStyle(.plain).help("Dismiss receipt").accessibilityLabel("Dismiss receipt")
            }
            if showsAccount { HStack(spacing: 10) {
                Text(Account(displayName: displayName, login: accountName).initials)
                    .font(.ui(11, .bold)).foregroundStyle(.white)
                    .frame(width: 30, height: 30)
                    .background(Color(nsColor: .systemGray).opacity(0.7), in: RoundedRectangle(cornerRadius: 7))
                VStack(alignment: .leading, spacing: 3) {
                    Text(displayName).font(.ui(13, .semibold))
                    Text(accountName).font(.ui(11)).foregroundStyle(.secondary)
                }
                Spacer(minLength: 0)
            } }
            if let value = receipt.value { valueBox(warning ? "Saved in Vault" : "Saved value", value: value) }
            if let value = receipt.observedValue { valueBox("Detected on Steam · not saved", value: value) }
            if let label = receipt.fieldLabel, receipt.detail.isRedemption {
                Text(label).font(.ui(11)).foregroundStyle(.secondary)
            } else if warning {
                Text(receipt.message).font(.ui(11)).foregroundStyle(.secondary)
            }
            Text(receipt.recordedAt, style: .time).font(.ui(10)).foregroundStyle(.tertiary)
        }
        .padding(16).frame(width: 360).fixedSize(horizontal: false, vertical: true)
        .foregroundStyle(.primary)
        .background(Color(nsColor: .windowBackgroundColor), in: RoundedRectangle(cornerRadius: 13))
        .overlay(RoundedRectangle(cornerRadius: 13).strokeBorder(Color.primary.opacity(0.08), lineWidth: 1))
    }
    private func valueBox(_ title: String, value: String) -> some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack {
                Text(title).font(.ui(11, .medium)).foregroundStyle(.secondary)
                Spacer()
                Button {
                    NSPasteboard.general.clearContents(); NSPasteboard.general.setString(value, forType: .string); copiedValue = value
                } label: {
                    HStack(spacing: 4) {
                        Image(systemName: copiedValue == value ? "checkmark" : "doc.on.doc")
                        Text(copiedValue == value ? "Copied" : "Copy")
                    }.font(.ui(11, .medium)).foregroundStyle(copiedValue == value ? Color.green : Color.accentColor)
                        .padding(.horizontal, 6).frame(height: 24).contentShape(Rectangle())
                }.buttonStyle(.plain).accessibilityLabel("Copy " + title.lowercased())
            }
            Text(value).font(.custom("Menlo", size: 11)).lineSpacing(4)
                .frame(maxWidth: .infinity, alignment: .leading).fixedSize(horizontal: false, vertical: true)
        }
        .padding(.horizontal, 12).padding(.top, 7).padding(.bottom, 13)
        .background(Color(nsColor: .controlBackgroundColor), in: RoundedRectangle(cornerRadius: 8))
        .overlay(RoundedRectangle(cornerRadius: 8).strokeBorder(Color.primary.opacity(0.06), lineWidth: 1))
    }
}

extension VaultModel {
    func enableBrowserReceiptOverlay() {
        browserReceiptDidCapture = { [weak self] receipt, account in
            guard let self, self.unlocked else { return }
            self.browser.showReceipt(receipt, account: account)
        }
    }
}
