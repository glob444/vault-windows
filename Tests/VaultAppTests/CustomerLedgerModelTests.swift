import XCTest
import AppKit
import CryptoKit
@testable import VaultCore
@testable import VaultApp

final class CustomerLedgerModelTests: XCTestCase {
    @MainActor
    private func withModel(_ body: (VaultModel, VaultStore, SymmetricKey) throws -> Void) throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("vault-ledger-model-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: root) }
        let key = SymmetricKey(size: .bits256)
        let store = VaultStore(directory: root.appendingPathComponent("store"))
        let document = VaultDocument(accounts: [Account(displayName: "Bot", login: "bot", password: "pw")])
        try store.save(document, key: key)
        let model = VaultModel(store: store, key: key, document: document, accountsDirectory: root.appendingPathComponent("inbox"))
        try body(model, store, key)
    }

    @MainActor
    func testAddEditAndDeleteSaveToDisk() throws {
        try withModel { model, store, key in
            XCTAssertEqual(model.customerCount, 0)
            model.addCustomer()
            let id = try XCTUnwrap(model.selectedCustomerID)
            model.customerBinding(id, \.name, default: "").wrappedValue = "Alice"
            model.customerBinding(id, \.notes, default: "").wrappedValue = "Bought 40 keys"
            model.editCustomer(id) { $0.fields.append(Field(label: "Telegram", value: "@alice")) }

            let saved = try store.loadCustomers(key: key).customers
            XCTAssertEqual(saved.map(\.name), ["Alice"])
            XCTAssertEqual(saved[0].notes, "Bought 40 keys")
            XCTAssertEqual(saved[0].fields.map(\.value), ["@alice"])

            model.deleteCustomer(id)
            XCTAssertEqual(try store.loadCustomers(key: key).customers, [])
            XCTAssertNil(model.selectedCustomerID)
        }
    }

    @MainActor
    func testScreenshotsAreSealedAndRemovedWithTheCustomer() throws {
        try withModel { model, store, key in
            model.addCustomer()
            let id = try XCTUnwrap(model.selectedCustomerID)
            let png = Data([0x89, 0x50, 0x4E, 0x47, 1, 2, 3])
            XCTAssertEqual(model.attachCustomerFiles([PastedAttachment(filename: "chat.png", data: png),
                                                      PastedAttachment(filename: "offer.png", data: Data([9]))], to: id), 2)
            let files = try XCTUnwrap(model.customer(id)?.attachments)
            XCTAssertEqual(files.map(\.label), ["chat", "offer"])
            XCTAssertEqual(model.customerFileData(files[0]), png)
            XCTAssertEqual(try store.loadCustomerFile(id: files[0].id, key: key), png)

            model.removeCustomerFile(files[1], from: id)
            XCTAssertEqual(model.customer(id)?.attachments.map(\.id), [files[0].id])
            XCTAssertThrowsError(try store.loadCustomerFile(id: files[1].id, key: key))

            model.deleteCustomer(id)
            XCTAssertThrowsError(try store.loadCustomerFile(id: files[0].id, key: key))
        }
    }

    @MainActor
    func testAccountAttachmentCleanupLeavesCustomerFilesAlone() throws {
        try withModel { model, store, key in
            model.addCustomer()
            let id = try XCTUnwrap(model.selectedCustomerID)
            model.attachCustomerFiles([PastedAttachment(filename: "proof.png", data: Data([1]))], to: id)
            let file = try XCTUnwrap(model.customer(id)?.attachments.first)
            model.purgeOrphanBlobs()
            XCTAssertEqual(try store.loadCustomerFile(id: file.id, key: key), Data([1]))
        }
    }

    @MainActor
    func testUnreadableLedgerIsNeverSavedOver() throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("vault-ledger-bad-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: root) }
        let key = SymmetricKey(size: .bits256)
        let store = VaultStore(directory: root.appendingPathComponent("store"))
        let document = VaultDocument(accounts: [])
        try store.save(document, key: key)
        try store.saveCustomers(CustomerLedger(customers: [Customer(name: "Kept")]), key: SymmetricKey(size: .bits256))
        let before = try Data(contentsOf: store.customersURL)

        let model = VaultModel(store: store, key: key, document: document, accountsDirectory: root.appendingPathComponent("inbox"))
        XCTAssertNil(model.customerLedger)
        XCTAssertNotNil(model.customerLedgerError)
        model.addCustomer()
        XCTAssertEqual(model.customerCount, 0)
        XCTAssertEqual(try Data(contentsOf: store.customersURL), before)
    }

    @MainActor
    func testSidebarSwitchesToTheLedgerAndBack() throws {
        try withModel { model, _, _ in
            model.addCustomer()
            let id = model.selectedCustomerID
            model.selectedCustomerID = nil
            model.showList(.customers)
            XCTAssertEqual(model.listFilter, .customers)
            XCTAssertTrue(model.customersFilter)
            XCTAssertEqual(model.selectedCustomerID, id)
            XCTAssertEqual(model.filteredAccounts.count, 1, "accounts stay listed for the compact view and menu bar")

            model.showList(.favorites)
            XCTAssertEqual(model.listFilter, .favorites)
            XCTAssertFalse(model.customersFilter)
        }
    }

    @MainActor
    func testSearchFiltersCustomers() throws {
        try withModel { model, _, _ in
            model.addCustomer()
            let a = try XCTUnwrap(model.selectedCustomerID)
            model.editCustomer(a) { $0.name = "Alice"; $0.tags = "vip" }
            model.addCustomer()
            let b = try XCTUnwrap(model.selectedCustomerID)
            model.editCustomer(b) { $0.name = "Bob"; $0.notes = "scammer, chargeback" }
            XCTAssertEqual(model.customers.map(\.name), ["Alice", "Bob"])
            model.customerSearchText = "chargeback"
            XCTAssertEqual(model.filteredCustomers.map(\.id), [b])
        }
    }

    @MainActor
    func testLockForgetsCustomers() throws {
        try withModel { model, _, _ in
            model.addCustomer()
            model.customerSearchText = "x"
            model.lock()
            XCTAssertNil(model.customerLedger)
            XCTAssertNil(model.selectedCustomerID)
            XCTAssertEqual(model.customerSearchText, "")
            XCTAssertEqual(model.customerCount, 0)
        }
    }
}

extension CustomerLedgerModelTests {
    /// ⌘V with a screenshot on the pasteboard attaches it; copied text is left to the text field.
    @MainActor
    func testPastedScreenshotAttachesAndTextDoesNot() throws {
        try withModel { model, store, key in
            model.addCustomer()
            let id = try XCTUnwrap(model.selectedCustomerID)
            let pasteboard = NSPasteboard(name: NSPasteboard.Name("vault-ledger-test-\(UUID().uuidString)"))
            defer { pasteboard.releaseGlobally() }

            pasteboard.clearContents()
            pasteboard.setString("just a note", forType: .string)
            XCTAssertFalse(model.pasteCustomerFiles(from: pasteboard, to: id))
            XCTAssertEqual(model.customer(id)?.attachments.count, 0)

            let image = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: 4, pixelsHigh: 4, bitsPerSample: 8,
                                         samplesPerPixel: 4, hasAlpha: true, isPlanar: false,
                                         colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0)!
            let png = try XCTUnwrap(image.representation(using: .png, properties: [:]))
            pasteboard.clearContents()
            pasteboard.setData(png, forType: .png)
            XCTAssertTrue(model.pasteCustomerFiles(from: pasteboard, to: id))

            let files = try XCTUnwrap(model.customer(id)?.attachments)
            XCTAssertEqual(files.count, 1)
            XCTAssertTrue(files[0].filename.hasPrefix("Pasted image "))
            XCTAssertEqual(try store.loadCustomerFile(id: files[0].id, key: key), png)
            XCTAssertEqual(try store.loadCustomers(key: key).customers.first?.attachments.map(\.id), [files[0].id])
        }
    }

}

extension CustomerLedgerModelTests {
    @MainActor
    func testLinkingACustomerShowsOnBothAndRemovingTheAltTakesABackup() throws {
        try withModel { model, store, key in
            model.addCustomer()
            let main = try XCTUnwrap(model.selectedCustomerID)
            model.customerBinding(main, \.name, default: "").wrappedValue = "Main"
            model.customerBinding(main, \.steam, default: "").wrappedValue = "76561198000000001"
            model.addCustomer()
            let alt = try XCTUnwrap(model.selectedCustomerID)
            model.customerBinding(alt, \.name, default: "").wrappedValue = "Alt"
            model.customerBinding(alt, \.steam, default: "").wrappedValue = "[U:1:22202]"

            XCTAssertEqual(model.linkableCustomers(for: main).map(\.name), ["Alt"])
            model.linkCustomer(alt, to: main)
            XCTAssertEqual(model.customer(main)?.alts.map(\.note), ["Alt"])
            XCTAssertEqual(model.linkedCustomers(of: main).map(\.name), ["Alt"])
            XCTAssertEqual(model.linkedCustomers(of: alt).map(\.name), ["Main"])
            XCTAssertEqual(model.linkableCustomers(for: main), [])
            XCTAssertEqual(try store.loadCustomers(key: key).customers.first { $0.id == main }?.alts.map(\.steam), ["[U:1:22202]"])

            model.customerSearchText = "STEAM_0:0:11101"
            XCTAssertEqual(Set(model.filteredCustomers.map(\.name)), ["Main", "Alt"])
            model.customerSearchText = "Main"
            model.openCustomer(alt)
            XCTAssertEqual(model.selectedCustomerID, alt)
            XCTAssertEqual(model.customerSearchText, "", "jumping to a customer the search hides clears it")

            let added = try XCTUnwrap(model.addCustomerAlt(to: alt))
            XCTAssertEqual(model.customer(alt)?.alts.map(\.id), [added])
            let backups = { (try? FileManager.default.contentsOfDirectory(atPath: store.backupsDirectory.path))?
                .filter { $0.hasPrefix("customers-") }.count ?? 0 }
            let before = backups()
            model.removeCustomerAlt(added, from: alt)
            XCTAssertEqual(model.customer(alt)?.alts, [])
            XCTAssertEqual(backups(), before + 1, "removing an alt takes a backup first")
        }
    }
}
