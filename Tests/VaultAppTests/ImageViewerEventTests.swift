import AppKit
import XCTest
@testable import VaultApp

/// Real mouse events sent through a window, so hit-testing through the scroll and clip
/// views is covered too, not only the handlers.
@MainActor
final class ImageViewerEventTests: XCTestCase {
    private var window: NSWindow!
    private var viewer: ZoomingImageScrollView!

    override func setUp() async throws {
        try await super.setUp()
        // Far off screen, so nobody sees it; it has to be ordered in, or AppKit drops its mouse events.
        window = NSWindow(contentRect: NSRect(x: -20_000, y: -20_000, width: 800, height: 600),
                          styleMask: [.borderless], backing: .buffered, defer: false)
        window.isReleasedWhenClosed = false
        viewer = ZoomingImageScrollView(image: NSImage(size: NSSize(width: 3000, height: 2000)))
        window.contentView = viewer
        viewer.layoutSubtreeIfNeeded()
        window.orderFrontRegardless()
    }

    override func tearDown() async throws {
        window.close()
        window = nil
        viewer = nil
        try await super.tearDown()
    }

    private var fit: CGFloat { viewer.fitMagnification }
    private var picture: NSView { viewer.documentView! }

    private func send(_ type: NSEvent.EventType, at point: NSPoint, clicks: Int = 1) {
        let event = NSEvent.mouseEvent(with: type, location: point, modifierFlags: [], timestamp: 0,
                                       windowNumber: window.windowNumber, context: nil, eventNumber: 0,
                                       clickCount: clicks, pressure: type == .leftMouseUp ? 0 : 1)!
        window.sendEvent(event)
    }

    private func doubleClick(at point: NSPoint) {
        send(.leftMouseDown, at: point, clicks: 1)
        send(.leftMouseUp, at: point, clicks: 1)
        send(.leftMouseDown, at: point, clicks: 2)
        send(.leftMouseUp, at: point, clicks: 2)
    }

    func testOpensShowingTheWholePicture() {
        XCTAssertEqual(fit, 800.0 / 3000.0, accuracy: 0.001, "the whole 800 points of width, scroll bars or not")
        XCTAssertEqual(viewer.magnification, fit, accuracy: 0.001)
    }

    func testDoubleClickGoesTo100PercentAndBack() {
        let middle = NSPoint(x: 400, y: 300)
        doubleClick(at: middle)
        XCTAssertEqual(viewer.magnification, 1, accuracy: 0.001)
        doubleClick(at: middle)
        XCTAssertEqual(viewer.magnification, fit, accuracy: 0.001)
    }

    func testDragKeepsTheGrabbedSpotUnderThePointer() {
        viewer.zoom(to: 1)
        let start = NSPoint(x: 400, y: 300)
        let grabbed = picture.convert(start, from: nil)
        let originBefore = viewer.contentView.bounds.origin

        let end = NSPoint(x: 280, y: 380)
        send(.leftMouseDown, at: start)
        send(.leftMouseDragged, at: NSPoint(x: 340, y: 340))
        send(.leftMouseDragged, at: end)
        send(.leftMouseUp, at: end)

        XCTAssertNotEqual(viewer.contentView.bounds.origin, originBefore)
        let under = picture.convert(end, from: nil)
        XCTAssertEqual(under.x, grabbed.x, accuracy: 0.5)
        XCTAssertEqual(under.y, grabbed.y, accuracy: 0.5)
        XCTAssertEqual(viewer.magnification, 1, accuracy: 0.001, "a drag moves around, it never zooms")
    }

    func testCommandScrollZoomsAndPlainScrollDoesNot() throws {
        // Sent to the view under the pointer, as AppKit does, so it has to travel up to the viewer.
        let underPointer = try XCTUnwrap(window.contentView?.hitTest(NSPoint(x: 400, y: 300)))
        XCTAssertFalse(underPointer === viewer, "the picture, not the viewer, is under the pointer")
        func scroll(_ amount: Int32, command: Bool) throws {
            let cg = try XCTUnwrap(CGEvent(scrollWheelEvent2Source: nil, units: .pixel, wheelCount: 1,
                                           wheel1: amount, wheel2: 0, wheel3: 0))
            cg.flags = command ? .maskCommand : []
            underPointer.scrollWheel(with: try XCTUnwrap(NSEvent(cgEvent: cg)))
        }
        let before = viewer.magnification
        try scroll(10, command: true)
        XCTAssertGreaterThan(viewer.magnification, before)
        let zoomed = viewer.magnification
        try scroll(10, command: false)
        XCTAssertEqual(viewer.magnification, zoomed, accuracy: 0.0001)
    }
}
