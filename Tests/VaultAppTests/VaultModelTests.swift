import XCTest
import CryptoKit
import AppKit
@testable import VaultCore
@testable import VaultApp

final class VaultModelTests: XCTestCase {
    @MainActor
    func testFailedInstalledReadbackKeepsModelAndDiskOnPreviousVersion() throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("vault-model-readback-\(UUID())")
        defer { try? FileManager.default.removeItem(at: root) }
        var store = VaultStore(directory: root)
        let key = SymmetricKey(size: .bits256)
        let account = Account(displayName: "Fixture", login: "fixture", password: "original")
        let document = VaultDocument(accounts: [account])
        try store.save(document, key: key)
        let original = try Data(contentsOf: store.documentURL)
        let target = store.documentURL
        store.fileWriter.read = { url in url == target ? Data() : try Data(contentsOf: url) }
        let model = VaultModel(store: store, key: key, document: document, accountsDirectory: root.appendingPathComponent("inbox"))
        var proposed = document
        proposed.accounts[0].password = "unsaved change"
        XCTAssertFalse(model.persist(proposed))
        XCTAssertEqual(model.accounts[0].password, "original")
        XCTAssertEqual(model.errorMessage, VaultStoreError.writeVerificationFailed.localizedDescription)
        XCTAssertEqual(try Data(contentsOf: target), original)
        XCTAssertEqual(try store.load(key: key).accounts[0].password, "original")
    }

    @MainActor
    func testFilteredAccountsFollowSortPreference() throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("vault-model-sort-\(UUID())")
        defer { try? FileManager.default.removeItem(at: root) }
        let older = Account(displayName: "Alpha", login: "alpha", createdAt: Date(timeIntervalSince1970: 1_000))
        let newer = Account(displayName: "Zulu", login: "zulu", createdAt: Date(timeIntervalSince1970: 2_000))
        let document = VaultDocument(accounts: [older, newer])
        func names(_ sort: VaultPreferences.AccountSort) -> [String] {
            var preferences = VaultPreferences(); preferences.accountSort = sort
            let model = VaultModel(store: VaultStore(directory: root), key: SymmetricKey(size: .bits256), document: document,
                                   accountsDirectory: root.appendingPathComponent("inbox"), preferences: preferences)
            return model.filteredAccounts.map(\.displayName)
        }
        XCTAssertEqual(names(.name), ["Alpha", "Zulu"])
        XCTAssertEqual(names(.newest), ["Zulu", "Alpha"])
        XCTAssertEqual(names(.oldest), ["Alpha", "Zulu"])
    }

    @MainActor
    func testListFiltersKeepAListedSelectionAndSurviveGroupRemoval() throws {
        let runners = VaultCore.Group(name: "Runners", colorHex: "#1F3A5F")
        let spare = VaultCore.Group(name: "Spare", colorHex: "#8E8E93")
        let alpha = Account(displayName: "Alpha", login: "alpha", groupID: runners.id)
        let bravo = Account(displayName: "Bravo", login: "bravo")
        let old = Account(displayName: "Old", login: "old", groupID: runners.id, archived: true)
        try withModel(groups: [runners, spare], accounts: [alpha, bravo, old]) { model, _, _ in
            XCTAssertEqual(model.accountCount(inGroup: nil), 2)
            XCTAssertEqual(model.accountCount(inGroup: runners.id), 1)
            XCTAssertEqual(model.accountCount(inGroup: spare.id), 0)
            XCTAssertEqual(model.archivedCount, 1)

            model.selectedID = bravo.id
            model.showList(.group(nil))
            XCTAssertEqual(model.selectedID, bravo.id, "a still-listed selection stays")
            model.showList(.group(runners.id))
            XCTAssertEqual(model.listFilter, .group(runners.id))
            XCTAssertEqual(model.selectedID, alpha.id, "Bravo isn't a Runner, so the first Runner is picked")
            model.showList(.group(nil))
            XCTAssertEqual(model.selectedID, alpha.id)

            model.showList(.archived)
            XCTAssertEqual(model.listFilter, .archived)
            XCTAssertNil(model.filterGroupID)
            XCTAssertEqual(model.selectedID, old.id)

            model.showList(.group(spare.id))
            XCTAssertNil(model.selectedID, "an empty group selects nothing")
            model.updateGroups([runners])
            XCTAssertEqual(model.listFilter, .group(nil), "removing the shown group falls back to All")
            XCTAssertEqual(model.selectedID, model.filteredAccounts.first?.id)
            XCTAssertNotNil(model.selectedID)

            model.showList(.deleted)
            XCTAssertEqual(model.listFilter, .deleted)
            XCTAssertNil(model.selectedID)
        }
    }

    @MainActor
    func testSidebarSectionsFollowGroupOrderAndFoldWithoutHidingAccounts() throws {
        let runners = VaultCore.Group(name: "Runners", colorHex: "#1F3A5F")
        let main = VaultCore.Group(name: "Main", colorHex: "#5E5CE6")
        let empty = VaultCore.Group(name: "Empty", colorHex: "#34C759")
        let zed = Account(displayName: "Zed", login: "zed", groupID: runners.id)
        let ann = Account(displayName: "Ann", login: "ann", groupID: runners.id)
        let mia = Account(displayName: "Mia", login: "mia", groupID: main.id)
        let loose = Account(displayName: "Loose", login: "loose")
        let orphan = Account(displayName: "Orphan", login: "orphan", groupID: UUID())
        let gone = Account(displayName: "Gone", login: "gone", groupID: runners.id, archived: true)
        try withModel(groups: [runners, main, empty], accounts: [loose, mia, zed, orphan, ann, gone]) { model, _, _ in
            defer { UserDefaults.standard.removeObject(forKey: "VaultPreferences") }
            XCTAssertEqual(model.accountSections.map(\.title), ["Runners", "Main", "Ungrouped"], "empty groups are hidden, ungrouped comes last")
            XCTAssertEqual(model.accountSections[0].accounts.map(\.displayName), ["Ann", "Zed"])
            XCTAssertEqual(model.accountSections[2].accounts.map(\.displayName), ["Loose", "Orphan"], "an unknown group counts as ungrouped")
            XCTAssertEqual(model.filteredAccounts.map(\.displayName), ["Ann", "Zed", "Mia", "Loose", "Orphan"], "list order matches the sections")
            XCTAssertTrue(model.showsSectionHeaders)

            let runnersSection = model.accountSections[0]
            model.toggleSection(runnersSection.id)
            XCTAssertTrue(model.isCollapsed(runnersSection))
            XCTAssertEqual(model.filteredAccounts.count, 5, "folded accounts stay listed, so selection and empty state hold")
            model.selectedID = zed.id
            model.keepSelectionListed()
            XCTAssertEqual(model.selectedID, zed.id)

            model.searchText = "zed"
            XCTAssertFalse(model.isCollapsed(runnersSection), "a search shows every match")
            model.toggleSection(runnersSection.id)
            model.setAllSectionsCollapsed(false)
            model.searchText = ""
            XCTAssertTrue(model.isCollapsed(runnersSection), "folding is inert while searching")

            model.setAllSectionsCollapsed(true)
            XCTAssertTrue(model.allSectionsCollapsed)
            XCTAssertTrue(model.preferences.collapsedSections.contains(empty.id.uuidString), "groups that are empty now stay folded too")
            model.setAllSectionsCollapsed(false)
            XCTAssertTrue(model.preferences.collapsedSections.isEmpty)

            model.toggleSection(empty.id.uuidString)
            model.updateGroups([runners, main])
            model.toggleSection(main.id.uuidString)
            XCTAssertEqual(model.preferences.collapsedSections, [main.id.uuidString], "removed groups are pruned on the next fold")

            model.showList(.archived)
            XCTAssertTrue(model.accountSections.isEmpty)
            XCTAssertEqual(model.filteredAccounts.map(\.displayName), ["Gone"])
        }
        try withModel(groups: [], accounts: [Account(displayName: "Solo", login: "solo")]) { model, _, _ in
            XCTAssertFalse(model.showsSectionHeaders, "no groups in use means a plain list")
        }
    }

    @MainActor
    func testTradeHoldStartSurvivesEditorSavesAndRefreshesTheList() throws {
        let secret = "AAECAwQFBgcICQoLDA0ODxAREhM="
        let guarded = Account(displayName: "Alpha", login: "alpha", guardSecrets: GuardSecrets(sharedSecret: secret, identitySecret: secret))
        let plain = Account(displayName: "Bravo", login: "bravo")
        try withModel(accounts: [guarded, plain]) { model, _, _ in
            XCTAssertTrue(model.tradeHoldStarts.isEmpty)
            model.startTradeHold(for: plain.id)
            XCTAssertNil(model.accounts.first { $0.id == plain.id }?.guardAddedAt)
            model.startTradeHold(for: guarded.id)
            let start = try XCTUnwrap(model.accounts.first { $0.id == guarded.id }?.guardAddedAt)
            XCTAssertEqual(model.tradeHoldStarts[guarded.id], start)
            // An editor holding the older copy must not wipe the stamp.
            var stale = guarded; stale.notes = "edited"
            model.update(stale)
            XCTAssertEqual(model.accounts.first { $0.id == guarded.id }?.notes, "edited")
            XCTAssertEqual(model.accounts.first { $0.id == guarded.id }?.guardAddedAt, start)
        }
    }

    @MainActor
    func testArchivedAccountsAreReadOnlyUntilRestored() throws {
        let runners = VaultCore.Group(name: "Runners", colorHex: "#1F3A5F")
        let secret = "AAECAwQFBgcICQoLDA0ODxAREhM="
        let alpha = Account(displayName: "Alpha", login: "alpha", guardSecrets: GuardSecrets(sharedSecret: secret, identitySecret: secret), groupID: runners.id)
        let bravo = Account(displayName: "Bravo", login: "bravo")
        try withModel(groups: [runners], accounts: [alpha, bravo]) { model, _, _ in
            model.showList(.group(runners.id))
            model.selectedID = alpha.id
            model.setArchived(alpha.id, true)
            XCTAssertTrue(model.isArchived(alpha.id))
            XCTAssertNotEqual(model.selectedID, alpha.id, "the archived account leaves the live list, like a deleted one")
            XCTAssertEqual(model.accountCount(inGroup: nil), 1)

            model.showList(.archived)
            XCTAssertEqual(model.selectedID, alpha.id)
            model.copy(alpha)
            XCTAssertEqual(model.selectedID, alpha.id, "clicking an archived row still selects it")
            XCTAssertNil(model.copiedID, "but never copies its code")
            model.startTradeHold(for: alpha.id)
            XCTAssertNil(model.accounts.first { $0.id == alpha.id }?.guardAddedAt)
            model.signIn(alpha)
            XCTAssertFalse(model.signingIn.contains(alpha.id))

            model.setArchived(alpha.id, false)
            XCTAssertFalse(model.isArchived(alpha.id))
            XCTAssertEqual(model.listFilter, .group(nil), "restore lands in All accounts")
            XCTAssertEqual(model.selectedID, alpha.id)
            XCTAssertEqual(model.accounts.first { $0.id == alpha.id }?.guardSecrets, alpha.guardSecrets, "nothing is lost")
        }
    }

    @MainActor
    func testDraggingAnAccountSetsCustomOrderAndMovesItIntoTheDropGroup() throws {
        let runners = VaultCore.Group(name: "Runners", colorHex: "#1F3A5F", grantsEngineAccess: true)
        let main = VaultCore.Group(name: "Main", colorHex: "#5E5CE6")
        let charlie = Account(displayName: "Charlie", login: "charlie", groupID: main.id)
        let alpha = Account(displayName: "Alpha", login: "alpha", groupID: main.id)
        let bravo = Account(displayName: "Bravo", login: "bravo", groupID: main.id)
        let zed = Account(displayName: "Zed", login: "zed", groupID: runners.id)
        let loose = Account(displayName: "Loose", login: "loose")
        try withModel(groups: [runners, main], accounts: [charlie, alpha, bravo, zed, loose]) { model, _, _ in
            model.preferences.accountSort = .name
            let names = { model.accountSections.map { $0.accounts.map(\.displayName) } }
            XCTAssertEqual(names(), [["Zed"], ["Alpha", "Bravo", "Charlie"], ["Loose"]])

            // Within a group: the on-screen order is kept and only Charlie moves.
            model.moveAccount(charlie.id, to: .account(alpha.id, after: false))
            XCTAssertEqual(model.preferences.accountSort, .custom)
            XCTAssertEqual(names(), [["Zed"], ["Charlie", "Alpha", "Bravo"], ["Loose"]])
            XCTAssertTrue(model.history?.entries.isEmpty ?? false, "reordering alone writes no history")

            // Onto another group's row: joins that group, recorded in history.
            model.moveAccount(bravo.id, to: .account(zed.id, after: true))
            XCTAssertEqual(names(), [["Zed", "Bravo"], ["Charlie", "Alpha"], ["Loose"]])
            XCTAssertEqual(model.accounts.first { $0.id == bravo.id }?.groupID, runners.id)
            XCTAssertEqual(model.history?.entries.map(\.accountID), [bravo.id])

            // Onto a header: top of that group. Ungrouped clears the group.
            model.moveAccount(loose.id, to: .section(main.id))
            XCTAssertEqual(names(), [["Zed", "Bravo"], ["Loose", "Charlie", "Alpha"]])
            model.moveAccount(alpha.id, to: .section(nil))
            XCTAssertEqual(names(), [["Zed", "Bravo"], ["Loose", "Charlie"], ["Alpha"]])
            XCTAssertNil(model.accounts.first { $0.id == alpha.id }?.groupID)

            // The order lives in the vault itself, so it survives a restart and reaches other sort choices unharmed.
            XCTAssertEqual(model.document?.accounts.map(\.displayName), ["Loose", "Charlie", "Zed", "Bravo", "Alpha"])

            // No reordering while a search shows part of the list.
            model.searchText = "a"
            model.moveAccount(alpha.id, to: .section(main.id))
            XCTAssertNil(model.accounts.first { $0.id == alpha.id }?.groupID)
        }
    }

    @MainActor
    func testDraggingGroupsReordersThemAndUngroupedStaysLast() throws {
        let a = VaultCore.Group(name: "A", colorHex: "#111111")
        let b = VaultCore.Group(name: "B", colorHex: "#222222")
        let c = VaultCore.Group(name: "C", colorHex: "#333333")
        try withModel(groups: [a, b, c], accounts: [Account(displayName: "One", login: "one", groupID: a.id)]) { model, _, _ in
            model.moveGroup(c.id, to: a.id, after: false)
            XCTAssertEqual(model.groups.map(\.name), ["C", "A", "B"])
            model.moveGroup(c.id, to: b.id, after: true)
            XCTAssertEqual(model.groups.map(\.name), ["A", "B", "C"])
            model.moveGroup(a.id, to: nil, after: false)
            XCTAssertEqual(model.groups.map(\.name), ["B", "C", "A"])
            model.moveGroup(a.id, to: a.id, after: true)
            XCTAssertEqual(model.groups.map(\.name), ["B", "C", "A"])
            XCTAssertTrue(model.history?.entries.isEmpty ?? false)
        }
    }

    @MainActor
    func testGroupLogoIsSavedAndOldGroupsDecodeWithoutOne() throws {
        let main = VaultCore.Group(name: "Main", colorHex: "#5E5CE6")
        try withModel(groups: [main], accounts: []) { model, _, _ in
            model.setGroupLogo(main.id, svg: GroupLogo.clover)
            XCTAssertEqual(model.groups.first?.logoSVG, GroupLogo.clover)
            XCTAssertNotNil(NSImage(data: Data(GroupLogo.clover.utf8)), "the built-in logo renders")
            model.setGroupLogo(main.id, svg: nil)
            XCTAssertNil(model.groups.first?.logoSVG)
        }
        let old = ##"{"id":"6F1C2C0E-9B53-4C3B-9B0B-2D6C7E1F0A11","name":"Main","colorHex":"#5E5CE6","grantsEngineAccess":false}"##
        let decoded = try JSONDecoder().decode(VaultCore.Group.self, from: Data(old.utf8))
        XCTAssertNil(decoded.logoSVG)
        XCTAssertThrowsError(try GroupLogo.markup(from: Data("hello".utf8)))
        XCTAssertThrowsError(try GroupLogo.markup(from: Data(count: GroupLogo.maxBytes + 1)))
        XCTAssertEqual(try GroupLogo.markup(from: Data(" <svg/> ".utf8)), "<svg/>")
    }

    @MainActor
    private func withModel(groups: [VaultCore.Group] = VaultCore.Group.defaults, accounts: [Account],
                           _ body: (VaultModel, URL, SymmetricKey) throws -> Void) throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("vault-model-test-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: root) }
        let key = SymmetricKey(size: .bits256)
        let store = VaultStore(directory: root.appendingPathComponent("store"))
        let document = VaultDocument(groups: groups, accounts: accounts)
        try store.save(document, key: key)
        let model = VaultModel(store: store, key: key, document: document, accountsDirectory: root.appendingPathComponent("inbox"))
        try body(model, root, key)
    }

    private func file(_ name: String, data: Data, in root: URL) throws -> URL {
        let url = root.appendingPathComponent(name)
        try data.write(to: url)
        return url
    }

    private func maFile(login: String, shared: String = "AAECAwQFBgcICQoLDA0ODxAREhM=") -> Data {
        Data("""
        {"account_name":"\(login)","shared_secret":"\(shared)","identity_secret":"yMfGxcTDwsHAv769vLu6ubi3trU=","Session":{"SteamID":"76561198000000001"}}
        """.utf8)
    }

    @MainActor
    func testWrongLoginMaFileStaysInFolderAndNamesItsOwner() throws {
        let alice = Account(displayName: "Alice", login: "alice")
        let bob = Account(displayName: "Bob", login: "bob")
        try withModel(accounts: [alice, bob]) { model, root, _ in
            let url = try file("bob.maFile", data: maFile(login: "bob"), in: root)
            model.absorb(files: [url], folderName: "alice", into: alice)
            XCTAssertEqual(model.accounts, [alice, bob])
            XCTAssertTrue(FileManager.default.fileExists(atPath: url.path))
            XCTAssertTrue(model.failedFolderFiles.contains(url.path))
            XCTAssertTrue(model.statusMessage?.contains("it belongs to bob") == true)
            XCTAssertTrue(model.statusMessage?.contains("Bob's folder") == true)
        }
    }

    @MainActor
    func testMatchingLoginIgnoresCase() throws {
        let alice = Account(displayName: "Alice", login: "Alice")
        try withModel(accounts: [alice]) { model, root, key in
            let url = try file("alice.maFile", data: maFile(login: "alice"), in: root)
            model.absorb(files: [url], folderName: "Alice", into: alice)
            XCTAssertFalse(FileManager.default.fileExists(atPath: url.path))
            let saved = try model.store.load(key: key).accounts[0]
            XCTAssertEqual(saved.id, alice.id)
            XCTAssertEqual(saved.login, "Alice")
            XCTAssertNotNil(saved.guardSecrets)
        }
    }

    @MainActor
    func testSecondGuardFileIsKept() throws {
        let alice = Account(displayName: "Alice", login: "alice", steamID: "76561198000000001",
                            guardSecrets: GuardSecrets(sharedSecret: "old", identitySecret: "old"))
        try withModel(accounts: [alice]) { model, root, _ in
            let url = try file("alice.maFile", data: maFile(login: "alice"), in: root)
            model.absorb(files: [url], folderName: "alice", into: alice)
            XCTAssertTrue(FileManager.default.fileExists(atPath: url.path))
            XCTAssertEqual(model.accounts, [alice])
            XCTAssertTrue(model.statusMessage?.contains("already have those values") == true)
        }
    }

    @MainActor
    func testNewFolderUsesParsedLoginAndRejectsAnotherLogin() throws {
        try withModel(accounts: []) { model, root, _ in
            let alice = try file("alice.maFile", data: maFile(login: "alice"), in: root)
            let bob = try file("bob.txt", data: Data("Login: bob\nPassword: b".utf8), in: root)
            model.absorb(files: [alice, bob], folderName: "Nickname", into: nil)
            XCTAssertEqual(model.accounts.count, 1)
            XCTAssertEqual(model.accounts[0].login, "alice")
            XCTAssertEqual(model.accounts[0].displayName, "Nickname")
            XCTAssertTrue(model.accounts[0].password.isEmpty)
            XCTAssertFalse(FileManager.default.fileExists(atPath: alice.path))
            XCTAssertTrue(FileManager.default.fileExists(atPath: bob.path))
        }
    }

    @MainActor
    func testDuplicateAddAndRenameAreRejectedIncludingArchivedAccounts() throws {
        let alice = Account(displayName: "Alice", login: "alice", archived: true)
        let bob = Account(displayName: "Bob", login: "bob")
        try withModel(accounts: [alice, bob]) { model, _, key in
            XCTAssertFalse(model.add(Account(displayName: "Another Alice", login: "ALICE")))
            XCTAssertTrue(model.errorMessage?.contains("already exists (Alice)") == true)
            var renamed = bob
            renamed.login = "Alice"
            model.update(renamed)
            XCTAssertEqual(model.accounts, [alice, bob])
            XCTAssertEqual(try model.store.load(key: key).accounts.map(\.login), ["alice", "bob"])
        }
    }

    @MainActor
    func testLoginConflictIgnoresCaseEmptyLoginsAndOwnID() throws {
        let alice = Account(displayName: "Alice", login: "alice")
        let blank = Account(displayName: "Blank", login: "")
        try withModel(accounts: [alice, blank]) { model, _, _ in
            XCTAssertEqual(model.loginConflict("ALICE")?.id, alice.id)
            XCTAssertEqual(model.loginConflict(" alice ")?.id, alice.id)
            XCTAssertNil(model.loginConflict("Alice", excluding: alice.id))
            XCTAssertNil(model.loginConflict(""))
            XCTAssertNil(model.loginConflict("  "))
            XCTAssertTrue(model.add(Account(displayName: "Bob", login: "bob")))
            XCTAssertEqual(model.accounts.count, 3)
        }
    }

    @MainActor
    func testLegacyDuplicateWarningAppearsOnlyOnceAndDoesNotMergeAccounts() throws {
        let accounts = [Account(displayName: "First", login: "alice"), Account(displayName: "Second", login: "Alice")]
        try withModel(accounts: accounts) { model, root, _ in
            model.warnAboutDuplicateLogins()
            XCTAssertTrue(model.errorMessage?.contains("alice (First, Second)") == true)
            model.errorMessage = nil
            model.warnAboutDuplicateLogins()
            XCTAssertNil(model.errorMessage)
            let url = try file("alice.txt", data: Data("Login: alice\nPassword: x".utf8), in: root)
            let summary = model.importFiles(at: [url])
            XCTAssertEqual(summary.failed.count, 1)
            XCTAssertEqual(model.accounts, accounts)
            model.absorb(files: [url], folderName: "alice", into: accounts[0])
            XCTAssertEqual(model.accounts, accounts)
            XCTAssertTrue(FileManager.default.fileExists(atPath: url.path))
        }
    }

    @MainActor
    func testNewNicknameFolderCannotCreateDuplicateLogin() throws {
        let alice = Account(displayName: "Alice", login: "alice")
        try withModel(accounts: [alice]) { model, root, _ in
            let url = try file("alice.maFile", data: maFile(login: "alice"), in: root)
            model.absorb(files: [url], folderName: "Nickname", into: nil)
            XCTAssertEqual(model.accounts, [alice])
            XCTAssertTrue(FileManager.default.fileExists(atPath: url.path))
            XCTAssertTrue(model.statusMessage?.contains("already belongs to Alice") == true)
        }
    }

    @MainActor
    func testSelectedAccountRefreshesAfterImportAndUnchangedUpdateDoesNotSave() throws {
        let alice = Account(displayName: "Alice", login: "alice", updatedAt: Date(timeIntervalSince1970: 100))
        try withModel(accounts: [alice]) { model, root, key in
            model.selectedID = alice.id
            let tick = model.accountsChangedTick
            let url = try file("alice.txt", data: Data("Login: alice\nPassword: x\nPhone: 123".utf8), in: root)
            XCTAssertEqual(model.importFiles(at: [url]).updated, 1)
            let fresh = try XCTUnwrap(model.selected)
            XCTAssertEqual(fresh.password, "x")
            XCTAssertEqual(fresh.fields.first?.value, "123")
            XCTAssertGreaterThan(model.accountsChangedTick, tick)
            let afterImport = model.accountsChangedTick
            let stored = try Data(contentsOf: model.store.documentURL)
            var copy = fresh
            copy.updatedAt = .distantPast
            model.update(copy)
            XCTAssertEqual(model.selected?.updatedAt, fresh.updatedAt)
            XCTAssertEqual(model.accountsChangedTick, afterImport)
            XCTAssertEqual(try Data(contentsOf: model.store.documentURL), stored)
            copy.notes = "Typed after the editor reloaded"
            model.update(copy)
            XCTAssertEqual(try model.store.load(key: key).accounts[0].password, "x")
            XCTAssertEqual(model.selected?.fields, fresh.fields)
        }
    }

    @MainActor
    func testModelMutationsNotifyEditorsAndPreserveCurrentSession() throws {
        let alice = Account(displayName: "Alice", login: "alice")
        try withModel(accounts: [alice]) { model, root, _ in
            model.selectedID = alice.id
            var tick = model.accountsChangedTick
            let session = WebSession(steamID: "76561198000000001", accessToken: "access", refreshToken: "refresh")
            model.setSession(session, for: alice.id)
            XCTAssertGreaterThan(model.accountsChangedTick, tick)
            tick = model.accountsChangedTick
            model.update(alice) // a stale session alone must not trigger a save
            XCTAssertEqual(model.selected?.webSession, session)
            XCTAssertEqual(model.accountsChangedTick, tick)
            var archived = try XCTUnwrap(model.selected)
            archived.archived = true
            model.update(archived)
            XCTAssertGreaterThan(model.accountsChangedTick, tick)
            tick = model.accountsChangedTick
            model.updateGroups([])
            XCTAssertGreaterThan(model.accountsChangedTick, tick)
            tick = model.accountsChangedTick
            let url = try file("alice.txt", data: Data("Login: alice\nPhone: 123".utf8), in: root)
            model.absorb(files: [url], folderName: "alice", into: alice)
            XCTAssertGreaterThan(model.accountsChangedTick, tick)
            tick = model.accountsChangedTick
            XCTAssertEqual(model.importMaFileData([(name: "bob.maFile", data: maFile(login: "bob"))]).imported, 1)
            XCTAssertGreaterThan(model.accountsChangedTick, tick)
        }
    }

    @MainActor
    func testRenameRemovesEmptyOldFolder() throws {
        let alice = Account(displayName: "Alice", login: "alice")
        try withModel(accounts: [alice]) { model, _, key in
            let source = model.folder(for: alice)
            try FileManager.default.createDirectory(at: source, withIntermediateDirectories: true)
            var renamed = alice
            renamed.login = "newalice"
            model.update(renamed)
            XCTAssertFalse(FileManager.default.fileExists(atPath: source.path))
            XCTAssertEqual(try model.store.load(key: key).accounts[0].login, "newalice")
        }
    }

    @MainActor
    func testRenameMovesNonemptyFolderAndClearsSkippedPaths() throws {
        let alice = Account(displayName: "Alice", login: "alice")
        try withModel(accounts: [alice]) { model, _, _ in
            let source = model.folder(for: alice)
            try FileManager.default.createDirectory(at: source, withIntermediateDirectories: true)
            let payload = Data("keep these bytes".utf8)
            let url = try file("pending.txt", data: payload, in: source)
            model.failedFolderFiles.insert(url.path)
            var renamed = alice
            renamed.login = "newalice"
            model.update(renamed)
            XCTAssertFalse(FileManager.default.fileExists(atPath: source.path))
            XCTAssertEqual(try Data(contentsOf: model.folder(for: renamed).appendingPathComponent("pending.txt")), payload)
            XCTAssertFalse(model.failedFolderFiles.contains(url.path))
        }
    }

    @MainActor
    func testRenameDoesNotOverwriteAnExistingDestinationFolder() throws {
        let alice = Account(displayName: "Alice", login: "alice")
        try withModel(accounts: [alice]) { model, _, _ in
            var renamed = alice
            renamed.login = "newalice"
            for account in [alice, renamed] {
                try FileManager.default.createDirectory(at: model.folder(for: account), withIntermediateDirectories: true)
                try Data(account.login.utf8).write(to: model.folder(for: account).appendingPathComponent("pending.txt"))
            }
            model.update(renamed)
            for account in [alice, renamed] {
                XCTAssertEqual(try Data(contentsOf: model.folder(for: account).appendingPathComponent("pending.txt")), Data(account.login.utf8))
            }
            XCTAssertTrue(model.statusMessage?.contains("already exists") == true)
        }
    }

    @MainActor
    func testFolderMatchingUsesIdentifiersAndRejectsAmbiguousSanitizedNames() throws {
        let alice = Account(displayName: "Nickname", login: "alice", steamID: "76561198000000001")
        let blank = Account(displayName: "Another Nickname", login: "")
        let first = Account(displayName: "First", login: "a/b")
        let second = Account(displayName: "Second", login: "a:b")
        try withModel(accounts: [alice, blank, first, second]) { model, _, _ in
            XCTAssertTrue(model.accountsMatchingFolder("Nickname").isEmpty)
            XCTAssertTrue(model.accountsMatchingFolder("Another Nickname").isEmpty)
            XCTAssertEqual(model.accountsMatchingFolder("ALICE").map(\.id), [alice.id])
            XCTAssertEqual(model.accountsMatchingFolder("76561198000000001").map(\.id), [alice.id])
            XCTAssertEqual(model.accountsMatchingFolder(VaultModel.folderName(for: blank)).map(\.id), [blank.id])
            let source = model.folder(for: first)
            try FileManager.default.createDirectory(at: source, withIntermediateDirectories: true)
            let url = try file("wallet.txt", data: Data("wallet-code".utf8), in: source)
            try FileManager.default.setAttributes([.modificationDate: Date().addingTimeInterval(-10)], ofItemAtPath: url.path)
            model.scanAccountFolders()
            XCTAssertTrue(FileManager.default.fileExists(atPath: url.path))
            XCTAssertTrue(model.accounts.allSatisfy { $0.fields.isEmpty })
            XCTAssertTrue(model.statusMessage?.contains("multiple accounts match") == true)
            var renamed = first
            renamed.login = "newlogin"
            model.update(renamed)
            XCTAssertTrue(FileManager.default.fileExists(atPath: url.path))
        }
    }

    @MainActor
    func testFailedAddUpdateAndImportDoNotPublishUnsavedChanges() throws {
        let alice = Account(displayName: "Alice", login: "alice")
        try withModel(accounts: [alice]) { model, root, key in
            try Data("blocked".utf8).write(to: model.store.backupsDirectory)
            let tick = model.accountsChangedTick
            XCTAssertFalse(model.add(Account(displayName: "Bob", login: "bob")))
            var changed = alice
            changed.password = "new"
            model.update(changed)
            let url = try file("alice.txt", data: Data("Login: alice\nPassword: x".utf8), in: root)
            let summary = model.importFiles(at: [url])
            XCTAssertEqual(summary.imported, 0)
            XCTAssertEqual(summary.updated, 0)
            XCTAssertFalse(summary.failed.isEmpty)
            let sda = model.importMaFileData([(name: "bob.maFile", data: maFile(login: "bob"))])
            XCTAssertEqual(sda.imported, 0)
            XCTAssertFalse(sda.failed.isEmpty)
            XCTAssertEqual(model.accounts, [alice])
            XCTAssertEqual(model.accountsChangedTick, tick)
            XCTAssertEqual(try model.store.load(key: key).accounts[0].password, "")
            XCTAssertTrue(FileManager.default.fileExists(atPath: url.path))
        }
    }

    @MainActor
    func testSkippedImportsDoNotWriteOrRotateBackups() throws {
        let alice = Account(displayName: "Alice", login: "alice", password: "x")
        try withModel(accounts: [alice]) { model, root, _ in
            let original = try Data(contentsOf: model.store.documentURL)
            let url = try file("alice.txt", data: Data("Login: alice\nPassword: y".utf8), in: root)
            XCTAssertEqual(model.importFiles(at: [url]).skipped, 1)
            XCTAssertEqual(try Data(contentsOf: model.store.documentURL), original)
            XCTAssertFalse(FileManager.default.fileExists(atPath: model.store.backupsDirectory.path))
        }
    }

    @MainActor
    func testMultiAccountSheetImportsByLoginAndKeepsOriginalWhenSomeValuesAreSkipped() throws {
        let alice = Account(displayName: "Alice", login: "alice", password: "original")
        try withModel(accounts: [alice]) { model, root, key in
            let url = try file("accounts.txt", data: Data("Login: alice\nPassword: replacement\nLogin: bob\nPassword: b".utf8), in: root)
            model.absorb(files: [url], folderName: "alice", into: alice)
            XCTAssertTrue(FileManager.default.fileExists(atPath: url.path))
            XCTAssertTrue(model.failedFolderFiles.contains(url.path))
            XCTAssertEqual(model.accounts.first { $0.id == alice.id }?.password, "original")
            XCTAssertEqual(try model.store.load(key: key).accounts.first { $0.login == "bob" }?.password, "b")
            XCTAssertTrue(model.statusMessage?.contains("original kept") == true)
        }
    }

    @MainActor
    func testAttachmentSaveFailureKeepsFileAndDoesNotAddMetadata() throws {
        let alice = Account(displayName: "Alice", login: "alice")
        try withModel(accounts: [alice]) { model, root, _ in
            try Data("blocked".utf8).write(to: model.store.attachmentsDirectory)
            let data = Data([0, 1, 2, 3])
            let url = try file("image.png", data: data, in: root)
            model.absorb(files: [url], folderName: "alice", into: alice)
            XCTAssertEqual(try Data(contentsOf: url), data)
            XCTAssertEqual(model.accounts, [alice])
            XCTAssertTrue(model.statusMessage?.contains("could not save the attachment") == true)
        }
    }

    @MainActor
    func testAbsorbKeepsFileWhenNoValuesWereStored() throws {
        let alice = Account(displayName: "Alice", login: "alice", password: "x")
        try withModel(accounts: [alice]) { model, root, key in
            let url = try file("alice.txt", data: Data("Login: alice\nPassword: y".utf8), in: root)
            let status = model.absorb(files: [url], folderName: "alice", into: alice)
            XCTAssertTrue(FileManager.default.fileExists(atPath: url.path))
            XCTAssertTrue(model.failedFolderFiles.contains(url.path))
            XCTAssertTrue(status?.contains("alice.txt") == true)
            XCTAssertTrue(status?.contains("already have those values") == true)
            XCTAssertEqual(model.accounts, [alice])
            XCTAssertEqual(try model.store.load(key: key).accounts.first?.password, "x")
        }
    }

    @MainActor
    func testAbsorbConsumesOnlySavedFilesInTheBatch() throws {
        let alice = Account(displayName: "Alice", login: "alice", password: "x")
        try withModel(accounts: [alice]) { model, root, key in
            let skipped = try file("password.txt", data: Data("Login: alice\nPassword: y".utf8), in: root)
            let saved = try file("phone.txt", data: Data("Login: alice\nPhone: 123".utf8), in: root)
            model.absorb(files: [skipped, saved], folderName: "alice", into: alice)
            XCTAssertTrue(FileManager.default.fileExists(atPath: skipped.path))
            XCTAssertFalse(FileManager.default.fileExists(atPath: saved.path))
            XCTAssertEqual(try model.store.load(key: key).accounts[0].fields.first?.value, "123")
        }
    }

    @MainActor
    func testAbsorbKeepsPartiallyMergedFile() throws {
        let alice = Account(displayName: "Alice", login: "alice", password: "x")
        try withModel(accounts: [alice]) { model, root, _ in
            let url = try file("alice.txt", data: Data("Login: alice\nPassword: y\nPhone: 123".utf8), in: root)
            model.absorb(files: [url], folderName: "alice", into: alice)
            XCTAssertTrue(FileManager.default.fileExists(atPath: url.path))
            XCTAssertEqual(model.accounts[0].password, "x")
            XCTAssertEqual(model.accounts[0].fields.first?.value, "123")
        }
    }

    @MainActor
    func testAttachmentIsEncryptedBeforeOriginalIsRemoved() throws {
        let alice = Account(displayName: "Alice", login: "alice")
        try withModel(accounts: [alice]) { model, root, key in
            let data = Data([0, 1, 2, 3, 4])
            let url = try file("image.png", data: data, in: root)
            model.absorb(files: [url], folderName: "alice", into: alice)
            XCTAssertFalse(FileManager.default.fileExists(atPath: url.path))
            let attachment = try XCTUnwrap(try model.store.load(key: key).accounts[0].attachments.first)
            XCTAssertEqual(try model.store.loadAttachment(id: attachment.id, key: key), data)
            try data.write(to: url)
            model.absorb(files: [url], folderName: "alice", into: alice)
            XCTAssertTrue(FileManager.default.fileExists(atPath: url.path))
            XCTAssertEqual(model.accounts[0].attachments.count, 1)
        }
    }

    @MainActor
    func testFailedSaveKeepsSourceAndModelUnchanged() throws {
        let alice = Account(displayName: "Alice", login: "alice")
        try withModel(accounts: [alice]) { model, root, _ in
            let url = try file("alice.txt", data: Data("Login: alice\nPassword: x".utf8), in: root)
            try FileManager.default.removeItem(at: model.store.directory)
            try Data().write(to: model.store.directory) // deterministically prevent saving
            model.absorb(files: [url], folderName: "alice", into: alice)
            XCTAssertTrue(FileManager.default.fileExists(atPath: url.path))
            XCTAssertEqual(model.accounts, [alice])
            XCTAssertTrue(model.statusMessage?.contains("could not save the vault") == true)
        }
    }
}
