import AppKit
import SwiftUI

/// Zoom levels and sizes for the picture viewer, kept apart from AppKit so tests can check them.
/// A zoom of 1 is the picture at its natural size, as Preview shows it at 100%.
enum ImageZoom {
    static let minimum: CGFloat = 0.02
    static let maximum: CGFloat = 8
    /// What the + and − buttons step through.
    static let steps: [CGFloat] = [0.1, 0.25, 0.33, 0.5, 0.67, 0.75, 1, 1.25, 1.5, 2, 3, 4, 6, 8]

    static func clamp(_ zoom: CGFloat) -> CGFloat { min(max(zoom, minimum), maximum) }

    /// The zoom that shows the whole picture in the viewport. Never above 100%, so a small
    /// picture is not blown up into a blur.
    static func fit(image: CGSize, in viewport: CGSize) -> CGFloat {
        guard image.width > 0, image.height > 0, viewport.width > 0, viewport.height > 0 else { return 1 }
        return clamp(min(1, viewport.width / image.width, viewport.height / image.height))
    }

    /// Skips a level within 10% of the current zoom, so every press visibly changes the picture.
    static func zoomIn(from zoom: CGFloat) -> CGFloat { steps.first { $0 > zoom * 1.1 } ?? maximum }
    static func zoomOut(from zoom: CGFloat) -> CGFloat { steps.last { $0 < zoom / 1.1 } ?? minimum }

    static func isAtFit(_ zoom: CGFloat, fit: CGFloat) -> Bool { abs(zoom - fit) < 0.005 }

    /// Double-click goes from the whole picture to 100%, and back. A picture already shown
    /// at 100% when fitted goes to 200% instead.
    static func doubleClickTarget(current: CGFloat, fit: CGFloat) -> CGFloat {
        guard isAtFit(current, fit: fit) else { return fit }
        return fit < 0.995 ? 1 : clamp(fit * 2)
    }

    static func percent(_ zoom: CGFloat) -> String { "\(Int((zoom * 100).rounded()))%" }

    /// The viewer's size: room for the picture at 100% plus the bar above it, inside the
    /// space available, and never so small the controls crowd.
    static func viewerSize(image: CGSize, available: CGSize) -> CGSize {
        let chrome: CGFloat = 76
        let minimum = CGSize(width: 520, height: 360)
        let width = min(max(minimum.width, image.width), max(minimum.width, available.width))
        let height = min(max(minimum.height, image.height + chrome), max(minimum.height, available.height))
        return CGSize(width: width.rounded(), height: height.rounded())
    }

    /// A picture that reports no size still gets a frame to draw in.
    static func drawableSize(_ size: CGSize) -> CGSize {
        size.width > 0 && size.height > 0 ? size : CGSize(width: 1, height: 1)
    }
}

/// A screenshot thumbnail, decrypted and decoded once rather than on every keystroke in the
/// editor around it. Click it to open it in the zoomable viewer.
struct ZoomablePicture: View {
    let id: UUID
    let title: String
    var maxHeight: CGFloat = 180
    let load: () -> NSImage?
    @State private var image: NSImage?
    @State private var enlarged = false

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            if let image {
                Image(nsImage: image).resizable().scaledToFit()
                    .frame(maxHeight: maxHeight)
                    .clipShape(RoundedRectangle(cornerRadius: 6))
                    .onTapGesture { enlarged = true }
                    .help("Click to open it and zoom in")
                    .sheet(isPresented: $enlarged) { ImageViewerSheet(image: image, title: title) }
            } else {
                Color.clear.frame(height: 1)
            }
        }
        .task(id: id) { image = load() }
    }
}

/// A picture in a sheet that zooms: pinch, ⌘ or ⌥ scroll, double-click, the buttons or ⌘= ⌘− ⌘0 ⌘9.
/// Drag or scroll to move around a zoomed picture.
struct ImageViewerSheet: View {
    let image: NSImage
    let title: String
    @StateObject private var zoom = ImageZoomController()
    @State private var size: CGSize
    @Environment(\.dismiss) private var dismiss

    init(image: NSImage, title: String) {
        self.image = image
        self.title = title
        let screen = NSScreen.main?.visibleFrame.size ?? CGSize(width: 1440, height: 900)
        let window = Self.hostWindow()?.frame.size ?? screen
        let available = CGSize(width: min(screen.width * 0.9, window.width - 40),
                               height: min(screen.height * 0.9, window.height - 60))
        _size = State(initialValue: ImageZoom.viewerSize(image: ImageZoom.drawableSize(image.size), available: available))
    }

    var body: some View {
        VStack(spacing: 0) {
            HStack(spacing: 8) {
                Text(title.isEmpty ? "Picture" : title).font(.ui(13, .semibold)).lineLimit(1)
                Spacer(minLength: 12)
                zoomButton("minus.magnifyingglass", help: "Zoom out (⌘−)") { zoom.zoomOut() }
                    .keyboardShortcut("-", modifiers: .command)
                Text(ImageZoom.percent(zoom.magnification))
                    .font(.ui(11.5, .medium)).monospacedDigit().foregroundStyle(.secondary)
                    .frame(width: 44)
                zoomButton("plus.magnifyingglass", help: "Zoom in (⌘=)") { zoom.zoomIn() }
                    .keyboardShortcut("=", modifiers: .command)
                Button("Fit") { zoom.fit() }
                    .keyboardShortcut("9", modifiers: .command)
                    .disabled(zoom.atFit)
                    .help("Show the whole picture (⌘9)")
                Button("100%") { zoom.actualSize() }
                    .keyboardShortcut("0", modifiers: .command)
                    .disabled(abs(zoom.magnification - 1) < 0.005)
                    .help("Actual size (⌘0)")
                Button("Done") { dismiss() }.keyboardShortcut(.defaultAction)
            }
            .background {
                // Escape closes it too.
                Button("Close") { dismiss() }.keyboardShortcut(.cancelAction)
                    .opacity(0).frame(width: 0, height: 0).accessibilityHidden(true)
            }
            .controlSize(.small)
            .padding(.horizontal, 14).padding(.vertical, 9)
            Divider()
            ZoomableImage(image: image, controller: zoom)
            Divider()
            Text("Pinch or ⌘ scroll to zoom · double-click for 100% · drag to move around")
                .font(.ui(10.5)).foregroundStyle(.tertiary)
                .frame(maxWidth: .infinity)
                .padding(.vertical, 6)
        }
        .frame(width: size.width, height: size.height)
    }

    /// The window the viewer opens over, so it is never bigger than that window. `mainWindow`
    /// is nil while Vault is not the active app, so fall back to the frontmost ordinary window.
    private static func hostWindow() -> NSWindow? {
        NSApp.mainWindow ?? NSApp.orderedWindows.first { window in
            window.isVisible && window.sheetParent == nil && !(window is NSPanel)
        }
    }

    private func zoomButton(_ symbol: String, help: String, action: @escaping () -> Void) -> some View {
        Button(action: action) { Image(systemName: symbol).font(.system(size: 13)) }
            .buttonStyle(.borderless)
            .help(help)
    }
}

/// Lets the SwiftUI buttons drive the AppKit view, and shows its zoom.
@MainActor
final class ImageZoomController: ObservableObject {
    @Published private(set) var magnification: CGFloat = 1
    @Published private(set) var atFit = true
    weak var view: ZoomingImageScrollView?

    func zoomIn() { guard let view else { return }; view.zoom(to: ImageZoom.zoomIn(from: view.magnification)) }
    func zoomOut() { guard let view else { return }; view.zoom(to: ImageZoom.zoomOut(from: view.magnification)) }
    func fit() { view?.fit() }
    func actualSize() { view?.zoom(to: 1) }

    func show(_ magnification: CGFloat, atFit: Bool) {
        if self.magnification != magnification { self.magnification = magnification }
        if self.atFit != atFit { self.atFit = atFit }
    }
}

struct ZoomableImage: NSViewRepresentable {
    let image: NSImage
    let controller: ImageZoomController

    func makeNSView(context: Context) -> ZoomingImageScrollView {
        let view = ZoomingImageScrollView(image: image)
        view.onZoomChange = { [weak controller] magnification, atFit in controller?.show(magnification, atFit: atFit) }
        controller.view = view
        return view
    }

    /// Leaves the zoom alone unless the picture itself changed, so a redraw never resets it.
    func updateNSView(_ view: ZoomingImageScrollView, context: Context) {
        if view.image !== image { view.setImage(image) }
        controller.view = view
    }
}

/// NSScrollView's own magnification: trackpad pinch and smart zoom come with it.
final class ZoomingImageScrollView: NSScrollView {
    private(set) var image: NSImage
    var onZoomChange: ((CGFloat, Bool) -> Void)?
    private let imageView = DraggableImageView()
    /// True until the user zooms: the picture then refits when the viewport changes size.
    private var followsFit = true
    private var fittedViewport: CGSize = .zero

    init(image: NSImage) {
        self.image = image
        super.init(frame: NSRect(x: 0, y: 0, width: 400, height: 300))
        let clip = CenteringClipView()
        clip.drawsBackground = false
        contentView = clip
        drawsBackground = false
        hasVerticalScroller = true
        hasHorizontalScroller = true
        autohidesScrollers = true
        allowsMagnification = true
        minMagnification = ImageZoom.minimum
        maxMagnification = ImageZoom.maximum
        imageView.imageScaling = .scaleAxesIndependently
        imageView.isEditable = false
        imageView.onDoubleClick = { [weak self] point in self?.toggleZoom(at: point) }
        documentView = imageView
        setImage(image)
        contentView.postsBoundsChangedNotifications = true
        NotificationCenter.default.addObserver(self, selector: #selector(boundsChanged),
                                               name: NSView.boundsDidChangeNotification, object: contentView)
        NotificationCenter.default.addObserver(self, selector: #selector(userStartedZooming),
                                               name: NSScrollView.willStartLiveMagnifyNotification, object: self)
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) { fatalError("init(coder:) is not used") }

    func setImage(_ image: NSImage) {
        self.image = image
        imageView.image = image
        var size = image.size
        if size.width <= 0 || size.height <= 0, let rep = image.representations.first {
            size = CGSize(width: rep.pixelsWide, height: rep.pixelsHigh)
        }
        imageView.frame = NSRect(origin: .zero, size: ImageZoom.drawableSize(size))
        followsFit = true
        fittedViewport = .zero
        needsLayout = true
    }

    /// The room the picture has with no scroll bars. A fitted picture needs none, so measuring
    /// with them would make "fit" change as they come and go, when scroll bars are always shown.
    private var viewport: CGSize {
        NSScrollView.contentSize(forFrameSize: frame.size, horizontalScrollerClass: nil, verticalScrollerClass: nil,
                                 borderType: borderType, controlSize: .regular, scrollerStyle: scrollerStyle)
    }
    var fitMagnification: CGFloat { ImageZoom.fit(image: imageView.frame.size, in: viewport) }

    override func layout() {
        super.layout()
        guard viewport.width > 1, viewport.height > 1, followsFit, viewport != fittedViewport else { return }
        fittedViewport = viewport
        applyFit()
    }

    func fit() {
        followsFit = true
        fittedViewport = viewport
        applyFit()
    }

    /// Zooms around `point` in the picture's coordinates, or around the middle of what is shown.
    func zoom(to magnification: CGFloat, around point: NSPoint? = nil) {
        followsFit = false
        let shown = contentView.bounds
        setMagnification(ImageZoom.clamp(magnification), centeredAt: point ?? NSPoint(x: shown.midX, y: shown.midY))
        report()
    }

    private func applyFit() {
        setMagnification(fitMagnification, centeredAt: NSPoint(x: imageView.frame.midX, y: imageView.frame.midY))
        report()
    }

    private func toggleZoom(at point: NSPoint) {
        let target = ImageZoom.doubleClickTarget(current: magnification, fit: fitMagnification)
        if ImageZoom.isAtFit(target, fit: fitMagnification) { fit() } else { zoom(to: target, around: point) }
    }

    /// ⌘ or ⌥ with the scroll wheel zooms around the pointer; a plain scroll moves around.
    override func scrollWheel(with event: NSEvent) {
        guard !event.modifierFlags.intersection([.command, .option]).isEmpty else { return super.scrollWheel(with: event) }
        let delta = event.scrollingDeltaY * (event.hasPreciseScrollingDeltas ? 0.01 : 0.1)
        guard delta != 0 else { return }
        zoom(to: magnification * exp(delta), around: contentView.convert(event.locationInWindow, from: nil))
    }

    override func smartMagnify(with event: NSEvent) {
        followsFit = false
        super.smartMagnify(with: event)
    }

    @objc private func userStartedZooming() { followsFit = false }
    @objc private func boundsChanged() { report() }

    /// Sent on the next turn of the run loop, so SwiftUI never sees a change during a view update.
    private func report() {
        let magnification = magnification
        let atFit = ImageZoom.isAtFit(magnification, fit: fitMagnification)
        DispatchQueue.main.async { [weak self] in self?.onZoomChange?(magnification, atFit) }
    }
}

/// Keeps a picture smaller than the viewport in the middle instead of the bottom-left corner.
final class CenteringClipView: NSClipView {
    override func constrainBoundsRect(_ proposedBounds: NSRect) -> NSRect {
        var rect = super.constrainBoundsRect(proposedBounds)
        guard let document = documentView?.frame else { return rect }
        if rect.width > document.width { rect.origin.x = document.midX - rect.width / 2 }
        if rect.height > document.height { rect.origin.y = document.midY - rect.height / 2 }
        return rect
    }
}

/// The picture: flipped so a tall one opens at its top, dragged to move around, double-clicked to zoom.
final class DraggableImageView: NSImageView {
    var onDoubleClick: ((NSPoint) -> Void)?
    private var dragAnchor: NSPoint?

    override var isFlipped: Bool { true }
    override var acceptsFirstResponder: Bool { false }
    override var mouseDownCanMoveWindow: Bool { false }
    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }

    override func mouseDown(with event: NSEvent) {
        let point = convert(event.locationInWindow, from: nil)
        if event.clickCount == 2 {
            dragAnchor = nil
            onDoubleClick?(point)
            return
        }
        dragAnchor = point
        NSCursor.closedHand.push()
    }

    /// Keeps the spot that was grabbed under the pointer.
    override func mouseDragged(with event: NSEvent) {
        guard let anchor = dragAnchor, let scrollView = enclosingScrollView else { return }
        let clip = scrollView.contentView
        let now = convert(event.locationInWindow, from: nil)
        var origin = clip.bounds.origin
        origin.x += anchor.x - now.x
        origin.y += anchor.y - now.y
        clip.scroll(to: clip.constrainBoundsRect(NSRect(origin: origin, size: clip.bounds.size)).origin)
        scrollView.reflectScrolledClipView(clip)
    }

    override func mouseUp(with event: NSEvent) {
        if dragAnchor != nil { NSCursor.pop() }
        dragAnchor = nil
    }
}
