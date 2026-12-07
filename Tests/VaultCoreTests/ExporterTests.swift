import XCTest
import CryptoKit
@testable import VaultCore

final class ExporterTests: XCTestCase {
    var dir: URL!
    var store: VaultStore!
    let key = SymmetricKey(size: .bits256)
    var doc: VaultDocument!
    var attachmentID = UUID()
    let steamFields = [
        Field(label: "Trade URL", value: "https://steamcommunity.com/tradeoffer/new/?partner=39734273&token=fixture1"),
        Field(label: "Steam API key", value: "0123456789ABCDEF0123456789ABCDEF", kind: .secret),
        Field(label: "Profile URL", value: "https://steamcommunity.com/profiles/76561198000000001"),
    ]

    override func setUpWithError() throws {
        dir = FileManager.default.temporaryDirectory.appendingPathComponent("vault-export-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        store = VaultStore(directory: dir.appendingPathComponent("store"))
        doc = VaultDocument()
        var a = Account(displayName: "Harbor 01", login: "harbor_runner_01", password: "pw-sample", steamID: "76561198000000001",
                        guardSecrets: GuardSecrets(sharedSecret: "AAECAwQFBgcICQoLDA0ODxAREhM=", identitySecret: "yMfGxcTDwsHAv769vLu6ubi3trU=", revocationCode: "R12345"),
                        groupID: doc.groups[0].id, fields: [Field(label: "Phone number", value: "+31 6 1234 4410")] + steamFields, notes: "hello")
        try store.saveAttachment(Data("PNGDATA".utf8), id: attachmentID, key: key)
        a.attachments = [Attachment(id: attachmentID, filename: "proof.png", label: "Phone screenshot", byteCount: 7)]
        let b = Account(displayName: "Main", login: "quiet/main", password: "", groupID: doc.groups[1].id)
        doc.accounts = [a, b]
    }

    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: dir) }

    func testQuickExportIncludesOnlyChosenFieldsAndDoesNotReadAttachments() throws {
        var account = doc.accounts[0]
        account.attachments = [Attachment(filename: "missing.txt", label: "Missing blob", byteCount: 1)]
        let exporter = Exporter(store: store, key: key)
        let out = try exporter.export(document: doc, accounts: [account], to: dir,
                                      format: .quickInfo(fields: [.sharedSecret]), includeAttachments: true)
        let files = try FileManager.default.contentsOfDirectory(atPath: out.path)
        XCTAssertEqual(files, ["harbor_runner_01.txt"])
        let text = try String(contentsOf: out.appendingPathComponent(files[0]), encoding: .utf8)
        XCTAssertEqual(text, "Shared secret: AAECAwQFBgcICQoLDA0ODxAREhM=\n")
        XCTAssertFalse(text.contains(account.password))
        XCTAssertFalse(text.contains(account.guardSecrets!.identitySecret))
        XCTAssertFalse(text.contains(steamFields[1].value))
        let permissions = try FileManager.default.attributesOfItem(atPath: out.appendingPathComponent(files[0]).path)[.posixPermissions] as? NSNumber
        XCTAssertEqual(permissions?.intValue, 0o600)
    }

    func testQuickMaFilesPreserveOriginalAndReportMissing() throws {
        let raw = "{\"account_name\":\"fixture\",\"extra\":\"preserved\"}"
        doc.accounts[0].guardSecrets?.maFileJSON = raw
        let out = try Exporter(store: store, key: key).export(document: doc, accounts: doc.accounts, to: dir,
                                  format: .quickInfo(fields: [.maFile]), includeAttachments: false)
        XCTAssertEqual(try String(contentsOf: out.appendingPathComponent("harbor_runner_01.maFile"), encoding: .utf8), raw)
        XCTAssertEqual(Set(try FileManager.default.contentsOfDirectory(atPath: out.path)), ["harbor_runner_01.maFile", "Missing maFiles.txt"])
        XCTAssertTrue(try String(contentsOf: out.appendingPathComponent("Missing maFiles.txt"), encoding: .utf8).contains("quiet/main"))
    }

    func testQuickMissingValuesAndDuplicateNames() throws {
        var account = doc.accounts[1]
        account.login = "../duplicate"
        let exporter = Exporter(store: store, key: key)
        let out = try exporter.export(document: doc, accounts: [account, account], to: dir,
                                      format: .quickInfo(fields: [.password, .steamID]), includeAttachments: false)
        let files = try FileManager.default.contentsOfDirectory(at: out, includingPropertiesForKeys: nil)
        XCTAssertEqual(files.count, 2)
        for file in files {
            XCTAssertEqual(file.deletingLastPathComponent().resolvingSymlinksInPath(), out.resolvingSymlinksInPath())
            XCTAssertEqual(try String(contentsOf: file, encoding: .utf8), "Password: Not saved\nSteamID64: Not saved\n")
        }
        XCTAssertThrowsError(try exporter.export(document: doc, accounts: [account], to: dir,
                            format: .quickInfo(fields: []), includeAttachments: false)) { error in
            XCTAssertEqual(error as? ExportError, .noFieldsSelected)
        }
    }

    func testQuickCopySingleValuesAreReadyToPaste() throws {
        let account = doc.accounts[0]
        XCTAssertEqual(try Exporter.quickInfoClipboard(accounts: [account], fields: [.password]), "pw-sample")
        XCTAssertEqual(try Exporter.quickInfoClipboard(accounts: [account], fields: [.sharedSecret]), account.guardSecrets?.sharedSecret)
        let ma = try Exporter.quickInfoClipboard(accounts: [account], fields: [.maFile])
        XCTAssertEqual(try MaFile.parse(Data(ma.utf8)).accountName, account.login)
        XCTAssertThrowsError(try Exporter.quickInfoClipboard(accounts: [doc.accounts[1]], fields: [.password])) { error in
            XCTAssertEqual(error as? ExportError, .nothingToCopy)
        }
    }

    func testQuickCopyLabelsMultipleFieldsAndAccountsWithoutExtraSecrets() throws {
        let text = try Exporter.quickInfoClipboard(accounts: doc.accounts, fields: [.login, .steamID])
        XCTAssertEqual(text, "Account: harbor_runner_01\nLogin: harbor_runner_01\nSteamID64: 76561198000000001\n\nAccount: quiet/main\nLogin: quiet/main\nSteamID64: Not saved")
        XCTAssertFalse(text.contains("pw-sample"))
        XCTAssertFalse(text.contains(doc.accounts[0].guardSecrets!.sharedSecret))
        XCTAssertThrowsError(try Exporter.quickInfoClipboard(accounts: doc.accounts, fields: []))
    }

    func testQuickSteamDetailsExportAndCopySavedValuesOnly() throws {
        let fields: Set<QuickExportField> = [.tradeURL, .apiKey, .profileURL]
        let expected = steamFields.map { "\($0.label): \($0.value)" }.joined(separator: "\n")
        let account = doc.accounts[0]
        XCTAssertEqual(try Exporter.quickInfoClipboard(accounts: [account], fields: fields), expected)
        for (field, saved) in zip([QuickExportField.tradeURL, .apiKey, .profileURL], steamFields) {
            XCTAssertEqual(try Exporter.quickInfoClipboard(accounts: [account], fields: [field]), saved.value)
        }
        let out = try Exporter(store: store, key: key).export(document: doc, accounts: [account], to: dir,
                                  format: .quickInfo(fields: fields), includeAttachments: true)
        XCTAssertEqual(try FileManager.default.contentsOfDirectory(atPath: out.path), ["harbor_runner_01.txt"])
        XCTAssertEqual(try String(contentsOf: out.appendingPathComponent("harbor_runner_01.txt"), encoding: .utf8), expected + "\n")
        XCTAssertEqual(Exporter.quickInfoText(for: doc.accounts[1], fields: fields),
                       "Trade URL: Not saved\nSteam API key: Not saved\nProfile URL: Not saved\n")
        XCTAssertThrowsError(try Exporter.quickInfoClipboard(accounts: [doc.accounts[1]], fields: fields)) {
            XCTAssertEqual($0 as? ExportError, .nothingToCopy)
        }
        let imported = try XCTUnwrap(AccountImporter.parseText(
            Exporter.quickInfoText(for: account, fields: fields.union([.login])), filename: "account.txt").first)
        let restored = Account(displayName: "Imported", login: imported.login, fields: imported.fields)
        for field in fields {
            XCTAssertEqual(field.value(for: restored), field.value(for: account))
        }
    }

    func testQuickBackpackCredentialsExportWithLoginAndGuardDetails() throws {
        let apiKey = String(repeating: "a", count: 24), token = String(repeating: "b", count: 24)
        var account = doc.accounts[0]
        account.fields += [Field(label: "backpack.tf API key", value: apiKey, kind: .secret),
                           Field(label: "bptf token", value: token, kind: .secret)]
        XCTAssertEqual(try Exporter.quickInfoClipboard(accounts: [account], fields: [.backpackAPIKey]), apiKey)
        XCTAssertEqual(try Exporter.quickInfoClipboard(accounts: [account], fields: [.backpackAccessToken]), token)
        let fields: Set<QuickExportField> = [.login, .password, .steamID, .tradeURL, .apiKey, .profileURL,
                                             .sharedSecret, .identitySecret, .backpackAPIKey, .backpackAccessToken]
        XCTAssertEqual(Exporter.quickInfoText(for: account, fields: fields), """
            Login: harbor_runner_01
            Password: pw-sample
            SteamID64: 76561198000000001
            Trade URL: \(steamFields[0].value)
            Steam API key: \(steamFields[1].value)
            Profile URL: \(steamFields[2].value)
            backpack.tf API key: \(apiKey)
            backpack.tf access token: \(token)
            Shared secret: AAECAwQFBgcICQoLDA0ODxAREhM=
            Identity secret: yMfGxcTDwsHAv769vLu6ubi3trU=

            """)
        XCTAssertEqual(Exporter.quickInfoText(for: doc.accounts[1], fields: [.backpackAPIKey, .backpackAccessToken]),
                       "backpack.tf API key: Not saved\nbackpack.tf access token: Not saved\n")
    }

    func testQuickSteamDetailsRecognizeAliasesAndSkipBlankValues() throws {
        var account = doc.accounts[0]
        account.fields = [
            Field(label: "Trade URL", value: " \n"),
            Field(label: "Trade link", value: steamFields[0].value),
            Field(label: "Steam API key", value: ""),
            Field(label: "Web API Key", value: steamFields[1].value, kind: .secret),
            Field(label: "Profile URL", value: "\t"),
            Field(label: "Steam profile", value: steamFields[2].value),
            Field(label: "Other API key", value: "unrelated-secret", kind: .secret),
        ]
        XCTAssertEqual(QuickExportField.tradeURL.value(for: account), steamFields[0].value)
        XCTAssertEqual(QuickExportField.apiKey.value(for: account), steamFields[1].value)
        XCTAssertEqual(QuickExportField.profileURL.value(for: account), steamFields[2].value)
        account.fields.removeAll { !$0.value.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty && $0.label != "Other API key" }
        for field in [QuickExportField.tradeURL, .apiKey, .profileURL] {
            XCTAssertNil(field.value(for: account))
        }
    }

    func testQuickWalletExportPreservesEveryCodeAndItsRedemptionLabel() throws {
        var account = doc.accounts[0]
        account.fields = [Field(label: "Wallet code redeemed 2026-09-06", value: "AAAAA-BBBBB-CCCCC", kind: .secret),
                          Field(label: "Wallet code redeemed 2026-09-06", value: "DDDDD-EEEEE-FFFFF", kind: .secret)]
        XCTAssertEqual(try Exporter.quickInfoClipboard(accounts: [account], fields: [.walletCodes]), "AAAAA-BBBBB-CCCCC\nDDDDD-EEEEE-FFFFF")
        let text = Exporter.quickInfoText(for: account, fields: [.login, .walletCodes])
        let restored = try XCTUnwrap(AccountImporter.parseText(text, filename: "wallet.txt").first)
        XCTAssertEqual(restored.fields.map(\.label), account.fields.map(\.label))
        XCTAssertEqual(restored.fields.map(\.value), account.fields.map(\.value))
        XCTAssertTrue(restored.fields.allSatisfy { $0.kind == .secret })
        var existing = account; existing.fields.removeLast()
        XCTAssertTrue(AccountMerge.fill(&existing, from: restored))
        XCTAssertEqual(existing.fields.map(\.value), account.fields.map(\.value))
        XCTAssertFalse(AccountMerge.fill(&existing, from: restored))
    }

    func testQuickGameKeyExportRoundTripsMultipleActivations() throws {
        var account = doc.accounts[0]
        account.fields = [Field(label: "Game key activated 2026-09-06", value: "AAAAA-BBBBB-CCCCC", kind: .secret),
                          Field(label: "Game key activated 2026-09-06", value: "DDDDD-EEEEE-FFFFF", kind: .secret)]
        XCTAssertEqual(try Exporter.quickInfoClipboard(accounts: [account], fields: [.gameKeys]), "AAAAA-BBBBB-CCCCC\nDDDDD-EEEEE-FFFFF")
        let text = Exporter.quickInfoText(for: account, fields: [.login, .gameKeys])
        let restored = try XCTUnwrap(AccountImporter.parseText(text, filename: "game-keys.txt").first)
        XCTAssertEqual(restored.fields.map(\.label), account.fields.map(\.label))
        XCTAssertEqual(restored.fields.map(\.value), account.fields.map(\.value))
        XCTAssertTrue(restored.fields.allSatisfy { $0.kind == .secret })
        var existing = account; existing.fields.removeLast()
        XCTAssertTrue(AccountMerge.fill(&existing, from: restored))
        XCTAssertEqual(existing.fields.map(\.value), account.fields.map(\.value))
        XCTAssertFalse(AccountMerge.fill(&existing, from: restored))
    }

    func testReadableFolder() throws {
        let exporter = Exporter(store: store, key: key)
        let now = Date(timeIntervalSince1970: 1_700_000_000)
        let out = try exporter.export(document: doc, accounts: doc.accounts, to: dir, format: .readableFolder, includeAttachments: true, now: now)
        XCTAssertEqual(out.lastPathComponent, "Vault Export \(Exporter.dateStamp(now))")
        let harbor = out.appendingPathComponent("harbor_runner_01")
        let json = try JSONSerialization.jsonObject(with: Data(contentsOf: harbor.appendingPathComponent("account.json"))) as! [String: Any]
        XCTAssertEqual(json["password"] as? String, "pw-sample")
        XCTAssertEqual(json["group"] as? String, "Runners")
        let savedFields = try JSONDecoder().decode(ExportedAccount.self, from: Data(contentsOf: harbor.appendingPathComponent("account.json"))).fields
        XCTAssertEqual(savedFields, doc.accounts[0].fields)
        XCTAssertNil(json["maFileJSON"])
        let ma = try MaFile.parse(Data(contentsOf: harbor.appendingPathComponent("harbor_runner_01.maFile")))
        XCTAssertEqual(ma.sharedSecret, "AAECAwQFBgcICQoLDA0ODxAREhM=")
        XCTAssertEqual(ma.steamID, "76561198000000001")
        XCTAssertEqual(ma.revocationCode, "R12345")
        XCTAssertEqual(try Data(contentsOf: harbor.appendingPathComponent("attachments/proof.png")), Data("PNGDATA".utf8))
        // slash in login is neutralised, no maFile without guard
        let main = out.appendingPathComponent("quiet_main")
        XCTAssertTrue(FileManager.default.fileExists(atPath: main.appendingPathComponent("account.json").path))
        XCTAssertFalse(FileManager.default.fileExists(atPath: main.appendingPathComponent("quiet_main.maFile").path))
        // second export the same day gets a new name
        let again = try exporter.export(document: doc, accounts: doc.accounts, to: dir, format: .readableFolder, includeAttachments: false, now: now)
        XCTAssertEqual(again.lastPathComponent, "Vault Export \(Exporter.dateStamp(now)) 2")
    }

    func testEncryptedArchiveRoundTrip() throws {
        let exporter = Exporter(store: store, key: key)
        let out = try exporter.export(document: doc, accounts: doc.accounts, to: dir, format: .encryptedArchive(passphrase: "correct horse"), includeAttachments: true)
        XCTAssertEqual(out.pathExtension, "vaultexport")
        let raw = try Data(contentsOf: out)
        for needle in ["harbor_runner_01", "pw-sample", "AAECAwQFBgcI", "PNGDATA"] + steamFields.map(\.value) {
            XCTAssertNil(raw.range(of: Data(needle.utf8)), "plaintext \(needle) in archive")
        }
        let bundle = try Exporter.openArchive(raw, passphrase: "correct horse")
        XCTAssertEqual(bundle.accounts.count, 2)
        XCTAssertEqual(bundle.accounts[0].attachments.first?.base64, Data("PNGDATA".utf8).base64EncodedString())
        XCTAssertNotNil(bundle.accounts[0].maFileJSON)
        XCTAssertEqual(bundle.accounts[0].fields, doc.accounts[0].fields)
        XCTAssertThrowsError(try Exporter.openArchive(raw, passphrase: "wrong")) { XCTAssertEqual($0 as? ExportError, .wrongPassphrase) }
        XCTAssertThrowsError(try Exporter.openArchive(Data("nope".utf8), passphrase: "x")) { XCTAssertEqual($0 as? ExportError, .badArchive) }
        XCTAssertThrowsError(try exporter.export(document: doc, accounts: doc.accounts, to: dir, format: .encryptedArchive(passphrase: ""), includeAttachments: false)) {
            XCTAssertEqual($0 as? ExportError, .emptyPassphrase)
        }
    }

    func testKeyDerivationIsDeterministic() throws {
        let salt = Data(repeating: 7, count: 16)
        let a = try Exporter.deriveKey(passphrase: "p", salt: salt, iterations: 1000)
        let b = try Exporter.deriveKey(passphrase: "p", salt: salt, iterations: 1000)
        let c = try Exporter.deriveKey(passphrase: "q", salt: salt, iterations: 1000)
        XCTAssertEqual(a, b)
        XCTAssertNotEqual(a, c)
    }
}
