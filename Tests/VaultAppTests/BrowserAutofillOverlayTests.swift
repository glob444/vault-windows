import XCTest
import SwiftUI
import VaultCore
@testable import VaultApp

final class BrowserAutofillOverlayTests: XCTestCase {
    @MainActor func testCodeRequiresMatchingPageAndExplicitClickAndIsConsumedOnce() {
        let state = BrowserAutofillState()
        let account = Account(displayName: "Fixture", login: "fixture", password: "fixture",
            guardSecrets: GuardSecrets(sharedSecret: "AAECAwQFBgcICQoLDA0ODxAREhM=", identitySecret: ""))
        let page = BrowserAutofillState.Page(tabID: 1, documentID: "doc", pageURL: "https://steamcommunity.com/login/home/", screen: "guard")
        state.update(account: account, page: page)
        XCTAssertNil(state.takeCommand())
        XCTAssertTrue(state.canFill("guardCode")); XCTAssertFalse(state.canFill("login"))
        state.request("guardCode")
        XCTAssertTrue(state.busy)
        let command = state.takeCommand()
        XCTAssertEqual(command?["kind"] as? String, "guardCode")
        XCTAssertNil(state.takeCommand())
        state.complete(id: UUID(), success: true)
        XCTAssertTrue(state.busy)
        state.complete(id: UUID(uuidString: command!["id"] as! String)!, success: true)
        XCTAssertFalse(state.busy)
        XCTAssertEqual(state.status, "Filled. Continue on Steam.")
        state.lastSeen -= 10
        XCTAssertFalse(state.canFill("guardCode"))
    }
    @MainActor func testTabOrDocumentChangeCancelsPendingClick() {
        let state = BrowserAutofillState()
        let account = Account(displayName: "Fixture", login: "fixture", password: "fixture")
        state.update(account: account, page: .init(tabID: 1, documentID: "doc", pageURL: "https://steamcommunity.com/login/", screen: "login"))
        state.request("login")
        state.update(account: account, page: .init(tabID: 1, documentID: "new-doc", pageURL: "https://steamcommunity.com/login/", screen: "login"))
        XCTAssertNil(state.takeCommand()); XCTAssertFalse(state.busy)
        state.update(account: account, page: .init(tabID: 2, documentID: nil, pageURL: nil, screen: nil))
        XCTAssertFalse(state.canFill("login")); XCTAssertFalse(state.canFill("guardCode"))
        XCTAssertTrue(state.hint.contains("Sign in through Steam"))
    }
    @MainActor func testCardHasUsableSizeAndMinimizes() {
        let state = BrowserAutofillState()
        state.update(account: Account(displayName: "Fixture account", login: "fixture"),
                     page: .init(tabID: 1, documentID: nil, pageURL: nil, screen: nil))
        let controller = NSHostingController(rootView: BrowserAutofillOverlayView(state: state))
        let expanded = controller.sizeThatFits(in: NSSize(width: 360, height: 10_000))
        XCTAssertEqual(expanded.width, 360); XCTAssertGreaterThan(expanded.height, 150); XCTAssertLessThan(expanded.height, 300)
        if let path = ProcessInfo.processInfo.environment["VAULT_AUTOFILL_PREVIEW"] {
            controller.view.setFrameSize(expanded)
            controller.view.layoutSubtreeIfNeeded()
            if let bitmap = controller.view.bitmapImageRepForCachingDisplay(in: controller.view.bounds) {
                controller.view.cacheDisplay(in: controller.view.bounds, to: bitmap)
                try? bitmap.representation(using: .png, properties: [:])?.write(to: URL(fileURLWithPath: path))
            }
        }
        state.collapsed = true
        RunLoop.main.run(until: Date().addingTimeInterval(0.05))
        let collapsed = controller.sizeThatFits(in: NSSize(width: 360, height: 10_000))
        XCTAssertLessThan(collapsed.height, 100)
    }

    @MainActor func testReceiptSurvivesStaleAutofillWithoutAllowingStaleCommands() {
        let state = BrowserAutofillState()
        state.lastSeen = -100
        XCTAssertFalse(state.shouldShow)
        state.receipts = [BrowserCaptureReceipt(detail: .backpackAPIKey, outcome: .saved, message: "Saved", value: "fixture", observedValue: nil, fieldLabel: nil)]
        XCTAssertTrue(state.shouldShow)
        XCTAssertFalse(state.canFill("login")); XCTAssertFalse(state.canFill("guardCode"))
        state.receipts = []
        XCTAssertFalse(state.shouldShow)
    }

    /// backpack.tf shows the API key and the access token on one page and Vault
    /// saves them back to back. The second save must not hide the first.
    @MainActor func testBackpackKeyAndAccessTokenReceiptsBothStayVisible() {
        let key = BrowserCaptureReceipt(detail: .backpackAPIKey, outcome: .saved, message: "Saved", value: "fixture-key", observedValue: nil, fieldLabel: nil)
        let token = BrowserCaptureReceipt(detail: .backpackAccessToken, outcome: .saved, message: "Saved", value: "fixture-token", observedValue: nil, fieldLabel: nil)
        var list = BrowserCaptureReceipt.merging(key, into: [])
        list = BrowserCaptureReceipt.merging(token, into: list)
        XCTAssertEqual(list.map(\.detail), [.backpackAccessToken, .backpackAPIKey])
        let newerKey = BrowserCaptureReceipt(detail: .backpackAPIKey, outcome: .saved, message: "Saved", value: "fixture-key-2", observedValue: nil, fieldLabel: nil)
        list = BrowserCaptureReceipt.merging(newerKey, into: list)
        XCTAssertEqual(list.map(\.id), [newerKey.id, token.id], "a newer value replaces that detail's card only")
        let codes = (0..<6).map { BrowserCaptureReceipt(detail: .walletCode, outcome: .saved, message: "Saved", value: "code-\($0)", observedValue: nil, fieldLabel: nil) }
        let redeemed = codes.reduce(into: [BrowserCaptureReceipt]()) { $0 = BrowserCaptureReceipt.merging($1, into: $0) }
        XCTAssertEqual(redeemed.count, BrowserCaptureReceipt.visibleLimit, "each redeemed code keeps a card, up to the limit")

        let state = BrowserAutofillState()
        state.update(account: Account(displayName: "Fixture account", login: "fixture"), page: .init(tabID: 1, documentID: nil, pageURL: nil, screen: nil))
        let controller = NSHostingController(rootView: BrowserAutofillOverlayView(state: state))
        let empty = controller.sizeThatFits(in: NSSize(width: 360, height: 10_000)).height
        state.receipts = [key]
        RunLoop.main.run(until: Date().addingTimeInterval(0.05))
        let one = controller.sizeThatFits(in: NSSize(width: 360, height: 10_000)).height
        state.receipts = BrowserCaptureReceipt.merging(token, into: state.receipts)
        RunLoop.main.run(until: Date().addingTimeInterval(0.05))
        let two = controller.sizeThatFits(in: NSSize(width: 360, height: 10_000)).height
        XCTAssertGreaterThan(one, empty); XCTAssertGreaterThan(two, one + 60, "the second card adds height instead of replacing the first")
    }
}
