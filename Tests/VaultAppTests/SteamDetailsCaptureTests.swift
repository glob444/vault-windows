import XCTest
import CryptoKit
import SwiftUI
import VaultCore
@testable import VaultApp

final class SteamDetailsCaptureTests: XCTestCase {
    private let steamID = "76561198000000001"
    private let apiKey = "0123456789ABCDEF0123456789ABCDEF"
    private let apiPage = "https://steamcommunity.com/dev/apikey"

    @MainActor
    private func withModel(_ body: (VaultModel, SymmetricKey) throws -> Void) throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("vault-capture-test-\(UUID())")
        let key = SymmetricKey(size: .bits256), store = VaultStore(directory: root.appendingPathComponent("store"))
        var account = Account(displayName: "Example account", login: "example", steamID: steamID)
        account.steamDetailsOptions = SteamDetailsOptions(); account.steamDetailsOptions?.enabled = true
        let document = VaultDocument(accounts: [account])
        try store.save(document, key: key)
        let model = VaultModel(store: store, key: key, document: document, accountsDirectory: root.appendingPathComponent("inbox"))
        defer { model.flushAllHistory(); try? FileManager.default.removeItem(at: root) }
        try body(model, key)
    }

    @MainActor
    func testCaptureWithoutWebSessionEncryptsMasksAndRecordsHistory() throws {
        try withModel { model, key in
            let id = model.accounts[0].id
            var shownReceipts: [BrowserCaptureReceipt] = []
            model.browserReceiptDidCapture = { receipt, account in
                XCTAssertEqual(account.id, id)
                shownReceipts.append(receipt)
            }
            XCTAssertNil(model.accounts[0].webSession)
            let message = try model.captureSteamDetail(accountID: id, steamID: steamID, page: apiPage, detail: .apiKey, value: apiKey)
            XCTAssertTrue(message.message.contains("saved to Vault"))
            XCTAssertEqual(message.outcome, .saved)
            XCTAssertEqual(shownReceipts.first?.value, apiKey)
            XCTAssertEqual(shownReceipts.first?.outcome, .saved)
            let saved = try model.store.load(key: key).accounts[0]
            XCTAssertEqual(saved.fields.first?.value, apiKey)
            XCTAssertEqual(saved.fields.first?.kind, .secret)
            XCTAssertNotNil(saved.steamDetailsLastSavedAt)
            XCTAssertFalse(saved.steamDetailsSummary!.contains(apiKey))
            XCTAssertNil(try Data(contentsOf: model.store.documentURL).range(of: Data(apiKey.utf8)))
            XCTAssertEqual(model.history?.entries.count, 1)
            XCTAssertEqual(model.history?.entries.first?.before?.fields, [])
            XCTAssertFalse(model.history!.entries[0].summary.contains(apiKey))
            let ciphertext = try Data(contentsOf: model.store.documentURL)
            _ = try model.captureSteamDetail(accountID: id, steamID: steamID, page: apiPage, detail: .apiKey, value: apiKey)
            XCTAssertEqual(model.accounts[0].fields.count, 1)
            XCTAssertEqual(model.history?.entries.count, 1)
            XCTAssertEqual(try Data(contentsOf: model.store.documentURL), ciphertext)
        }
    }

    @MainActor
    func testExistingValuesPreservedUntilUpdateEnabledAndAliasesDoNotDuplicate() throws {
        try withModel { model, _ in
            var account = model.accounts[0]; account.fields = [Field(label: "API Key", value: "manual", kind: .secret)]
            model.update(account)
            let id = account.id
            let message = try model.captureSteamDetail(accountID: id, steamID: steamID, page: apiPage, detail: .apiKey, value: apiKey)
            XCTAssertTrue(message.message.contains("Kept your saved"))
            XCTAssertEqual(message.outcome, .kept)
            XCTAssertEqual(model.browserCaptureReceipts[id]?.first?.value, "manual")
            XCTAssertEqual(model.browserCaptureReceipts[id]?.first?.observedValue, apiKey)
            XCTAssertEqual(model.accounts[0].fields[0].value, "manual")
            var options = account.steamDetailsOptions!; options.updateExisting = true
            model.setSteamDetailsOptions(options, for: id)
            _ = try model.captureSteamDetail(accountID: id, steamID: steamID, page: apiPage, detail: .apiKey, value: apiKey)
            XCTAssertEqual(model.accounts[0].fields.count, 1)
            XCTAssertEqual(model.accounts[0].fields[0].value, apiKey)
            XCTAssertEqual(model.accounts[0].fields[0].id, account.fields[0].id)
            XCTAssertEqual(model.browserCaptureReceipts[id]?.first?.value, apiKey)
            XCTAssertNil(model.browserCaptureReceipts[id]?.first?.observedValue)
        }
    }

    @MainActor
    func testCaptureRejectsArchivedLockedAndOtherAccountsButNotTheOldOptOut() throws {
        try withModel { model, _ in
            let original = model.accounts[0], id = original.id
            @MainActor func capture(_ steamID: String) throws -> SteamDetailCaptureResult {
                try model.captureSteamDetail(accountID: id, steamID: steamID, page: apiPage, detail: .apiKey, value: apiKey)
            }
            XCTAssertThrowsError(try capture("76561198000000002"))
            // Autosave is always on: the old switch and per-detail choices,
            // still stored in older vaults, no longer stop a verified save.
            var edited = original; edited.steamDetailsOptions?.enabled = false; edited.steamDetailsOptions?.selected = [.tradeURL]
            model.update(edited)
            XCTAssertEqual(try capture(steamID).outcome, .saved)
            XCTAssertEqual(model.accounts[0].fields.map(\.value), [apiKey])
            edited = original; edited.steamDetailsOptions = nil; model.update(edited)
            XCTAssertEqual(try capture(steamID).outcome, .saved)
            edited = original; edited.archived = true; model.update(edited)
            XCTAssertThrowsError(try capture(steamID))
            model.update(original)
            model.lock()
            XCTAssertThrowsError(try capture(steamID))
        }
    }

    @MainActor
    func testFailedSaveDoesNotPublishSecretOrSuccess() throws {
        try withModel { model, key in
            let id = model.accounts[0].id
            model.browserReceiptDidCapture = { _, _ in XCTFail("A failed save must not show a save receipt") }
            try Data("blocked".utf8).write(to: model.store.backupsDirectory)
            XCTAssertThrowsError(try model.captureSteamDetail(accountID: id, steamID: steamID, page: apiPage, detail: .apiKey, value: apiKey))
            XCTAssertTrue(model.accounts[0].fields.isEmpty)
            XCTAssertTrue(try model.store.load(key: key).accounts[0].fields.isEmpty)
            XCTAssertNil(model.accounts[0].steamDetailsLastSavedAt)
            XCTAssertEqual(model.browserCaptureNotices[id]?.successful, false)
            XCTAssertTrue(model.browserCaptureNotices[id]?.message.contains("retry") == true)
            XCTAssertNil(model.browserCaptureReceipts[id])
        }
    }

    @MainActor
    func testNativeNoticesValidateIdentityAndDoNotReplaceSavedData() throws {
        try withModel { model, _ in
            let id = model.accounts[0].id
            XCTAssertThrowsError(try model.reportBrowserCaptureStatus(.ready, accountID: id, detail: .apiKey, observedSteamID: "76561198000000002"))
            try model.reportBrowserCaptureStatus(.wrongAccount, accountID: id, detail: .apiKey, observedSteamID: "76561198000000002")
            XCTAssertTrue(model.browserCaptureNotices[id]?.message.contains("different Steam account") == true)
            XCTAssertTrue(model.accounts[0].fields.isEmpty)
            try model.reportBrowserCaptureStatus(.ready, accountID: id, detail: .apiKey, observedSteamID: steamID)
            XCTAssertTrue(model.browserCaptureNotices[id]?.message.contains("connected") == true)
            _ = try model.captureSteamDetail(accountID: id, steamID: steamID, page: apiPage, detail: .apiKey, value: apiKey)
            XCTAssertEqual(model.browserCaptureNotices[id]?.successful, true)
            XCTAssertFalse(model.browserCaptureNotices[id]!.message.contains(apiKey))
            let notice = model.browserCaptureNotices[id]?.message
            try model.reportBrowserCaptureStatus(.ready, accountID: id, detail: .apiKey, observedSteamID: steamID)
            XCTAssertEqual(model.browserCaptureNotices[id]?.message, notice)
            try model.reportBrowserCaptureStatus(.unconfirmed, accountID: id, detail: .gameKey, observedSteamID: steamID)
            XCTAssertEqual(model.browserCaptureNotices[id]?.successful, false)
            XCTAssertTrue(model.browserCaptureNotices[id]?.message.contains("not been saved") == true)
            XCTAssertEqual(model.accounts[0].fields.count, 1)
            XCTAssertThrowsError(try model.reportBrowserCaptureStatus(.unconfirmed, accountID: id, detail: .apiKey, observedSteamID: steamID))
            XCTAssertThrowsError(try JSONDecoder().decode(BrowserCaptureStatus.self, from: Data("\"saved\"".utf8)))
            model.lock()
            XCTAssertTrue(model.browserCaptureNotices.isEmpty)
            XCTAssertTrue(model.browserCaptureReceipts.isEmpty)
        }
    }

    @MainActor
    func testWalletCodesRequireConfirmationAndAccumulateWithoutReplacingEarlierCodes() throws {
        try withModel { model, key in
            let id = model.accounts[0].id, page = BrowserAction.redeemWalletCode.url.absoluteString
            let first = "AAAAA-BBBBB-CCCCC", second = "DDDDD-EEEEE-FFFFF"
            XCTAssertThrowsError(try model.captureSteamDetail(accountID: id, steamID: steamID, page: page, detail: .walletCode, value: first))
            XCTAssertTrue(model.accounts[0].fields.isEmpty)
            for code in [first, second] {
                let result = try model.captureSteamDetail(accountID: id, steamID: steamID, page: page, detail: .walletCode, value: code, redemptionConfirmed: true)
                XCTAssertEqual(result.outcome, .saved)
                XCTAssertTrue(result.message.contains("future reference"))
                XCTAssertFalse(result.message.contains(code))
            }
            let saved = try model.store.load(key: key).accounts[0]
            XCTAssertEqual(saved.fields.map(\.value), [first, second])
            XCTAssertTrue(saved.fields.allSatisfy { $0.kind == .secret && $0.label.hasPrefix("Wallet code redeemed ") })
            let ciphertext = try Data(contentsOf: model.store.documentURL)
            XCTAssertNil(ciphertext.range(of: Data(first.utf8)))
            let duplicate = try model.captureSteamDetail(accountID: id, steamID: steamID, page: page, detail: .walletCode,
                                                         value: "aaaaabbbbbccccc", redemptionConfirmed: true)
            XCTAssertEqual(duplicate.outcome, .alreadySaved)
            XCTAssertEqual(model.browserCaptureReceipts[id]?.count, 2)
            XCTAssertEqual(model.browserCaptureReceipts[id]?.first?.value, second)
            XCTAssertEqual(try Data(contentsOf: model.store.documentURL), ciphertext)
            XCTAssertFalse(model.history!.entries.contains { $0.summary.contains(first) || $0.summary.contains(second) })
            // Unselecting a detail no longer stops autosave; the same code is still recognised.
            var options = model.accounts[0].steamDetailsOptions!; options.selected.remove(.walletCode)
            model.setSteamDetailsOptions(options, for: id)
            XCTAssertEqual(try model.captureSteamDetail(accountID: id, steamID: steamID, page: page, detail: .walletCode, value: first, redemptionConfirmed: true).outcome, .alreadySaved)
        }
    }

    @MainActor
    func testGameKeysRequireConfirmationAndPersistEveryActivationEncrypted() throws {
        try withModel { model, key in
            let id = model.accounts[0].id, page = BrowserAction.activateGameKey.url.absoluteString
            let first = "AAAAA-BBBBB-CCCCC", second = "DDDDD-EEEEE-FFFFF"
            XCTAssertThrowsError(try model.captureSteamDetail(accountID: id, steamID: steamID, page: page, detail: .gameKey, value: first))
            XCTAssertTrue(model.accounts[0].fields.isEmpty)
            for code in [first, second] {
                let result = try model.captureSteamDetail(accountID: id, steamID: steamID, page: page, detail: .gameKey, value: code, redemptionConfirmed: true)
                XCTAssertEqual(result.outcome, .saved)
                XCTAssertTrue(result.message.contains("future reference"))
                XCTAssertFalse(result.message.contains(code))
            }
            let saved = try model.store.load(key: key).accounts[0]
            XCTAssertEqual(saved.fields.map(\.value), [first, second])
            XCTAssertTrue(saved.fields.allSatisfy { $0.kind == .secret && $0.label.hasPrefix("Game key activated ") })
            let ciphertext = try Data(contentsOf: model.store.documentURL)
            XCTAssertNil(ciphertext.range(of: Data(first.utf8)))
            let duplicate = try model.captureSteamDetail(accountID: id, steamID: steamID, page: page, detail: .gameKey,
                                                         value: "aaaaabbbbbccccc", redemptionConfirmed: true)
            XCTAssertEqual(duplicate.outcome, .alreadySaved)
            XCTAssertEqual(try Data(contentsOf: model.store.documentURL), ciphertext)
            XCTAssertFalse(model.history!.entries.contains { $0.summary.contains(first) || $0.summary.contains(second) })
            // Unselecting a detail no longer stops autosave; the same code is still recognised.
            var options = model.accounts[0].steamDetailsOptions!; options.selected.remove(.gameKey)
            model.setSteamDetailsOptions(options, for: id)
            XCTAssertEqual(try model.captureSteamDetail(accountID: id, steamID: steamID, page: page, detail: .gameKey, value: first, redemptionConfirmed: true).outcome, .alreadySaved)
        }
    }

    @MainActor
    func testConfirmedWalletCodePromotesExistingFieldWithoutDuplicatingIt() throws {
        try withModel { model, _ in
            var account = model.accounts[0]
            let field = Field(label: "Wallet code", value: "AAAAA-BBBBB-CCCCC")
            account.fields = [field]; model.update(account)
            _ = try model.captureSteamDetail(accountID: account.id, steamID: steamID, page: BrowserAction.redeemWalletCode.url.absoluteString,
                                            detail: .walletCode, value: field.value, redemptionConfirmed: true)
            XCTAssertEqual(model.accounts[0].fields.count, 1)
            XCTAssertEqual(model.accounts[0].fields[0].id, field.id)
            XCTAssertEqual(model.accounts[0].fields[0].kind, .secret)
            XCTAssertTrue(model.accounts[0].fields[0].label.hasPrefix("Wallet code redeemed "))
        }
    }

    @MainActor
    func testBrowserCaptureAcceptsValidProxyPolicyAndRejectsInvalidPolicy() throws {
        try withModel { model, _ in
            var doc = model.document!
            var settings = ProxySettings(); settings.enabled = true
            settings.endpoint.host = "proxy.test"; settings.endpoint.port = "8080"
            doc.proxySettings = settings
            model.replaceDocument(doc)
            XCTAssertNoThrow(try model.captureSteamDetail(accountID: model.accounts[0].id, steamID: steamID, page: apiPage, detail: .apiKey, value: apiKey))
            settings.endpoint.port = "0"; doc.proxySettings = settings; model.replaceDocument(doc)
            XCTAssertThrowsError(try model.captureSteamDetail(accountID: model.accounts[0].id, steamID: steamID, page: apiPage, detail: .apiKey, value: apiKey))
        }
    }

    @MainActor func testBackpackBothSecretsSaveSeparatelyAndRejectWrongAccount() throws {
        try withModel { model, key in
            let id = model.accounts[0].id, page = BrowserAction.backpackAPI.url.absoluteString
            let api = String(repeating: "a", count: 24), token = String(repeating: "b", count: 24)
            _ = try model.captureSteamDetail(accountID: id, steamID: steamID, page: apiPage, detail: .apiKey, value: apiKey)
            for (detail, value) in [(SteamDetail.backpackAPIKey, api), (.backpackAccessToken, token)] {
                XCTAssertThrowsError(try model.captureSteamDetail(accountID: id, steamID: "76561198000000002", page: page, detail: detail, value: value))
                XCTAssertEqual(try model.captureSteamDetail(accountID: id, steamID: steamID, page: page, detail: detail, value: value).outcome, .saved)
                XCTAssertEqual(try model.captureSteamDetail(accountID: id, steamID: steamID, page: page, detail: detail, value: value).outcome, .alreadySaved)
                XCTAssertEqual(try model.captureSteamDetail(accountID: id, steamID: steamID, page: page, detail: detail, value: String(repeating: "c", count: 24)).outcome, .kept)
                let saved = try model.store.load(key: key).accounts[0].fields.filter(detail.matches)
                XCTAssertEqual(saved.count, 1); XCTAssertEqual(saved[0].value, value); XCTAssertEqual(saved[0].kind, .secret)
                XCTAssertNil(try Data(contentsOf: model.store.documentURL).range(of: Data(value.utf8)))
            }
            XCTAssertEqual(model.accounts[0].fields.count, 3)
            XCTAssertEqual(model.accounts[0].fields.first(where: SteamDetail.apiKey.matches)?.value, apiKey)
        }
    }
}
