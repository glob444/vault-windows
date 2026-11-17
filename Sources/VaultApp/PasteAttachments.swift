import AppKit
import SwiftUI
import VaultCore

/// What ⌘V attaches to an account: a copied screenshot or image, or files copied
/// in Finder. Text is never taken here, so pasting text keeps working as before.
struct PastedAttachment: Equatable {
    let filename: String
    let data: Data

    static func read(from pasteboard: NSPasteboard, now: Date = Date()) -> [PastedAttachment] {
        // Finder puts a copied file's name on the pasteboard as text too, so
        // files win over text. Folders are skipped.
        let urls = (pasteboard.readObjects(forClasses: [NSURL.self], options: [.urlReadingFileURLsOnly: true]) as? [URL]) ?? []
        let files = urls.compactMap { url -> PastedAttachment? in
            guard (try? url.resourceValues(forKeys: [.isRegularFileKey]).isRegularFile) == true,
                  let data = try? Data(contentsOf: url) else { return nil }
            return PastedAttachment(filename: url.lastPathComponent, data: data)
        }
        if !urls.isEmpty { return files }
        if let text = pasteboard.string(forType: .string), !text.isEmpty { return [] }
        guard let png = pngData(pasteboard) else { return [] }
        let stamp = DateFormatter()
        stamp.locale = Locale(identifier: "en_US_POSIX")
        stamp.dateFormat = "yyyy-MM-dd 'at' HH.mm.ss"
        return [PastedAttachment(filename: "Pasted image \(stamp.string(from: now)).png", data: png)]
    }

    private static func pngData(_ pasteboard: NSPasteboard) -> Data? {
        if let png = pasteboard.data(forType: .png), NSBitmapImageRep(data: png) != nil { return png }
        let tiff = pasteboard.data(forType: .tiff) ?? NSImage(pasteboard: pasteboard)?.tiffRepresentation
        return tiff.flatMap { NSBitmapImageRep(data: $0)?.representation(using: .png, properties: [:]) }
    }
}

/// Catches ⌘V in the window that shows it, before the focused text view does.
/// A text view drops pasted images, so an image or file goes to `attach`
/// instead; any other paste reaches the focused field unchanged.
struct PasteAttachmentCatcher: NSViewRepresentable {
    let attach: (NSPasteboard) -> Bool

    func makeNSView(context: Context) -> CatcherView { CatcherView() }
    func updateNSView(_ view: CatcherView, context: Context) { view.attach = attach }

    final class CatcherView: NSView {
        var attach: ((NSPasteboard) -> Bool)?
        private var monitor: Any?

        override func viewDidMoveToWindow() {
            super.viewDidMoveToWindow()
            if let monitor { NSEvent.removeMonitor(monitor); self.monitor = nil }
            guard window != nil else { return }
            monitor = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { [weak self] event in
                guard let self, let window = self.window, event.window === window, window.attachedSheet == nil,
                      Self.isPaste(event), self.attach?(.general) == true else { return event }
                return nil
            }
        }

        static func isPaste(_ event: NSEvent) -> Bool {
            event.modifierFlags.intersection(.deviceIndependentFlagsMask).subtracting([.capsLock, .numericPad, .function]) == .command
                && event.charactersIgnoringModifiers?.lowercased() == "v"
        }

        override func hitTest(_ point: NSPoint) -> NSView? { nil }
        deinit { if let monitor { NSEvent.removeMonitor(monitor) } }
    }
}

extension VaultModel {
    /// Saves pasted images and files as encrypted attachments of `account`.
    /// Returns false, leaving the paste to the focused field, when there is
    /// nothing to attach or Vault is locked.
    @discardableResult
    func pasteAttachments(from pasteboard: NSPasteboard = .general, to account: Account) -> Bool {
        guard unlocked, let key else { return false }
        let items = PastedAttachment.read(from: pasteboard)
        guard !items.isEmpty else { return false }
        var a = accounts.first { $0.id == account.id } ?? account
        var added: [String] = []
        for item in items {
            let name = (item.filename as NSString).deletingPathExtension
            let att = Attachment(filename: item.filename, label: name, byteCount: item.data.count)
            do {
                try store.saveAttachment(item.data, id: att.id, key: key)
                a.attachments.append(att); added.append(item.filename)
            } catch {
                errorMessage = "Could not attach \(item.filename): \(error.localizedDescription)"
            }
        }
        guard !added.isEmpty else { return true }
        update(a)
        statusMessage = added.count == 1 ? "Attached \(added[0])" : "Attached \(added.count) files"
        return true
    }
}
