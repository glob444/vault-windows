import XCTest
import AppKit
import CryptoKit
import VaultCore
@testable import VaultApp

final class PasteAttachmentsTests: XCTestCase {
    private var pasteboards: [NSPasteboard] = []
    override func tearDown() {
        pasteboards.forEach { $0.releaseGlobally() }
        pasteboards.removeAll()
        super.tearDown()
    }
    private func pasteboard() -> NSPasteboard {
        let board = NSPasteboard(name: NSPasteboard.Name("vault-paste-test-\(UUID().uuidString)"))
        board.clearContents()
        pasteboards.append(board)
        return board
    }
    private func pngFixture() throws -> Data {
        let rep = try XCTUnwrap(NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: 2, pixelsHigh: 2, bitsPerSample: 8,
                                                 samplesPerPixel: 4, hasAlpha: true, isPlanar: false, colorSpaceName: .deviceRGB,
                                                 bytesPerRow: 0, bitsPerPixel: 0))
        return try XCTUnwrap(rep.representation(using: .png, properties: [:]))
    }

    func testScreenshotBecomesATimestampedPNG() throws {
        let board = pasteboard(), png = try pngFixture()
        board.setData(png, forType: .png)
        var parts = DateComponents(); parts.year = 2026; parts.month = 11; parts.day = 17; parts.hour = 9; parts.minute = 5; parts.second = 7
        let now = try XCTUnwrap(Calendar.current.date(from: parts))
        let items = PastedAttachment.read(from: board, now: now)
        XCTAssertEqual(items, [PastedAttachment(filename: "Pasted image 2026-11-17 at 09.05.07.png", data: png)])
    }

    func testTIFFImageIsConvertedToPNG() throws {
        let board = pasteboard()
        let tiff = try XCTUnwrap(NSBitmapImageRep(data: try pngFixture())?.tiffRepresentation)
        board.setData(tiff, forType: .tiff)
        let item = try XCTUnwrap(PastedAttachment.read(from: board).first)
        XCTAssertTrue(item.filename.hasSuffix(".png"))
        XCTAssertEqual(Array(item.data.prefix(4)), [0x89, 0x50, 0x4E, 0x47])
    }

    func testTextIsLeftToTheFocusedField() throws {
        let board = pasteboard()
        board.setString("a note", forType: .string)
        XCTAssertEqual(PastedAttachment.read(from: board), [])
        board.clearContents()
        XCTAssertEqual(PastedAttachment.read(from: board), [])
    }

    func testCopiedFilesAttachButFoldersAreSkipped() throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("vault-paste-test-\(UUID())")
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: root) }
        let file = root.appendingPathComponent("receipt.pdf"), folder = root.appendingPathComponent("Folder")
        try Data("pdf".utf8).write(to: file)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)

        let board = pasteboard()
        board.writeObjects([file as NSURL, folder as NSURL])
        XCTAssertEqual(PastedAttachment.read(from: board), [PastedAttachment(filename: "receipt.pdf", data: Data("pdf".utf8))])

        // Only a folder: nothing to attach, and its name is not pasted as an image.
        let folderOnly = pasteboard()
        folderOnly.writeObjects([folder as NSURL])
        XCTAssertEqual(PastedAttachment.read(from: folderOnly), [])
    }

    func testOnlyPlainCommandVIsAPaste() throws {
        func key(_ characters: String, _ flags: NSEvent.ModifierFlags) throws -> NSEvent {
            try XCTUnwrap(NSEvent.keyEvent(with: .keyDown, location: .zero, modifierFlags: flags, timestamp: 0, windowNumber: 0,
                                           context: nil, characters: characters, charactersIgnoringModifiers: characters,
                                           isARepeat: false, keyCode: 9))
        }
        typealias Catcher = PasteAttachmentCatcher.CatcherView
        XCTAssertTrue(Catcher.isPaste(try key("v", .command)))
        XCTAssertTrue(Catcher.isPaste(try key("V", [.command, .capsLock])))
        XCTAssertFalse(Catcher.isPaste(try key("v", [.command, .shift])))
        XCTAssertFalse(Catcher.isPaste(try key("v", [.command, .option])))
        XCTAssertFalse(Catcher.isPaste(try key("v", [])))
        XCTAssertFalse(Catcher.isPaste(try key("c", .command)))
    }

    @MainActor
    func testPastedImageIsSavedEncryptedOnTheAccount() throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("vault-paste-model-\(UUID())")
        defer { try? FileManager.default.removeItem(at: root) }
        let key = SymmetricKey(size: .bits256), store = VaultStore(directory: root.appendingPathComponent("store"))
        let account = Account(displayName: "Example account", login: "example")
        let document = VaultDocument(accounts: [account])
        try store.save(document, key: key)
        let model = VaultModel(store: store, key: key, document: document, accountsDirectory: root.appendingPathComponent("inbox"))
        defer { model.flushAllHistory() }

        let text = pasteboard(); text.setString("not an image", forType: .string)
        XCTAssertFalse(model.pasteAttachments(from: text, to: account))
        XCTAssertEqual(model.accounts[0].attachments, [])

        let board = pasteboard(), png = try pngFixture()
        board.setData(png, forType: .png)
        XCTAssertTrue(model.pasteAttachments(from: board, to: account))
        let attachment = try XCTUnwrap(model.accounts[0].attachments.first)
        XCTAssertTrue(attachment.filename.hasPrefix("Pasted image "))
        XCTAssertEqual(attachment.byteCount, png.count)
        XCTAssertEqual(try store.loadAttachment(id: attachment.id, key: key), png)

        model.lock()
        XCTAssertFalse(model.pasteAttachments(from: board, to: account))
    }
}
