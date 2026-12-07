import XCTest
import AppKit
import SwiftUI
import VaultCore
@testable import VaultApp

final class BrowserReceiptOverlayTests: XCTestCase {
    @MainActor
    func testReceiptHasUsableSizeBeforeItsWindowIsShown() {
        let receipt = BrowserCaptureReceipt(detail: .tradeURL, outcome: .saved, message: "Saved", value: "https://steamcommunity.com/tradeoffer/new/?partner=39734273&token=fixture1", observedValue: nil, fieldLabel: "Trade URL")
        let view = ReceiptOverlayView(receipt: receipt, accountName: "fixture", displayName: "Fixture account", close: {})
        let controller = NSHostingController(rootView: view)
        let size = controller.sizeThatFits(in: NSSize(width: 360, height: 10_000))
        XCTAssertEqual(size.width, 360)
        XCTAssertGreaterThan(size.height, 180)
        XCTAssertLessThan(size.height, 480)
        let overlay = BrowserReceiptOverlay()
        overlay.show(receipt, account: Account(displayName: "Fixture account", login: "fixture"),
                     profile: URL(fileURLWithPath: "/tmp/nonexistent-overlay-fixture"), executable: URL(fileURLWithPath: "/not-a-running-browser"))
        XCTAssertEqual(overlay.panel?.frame.width, 360)
        XCTAssertGreaterThan(overlay.panel?.frame.height ?? 0, 180)
        XCTAssertEqual(overlay.panel?.canBecomeKey, false)
        XCTAssertEqual(overlay.panel?.canBecomeMain, false)
        XCTAssertEqual(overlay.panel?.isVisible, false)
        overlay.dismiss()
        XCTAssertNil(overlay.panel)
    }
    @MainActor
    func testSecondReceiptJoinsTheFirstInsteadOfReplacingIt() {
        let account = Account(displayName: "Fixture account", login: "fixture")
        let profile = URL(fileURLWithPath: "/tmp/nonexistent-overlay-fixture"), executable = URL(fileURLWithPath: "/not-a-running-browser")
        let key = BrowserCaptureReceipt(detail: .backpackAPIKey, outcome: .saved, message: "Saved", value: "fixture-key", observedValue: nil, fieldLabel: nil)
        let token = BrowserCaptureReceipt(detail: .backpackAccessToken, outcome: .saved, message: "Saved", value: "fixture-token", observedValue: nil, fieldLabel: nil)
        let overlay = BrowserReceiptOverlay()
        overlay.show(key, account: account, profile: profile, executable: executable)
        let oneHeight = overlay.panel?.frame.height ?? 0
        overlay.show(token, account: account, profile: profile, executable: executable)
        XCTAssertEqual(overlay.receipts.map(\.detail), [.backpackAccessToken, .backpackAPIKey])
        XCTAssertGreaterThan(overlay.panel?.frame.height ?? 0, oneHeight)
        XCTAssertLessThanOrEqual(overlay.panel?.frame.height ?? 0, 480)
        overlay.show(key, account: Account(displayName: "Other", login: "other"), profile: profile, executable: executable)
        XCTAssertEqual(overlay.receipts.map(\.id), [key.id], "another account never inherits these cards")
        overlay.dismiss()
        XCTAssertTrue(overlay.receipts.isEmpty)
    }
    @MainActor
    func testOverlayNeverMatchesAnotherProfileOrPersonalChrome() {
        let profile = URL(fileURLWithPath: "/tmp/fixture-profile")
        let executable = URL(fileURLWithPath: "/Applications/Test Chrome")
        let arguments = [executable.path, "--user-data-dir=\(profile.path)"]
        XCTAssertTrue(BrowserReceiptOverlay.matchesAccount(arguments: arguments, profile: profile, executable: executable))
        XCTAssertFalse(BrowserReceiptOverlay.matchesAccount(arguments: [executable.path], profile: profile, executable: executable))
        XCTAssertFalse(BrowserReceiptOverlay.matchesAccount(arguments: [executable.path, "--user-data-dir=/tmp/other-profile"], profile: profile, executable: executable))
        XCTAssertFalse(BrowserReceiptOverlay.matchesAccount(arguments: ["/Applications/Other Chrome", arguments[1]], profile: profile, executable: executable))
    }
    @MainActor
    func testReceiptStaysInsideBrowserAndVisibleDisplayOnMultipleScreens() {
        let display = NSRect(x: -1440, y: 24, width: 1440, height: 876)
        let browser = NSRect(x: -1200, y: 0, width: 1000, height: 900)
        let frame = BrowserReceiptOverlay.placement(browser: browser, visible: display, size: NSSize(width: 360, height: 300))
        XCTAssertTrue(display.contains(frame)); XCTAssertTrue(browser.contains(frame))
        XCTAssertEqual(frame.maxX, browser.maxX - 12); XCTAssertEqual(frame.minY, display.minY + 12)
        let offscreen = BrowserReceiptOverlay.placement(browser: NSRect(x: 2000, y: 0, width: 800, height: 600), visible: display, size: frame.size)
        XCTAssertTrue(offscreen.isEmpty)
    }
    @MainActor
    func testReceiptHidesWhileAFileDialogIsTheFrontBrowserWindow() {
        // Bounds measured on macOS 26: an open panel shown as a sheet, and the
        // file-panel service's twin window with the same bounds.
        let browser = CGRect(x: 0, y: 33, width: 1470, height: 851)
        let dialog = CGRect(x: 295, y: 234, width: 880, height: 448)
        let idleService = CGRect(x: 0, y: 456, width: 500, height: 500)
        XCTAssertNil(BrowserReceiptOverlay.hostWindow(windows: [dialog, browser], filePanels: [idleService, dialog]))
        // Once the dialog closes the browser window hosts the receipt again,
        // even if the service keeps its window around.
        XCTAssertEqual(BrowserReceiptOverlay.hostWindow(windows: [browser], filePanels: [idleService, dialog]), browser)
        // A popup window is a real browser window, also when it sits centred
        // over a full-width window: it has no twin, so it hosts the receipt.
        let popup = CGRect(x: 485, y: 208, width: 500, height: 500)
        XCTAssertEqual(BrowserReceiptOverlay.hostWindow(windows: [popup, browser], filePanels: [idleService]), popup)
        // Another app's file dialog elsewhere on screen changes nothing.
        XCTAssertEqual(BrowserReceiptOverlay.hostWindow(windows: [browser], filePanels: [CGRect(x: 300, y: 140, width: 880, height: 448)]), browser)
        XCTAssertNil(BrowserReceiptOverlay.hostWindow(windows: [], filePanels: []))
    }
}
