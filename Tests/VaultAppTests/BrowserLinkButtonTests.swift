import XCTest
import AppKit
@testable import VaultApp

final class BrowserLinkButtonTests: XCTestCase {
    @MainActor
    func testMiddleClickAndContextMenuOpenOnceAndRespectDisabledState() throws {
        _ = NSApplication.shared
        let button = AccountBrowserLinkButton(title: "Trade URL", target: nil, action: nil)
        button.frame = NSRect(x: 0, y: 0, width: 160, height: 30)
        button.target = button; button.action = #selector(AccountBrowserLinkButton.openInNewTab(_:))
        var opens = 0, copies = 0
        button.openLink = { opens += 1 }; button.copyLink = { copies += 1 }
        func event(_ type: NSEvent.EventType, point: CGPoint = CGPoint(x: 10, y: 10)) throws -> NSEvent {
            let event = try XCTUnwrap(NSEvent.mouseEvent(with: type, location: point, modifierFlags: [], timestamp: 0,
                                                        windowNumber: 0, context: nil, eventNumber: 0, clickCount: 1, pressure: 1))
            let cgEvent = try XCTUnwrap(event.cgEvent)
            cgEvent.setIntegerValueField(.mouseEventButtonNumber, value: 2)
            return try XCTUnwrap(NSEvent(cgEvent: cgEvent))
        }
        let down = try event(.otherMouseDown), up = try event(.otherMouseUp)
        XCTAssertEqual(down.buttonNumber, 2)
        XCTAssertEqual(down.locationInWindow, CGPoint(x: 10, y: 10))
        button.otherMouseDown(with: down); button.otherMouseUp(with: up)
        XCTAssertEqual(opens, 1)
        button.otherMouseUp(with: up)
        XCTAssertEqual(opens, 1, "A release without a press must not open another tab")
        button.otherMouseDown(with: down)
        button.otherMouseUp(with: try event(.otherMouseUp, point: CGPoint(x: 300, y: 10)))
        XCTAssertEqual(opens, 1, "Dragging outside cancels the middle click")
        let menu = try XCTUnwrap(button.menu(for: down))
        XCTAssertEqual(menu.items.map(\.title), ["Open in new tab", "Copy link"])
        for item in menu.items { NSApp.sendAction(try XCTUnwrap(item.action), to: item.target, from: item) }
        XCTAssertEqual(opens, 2); XCTAssertEqual(copies, 1)
        button.isEnabled = false
        button.otherMouseDown(with: down); button.otherMouseUp(with: up)
        XCTAssertNil(button.menu(for: down)); XCTAssertEqual(opens, 2)
    }
}
