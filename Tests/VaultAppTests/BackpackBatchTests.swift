import XCTest
import SwiftUI
import AppKit
import CryptoKit
import VaultCore
@testable import VaultApp

final class BackpackBatchTests: XCTestCase {
    private func state(total: Int, used: Int, slots: Int?) -> BackpackUtilityState {
        var state = BackpackUtilityState()
        state.usingItem = true; state.useTotal = total; state.usedCount = used; state.usedSlots = slots
        return state
    }

    @MainActor
    func testFailedBatchSaysHowFarItGot() {
        let partial = BackpackUtilityService.useMessage("USE_UNCERTAIN", state: state(total: 5, used: 2, slots: 500))
        XCTAssertTrue(partial.hasPrefix("Stopped after 2 of 5 expanders. Backpack now has 500 slots."))
        XCTAssertTrue(partial.contains("expander 3 of 5"))
        let none = BackpackUtilityService.useMessage("USE_UNCERTAIN", state: state(total: 5, used: 0, slots: nil))
        XCTAssertFalse(none.contains("Stopped after"))
        XCTAssertTrue(none.contains("expander 1 of 5"))
        let stopped = BackpackUtilityService.useMessage("GC_DISCONNECTED", state: state(total: 3, used: 1, slots: 400))
        XCTAssertTrue(stopped.hasPrefix("Stopped after 1 of 3 expanders."))
        XCTAssertTrue(stopped.hasSuffix(BackpackUtilityService.message("GC_DISCONNECTED")))
        let all = BackpackUtilityService.useMessage("CONNECTION_LOST", state: state(total: 3, used: 3, slots: 600))
        XCTAssertTrue(all.hasPrefix("All 3 expanders used. Backpack now has 600 slots."))
    }

    @MainActor
    func testSingleUseKeepsTheOriginalMessages() {
        XCTAssertEqual(BackpackUtilityService.useMessage("USE_UNCERTAIN", state: state(total: 1, used: 0, slots: nil)),
                       BackpackUtilityService.message("USE_UNCERTAIN"))
    }

    /// Renders the expander picker and review sheet from fixture data only; no Steam session is started.
    @MainActor func testRenderExpanderPickerForVisualQA() async throws {
        guard let destination = ProcessInfo.processInfo.environment["VAULT_BACKPACK_SNAPSHOT_DIR"] else {
            throw XCTSkip("Set VAULT_BACKPACK_SNAPSHOT_DIR to render the expander picker.")
        }
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("vault-backpack-render-" + UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: root) }
        let store = VaultStore(directory: root), key = SymmetricKey(size: .bits256)
        let account = Account(displayName: "Sample account", login: "sample", steamID: "76561198000000000")
        let document = VaultDocument(accounts: [account])
        try store.save(document, key: key)
        let model = VaultModel(store: store, key: key, document: document, accountsDirectory: root.appendingPathComponent("inbox"))
        try FileManager.default.createDirectory(atPath: destination, withIntermediateDirectories: true)
        func snapshot(slots: Int) throws -> BackpackSnapshot {
            try JSONDecoder().decode(BackpackSnapshot.self, from: Data("""
            {"steamID":"76561198000000000","slots":\(slots),"occupied":120,"premium":true,"expanders":["101","102","103","104","105"]}
            """.utf8))
        }
        let pages: [(String, AnyView)] = [
            ("picker-300", AnyView(AccountUtilitiesView(account: account))),
            ("picker-3800", AnyView(AccountUtilitiesView(account: account))),
            ("review-3", AnyView(ExpanderReviewView(account: account, review: ExpanderReview(assetIDs: ["101", "102", "103"], slots: 300)) {}))
        ]
        for (name, view) in pages {
            var state = BackpackUtilityState()
            state.snapshot = try snapshot(slots: name == "picker-3800" ? 3800 : 300); state.checkedAt = Date()
            model.backpacks[account.id] = state
            let content = view.environmentObject(model).frame(width: 560)
                .background(Color(nsColor: .windowBackgroundColor)).environment(\.colorScheme, .dark)
            let hosting = NSHostingView(rootView: content)
            let window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 560, height: 1100), styleMask: [.borderless], backing: .buffered, defer: false)
            window.isReleasedWhenClosed = false
            window.appearance = NSAppearance(named: .darkAqua)
            window.contentView = hosting
            window.orderFront(nil)
            try await Task.sleep(for: .milliseconds(300))
            hosting.layoutSubtreeIfNeeded()
            let bitmap = try XCTUnwrap(hosting.bitmapImageRepForCachingDisplay(in: hosting.bounds))
            hosting.cacheDisplay(in: hosting.bounds, to: bitmap)
            try XCTUnwrap(bitmap.representation(using: .png, properties: [:])).write(to: URL(fileURLWithPath: destination).appendingPathComponent(name + ".png"))
            window.close()
        }
    }
}
