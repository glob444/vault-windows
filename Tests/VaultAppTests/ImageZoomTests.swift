import CoreGraphics
import XCTest
@testable import VaultApp

final class ImageZoomTests: XCTestCase {
    func testFitShrinksABigPictureToTheTighterSide() {
        let zoom = ImageZoom.fit(image: CGSize(width: 4000, height: 1000), in: CGSize(width: 800, height: 600))
        XCTAssertEqual(zoom, 0.2, accuracy: 0.0001)
        let tall = ImageZoom.fit(image: CGSize(width: 500, height: 3000), in: CGSize(width: 800, height: 600))
        XCTAssertEqual(tall, 0.2, accuracy: 0.0001)
    }

    func testFitNeverBlowsUpASmallPicture() {
        XCTAssertEqual(ImageZoom.fit(image: CGSize(width: 40, height: 30), in: CGSize(width: 800, height: 600)), 1)
    }

    func testFitHandlesEmptySizesAndHugePictures() {
        XCTAssertEqual(ImageZoom.fit(image: .zero, in: CGSize(width: 800, height: 600)), 1)
        XCTAssertEqual(ImageZoom.fit(image: CGSize(width: 100, height: 100), in: .zero), 1)
        XCTAssertEqual(ImageZoom.fit(image: CGSize(width: 1_000_000, height: 10), in: CGSize(width: 800, height: 600)),
                       ImageZoom.minimum)
    }

    func testStepsGoToTheNextLevelAndStopAtTheEnds() {
        XCTAssertEqual(ImageZoom.zoomIn(from: 0.37), 0.5)
        // From a fit of 32%, one press must not stop at 33%, a change nobody would see.
        XCTAssertEqual(ImageZoom.zoomIn(from: 0.32), 0.5)
        XCTAssertEqual(ImageZoom.zoomOut(from: 0.34), 0.25)
        XCTAssertEqual(ImageZoom.zoomIn(from: 1), 1.25)
        XCTAssertEqual(ImageZoom.zoomIn(from: 1.001), 1.25)
        XCTAssertEqual(ImageZoom.zoomIn(from: 8), ImageZoom.maximum)
        XCTAssertEqual(ImageZoom.zoomOut(from: 0.37), 0.33)
        XCTAssertEqual(ImageZoom.zoomOut(from: 1), 0.75)
        XCTAssertEqual(ImageZoom.zoomOut(from: 0.1), ImageZoom.minimum)
        XCTAssertEqual(ImageZoom.zoomOut(from: ImageZoom.minimum), ImageZoom.minimum)
    }

    func testDoubleClickTogglesFitAndActualSize() {
        XCTAssertEqual(ImageZoom.doubleClickTarget(current: 0.4, fit: 0.4), 1)
        XCTAssertEqual(ImageZoom.doubleClickTarget(current: 1, fit: 0.4), 0.4)
        XCTAssertEqual(ImageZoom.doubleClickTarget(current: 3, fit: 0.4), 0.4)
        // Already at 100% when fitted: double-click shows it bigger, then back.
        XCTAssertEqual(ImageZoom.doubleClickTarget(current: 1, fit: 1), 2)
        XCTAssertEqual(ImageZoom.doubleClickTarget(current: 2, fit: 1), 1)
    }

    func testPercentLabel() {
        XCTAssertEqual(ImageZoom.percent(1), "100%")
        XCTAssertEqual(ImageZoom.percent(0.333), "33%")
        XCTAssertEqual(ImageZoom.percent(2.5), "250%")
    }

    func testViewerSizeFitsThePictureInsideWhatIsAvailable() {
        let available = CGSize(width: 1200, height: 800)
        let big = ImageZoom.viewerSize(image: CGSize(width: 3000, height: 2000), available: available)
        XCTAssertEqual(big, available)
        let small = ImageZoom.viewerSize(image: CGSize(width: 40, height: 30), available: available)
        XCTAssertEqual(small, CGSize(width: 520, height: 360))
        let medium = ImageZoom.viewerSize(image: CGSize(width: 700, height: 400), available: available)
        XCTAssertEqual(medium, CGSize(width: 700, height: 476))
        // A tiny window still leaves room for the controls.
        let cramped = ImageZoom.viewerSize(image: CGSize(width: 3000, height: 2000), available: CGSize(width: 300, height: 200))
        XCTAssertEqual(cramped, CGSize(width: 520, height: 360))
    }

    func testDrawableSizeNeverZero() {
        XCTAssertEqual(ImageZoom.drawableSize(.zero), CGSize(width: 1, height: 1))
        XCTAssertEqual(ImageZoom.drawableSize(CGSize(width: 10, height: 20)), CGSize(width: 10, height: 20))
    }
}
