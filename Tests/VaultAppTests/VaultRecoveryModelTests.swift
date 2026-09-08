import XCTest
import CryptoKit
import SwiftUI
@testable import VaultCore
@testable import VaultApp

final class VaultRecoveryModelTests: XCTestCase {
    @MainActor private final class Fixture {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("vault-recovery-model-\(UUID())")
        var store: VaultStore { VaultStore(directory: root.appendingPathComponent("Store")) }
        var savedKey: SymmetricKey? = SymmetricKey(size: .bits256)
        var creates = 0, deletes = 0, authentications = 0
        var keys: VaultRecoveryKeys {
            VaultRecoveryKeys(load: { self.savedKey.map { ($0, .loginKeychain) } }, create: {
                self.creates += 1; self.savedKey = SymmetricKey(size: .bits256)
                return (self.savedKey!, .loginKeychain)
            }, delete: { self.deletes += 1; self.savedKey = nil })
        }
        func seed() throws {
            try store.save(VaultDocument(accounts: [Account(displayName: "Old", login: "old")]), key: savedKey!)
        }
        func model(authenticated: Bool, preflight: @escaping () throws -> Void = {}) -> VaultModel {
            VaultModel(store: store, key: nil, document: nil, accountsDirectory: root.appendingPathComponent("Inbox"),
                       authenticate: { _ in self.authentications += 1; return authenticated },
                       recoveryKeys: keys, recoveryPreflight: preflight)
        }
        func archive() throws -> ArchiveRestore {
            try ArchiveRestore(bundle: ExportBundle(exportedAt: Date(), accounts: [ExportedAccount(
                displayName: "Recovered", login: "recovered", password: "saved", steamID: nil, group: nil,
                archived: false, fields: [], notes: "", maFileJSON: nil, attachments: [])]))
        }
        deinit { try? FileManager.default.removeItem(at: root) }
    }

    @MainActor func testTypedConfirmationIsRequiredBeforeAuthenticationOrMutation() async throws {
        let f = Fixture(); try f.seed()
        let model = f.model(authenticated: true)
        let before = try Data(contentsOf: f.store.documentURL)
        for word in ["", "reset", "RESTORE"] {
            do { _ = try await model.performRecovery(archive: nil, confirmation: word); XCTFail("Reset was allowed") }
            catch { XCTAssertEqual(error as? VaultRecoveryError, .confirmationRequired) }
        }
        XCTAssertEqual(f.authentications, 0); XCTAssertEqual(f.deletes, 0)
        XCTAssertEqual(try Data(contentsOf: f.store.documentURL), before)
    }

    @MainActor func testAuthenticationCancellationCannotRestoreOrReset() async throws {
        let f = Fixture(); try f.seed()
        let model = f.model(authenticated: false)
        let before = try Data(contentsOf: f.store.documentURL)
        for archive in [nil, try f.archive()] {
            do { _ = try await model.performRecovery(archive: archive, confirmation: archive == nil ? "RESET" : "RESTORE"); XCTFail("Allowed") }
            catch { XCTAssertEqual(error as? VaultRecoveryError, .authenticationRequired) }
        }
        XCTAssertEqual(f.deletes, 0); XCTAssertEqual(f.creates, 0)
        XCTAssertEqual(try Data(contentsOf: f.store.documentURL), before)
        XCTAssertFalse(model.recoveryBusy)
    }

    @MainActor func testSuccessfulRestoreLeavesModelLockedAndDoesNotDeleteKey() async throws {
        let f = Fixture(); try f.seed()
        let model = f.model(authenticated: true)
        _ = try await model.performRecovery(archive: f.archive(), confirmation: "RESTORE")
        XCTAssertEqual(f.authentications, 1); XCTAssertEqual(f.deletes, 0)
        XCTAssertFalse(model.unlocked); XCTAssertNil(model.key); XCTAssertNil(model.document)
        XCTAssertTrue(model.statusMessage?.contains("Restored 1") == true)
        XCTAssertEqual(try f.store.load(key: f.savedKey!).accounts.first?.login, "recovered")
    }

    @MainActor func testSuccessfulResetRequiresFreshAuthenticationEachTime() async throws {
        let f = Fixture(); try f.seed()
        let model = f.model(authenticated: true)
        _ = try await model.performRecovery(archive: nil, confirmation: "RESET")
        _ = try await model.performRecovery(archive: nil, confirmation: "RESET")
        XCTAssertEqual(f.authentications, 2); XCTAssertEqual(f.deletes, 2); XCTAssertEqual(f.creates, 2)
        XCTAssertFalse(model.unlocked)
        XCTAssertTrue(try f.store.load(key: f.savedKey!).accounts.isEmpty)
    }

    @MainActor func testBusyBrowserPreventsFilesystemAndKeychainChanges() async throws {
        let f = Fixture(); try f.seed()
        let before = try Data(contentsOf: f.store.documentURL)
        let model = f.model(authenticated: true, preflight: { throw VaultRecoveryError.busy })
        do { _ = try await model.performRecovery(archive: nil, confirmation: "RESET"); XCTFail("Allowed") }
        catch { XCTAssertEqual(error as? VaultRecoveryError, .busy) }
        XCTAssertEqual(f.deletes, 0)
        XCTAssertEqual(try Data(contentsOf: f.store.documentURL), before)
    }

    @MainActor func testLockDuringAuthenticationInvalidatesRecovery() async throws {
        let f = Fixture(); try f.seed()
        var model: VaultModel!
        model = VaultModel(store: f.store, key: nil, document: nil, accountsDirectory: f.root.appendingPathComponent("Inbox"),
                           authenticate: { _ in model.lock(); return true }, recoveryKeys: f.keys)
        do { _ = try await model.performRecovery(archive: nil, confirmation: "RESET"); XCTFail("Allowed") }
        catch { XCTAssertEqual(error as? VaultRecoveryError, .authenticationRequired) }
        XCTAssertEqual(f.deletes, 0)
    }

    @MainActor func testIsolatedTestModelHasNoProductionRecoveryKeys() {
        let f = Fixture()
        let model = VaultModel(store: f.store, key: nil, document: nil, accountsDirectory: f.root.appendingPathComponent("Inbox"))
        XCTAssertFalse(model.recoveryAvailable)
        model.beginRecovery()
        XCTAssertFalse(model.showingRecovery)
    }

    @MainActor func testRecoveryDialogSnapshots() async throws {
        guard let destination = ProcessInfo.processInfo.environment["VAULT_RECOVERY_SNAPSHOT_DIR"] else { return }
        try FileManager.default.createDirectory(atPath: destination, withIntermediateDirectories: true)
        let f = Fixture(), model = Fixture().model(authenticated: false)
        let states: [(String, AnyView)] = [
            ("locked", AnyView(LockedView().frame(width: 300, height: 460))),
            ("archive", AnyView(VaultRecoverySheet())),
            ("archive-ready", AnyView(VaultRecoverySheet(archive: try f.archive()))),
            ("reset", AnyView(VaultRecoverySheet(initialReset: true)))
        ]
        for (name, view) in states {
            let hosting = NSHostingView(rootView: view.environmentObject(model).environment(\.colorScheme, .dark)
                .background(Color(nsColor: .windowBackgroundColor)))
            let window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 554, height: 700), styleMask: [.borderless], backing: .buffered, defer: false)
            window.isReleasedWhenClosed = false; window.appearance = NSAppearance(named: .darkAqua)
            window.contentView = hosting; window.orderFront(nil)
            try await Task.sleep(for: .milliseconds(150))
            hosting.layoutSubtreeIfNeeded()
            window.setContentSize(hosting.fittingSize)
            hosting.layoutSubtreeIfNeeded()
            let bitmap = try XCTUnwrap(hosting.bitmapImageRepForCachingDisplay(in: hosting.bounds))
            hosting.cacheDisplay(in: hosting.bounds, to: bitmap)
            try XCTUnwrap(bitmap.representation(using: .png, properties: [:]))
                .write(to: URL(fileURLWithPath: destination).appendingPathComponent(name + ".png"))
            window.close()
        }
    }
}
