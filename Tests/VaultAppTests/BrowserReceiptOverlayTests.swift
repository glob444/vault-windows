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
}
