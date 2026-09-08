import XCTest
@testable import VaultCore

/// Invented accounts in the shapes sellers actually use.
final class AccountImporterTests: XCTestCase {
    let shared = "AAECAwQFBgcICQoLDA0ODxAREhMU"
    let identity = "FBMSERAPDg0MCwoJCAcGBQQDAgEA"

    func testCombineLine() throws {
        let acc = try XCTUnwrap(AccountImporter.parseCombineLine("harbor01:Pa:ss:word:::\(shared):::\(identity)"))
        XCTAssertEqual(acc.login, "harbor01")
        XCTAssertEqual(acc.password, "Pa:ss:word")
        XCTAssertEqual(acc.sharedSecret, shared)
        XCTAssertEqual(acc.identitySecret, identity)
        XCTAssertNil(acc.steamID)
    }

    func testAuthLineWithSteamIDAndTradeURL() throws {
        let line = "harbor01:pw:::\(shared):::\(identity)::::::76561198000000001::::::https://steamcommunity.com/tradeoffer/new/?partner=1&token=abc"
        let acc = try XCTUnwrap(AccountImporter.parseCombineLine(line))
        XCTAssertEqual(acc.steamID, "76561198000000001")
        XCTAssertEqual(acc.fields.first?.label, "Trade URL")
        XCTAssertTrue(acc.fields.first?.value.hasPrefix("https://steamcommunity.com/tradeoffer") ?? false)
    }

    func testSellerSheet() {
        let sheet = """
        >>>>>>>>>>>> SOMESHOP.MARKET <<<<<<<<<<<<

        <Username>: harbor01
        <Password>: Sw0rdfish!
        api key : 0123456789ABCDEF0123456789ABCDEF
        <SteamID>: 76561198000000001
        <Profile>: https://steamcommunity.com/profiles/76561198000000001
        <TradeOffer>: https://steamcommunity.com/tradeoffer/new/?partner=1&token=abc
        <Country>: PL

        <R-Code>: R12345
        <Steam Code>: null
        <Phone Number>: null
        <Shared Secret>: \(shared)
        <Identity Secret>: \(identity)
        <Steam Combine>: harbor01:Sw0rdfish!:::\(shared):::\(identity)
        <Card>: 4111 1111 1111 1111 12/29 123

                    >>> Mail <<<

        <Email>: harbor01@example.com
        <Password>: mailpass
        <Personal Data>: Sam Harbor | 1.1.1990 | PL

                    >>> FAQ <<<

        ! Please change the password before use !
        Link to SteamDesktopAuthenticator: https://github.com/Jessecar96/SteamDesktopAuthenticator/releases
        Наш бот по продаже аккаунтов:
        https://t.me/somebot
        """
        let accounts = AccountImporter.parseText(sheet, filename: "harbor01.txt")
        XCTAssertEqual(accounts.count, 1)
        let a = accounts[0]
        XCTAssertEqual(a.login, "harbor01")
        XCTAssertEqual(a.password, "Sw0rdfish!")
        XCTAssertEqual(a.steamID, "76561198000000001")
        XCTAssertEqual(a.sharedSecret, shared)
        XCTAssertEqual(a.identitySecret, identity)
        XCTAssertEqual(a.revocationCode, "R12345")
        let labels = a.fields.map(\.label)
        XCTAssertEqual(labels, ["API key", "Profile", "Trade URL", "Country", "Card", "Email", "Email password", "Personal data"])
        XCTAssertEqual(a.fields.first { $0.label == "Email password" }?.value, "mailpass")
        XCTAssertEqual(a.fields.first { $0.label == "Card" }?.kind, .secret)
        XCTAssertEqual(a.fields.first { $0.label == "API key" }?.kind, .secret)
        XCTAssertEqual(a.fields.first { $0.label == "Email" }?.kind, .text)
        XCTAssertFalse(labels.contains { $0.contains("SteamDesktopAuthenticator") })
        XCTAssertFalse(labels.contains("Steam Code"))
    }

    func testMaFileAndSheetMerge() throws {
        let ma = """
        {"shared_secret":"\(shared)","identity_secret":"\(identity)","account_name":"harbor01","revocation_code":"R12345",
         "device_id":"android:ca748b58-133d-73d0-adcd-109baa02c0fa","Session":{"SteamID":76561198000000001}}
        """
        let fromMa = AccountImporter.parse(Data(ma.utf8), filename: "harbor01.maFile")
        let fromTxt = AccountImporter.parseText("Login: harbor01\nPassword: pw\nEmail: a@b.c", filename: "info.txt")
        let merged = AccountImporter.merge(fromMa + fromTxt)
        XCTAssertEqual(merged.count, 1)
        XCTAssertEqual(merged[0].password, "pw")
        XCTAssertEqual(merged[0].deviceID, "android:ca748b58-133d-73d0-adcd-109baa02c0fa")
        XCTAssertNotNil(merged[0].maFileJSON)
        XCTAssertEqual(merged[0].sources.sorted(), ["harbor01.maFile", "info.txt"])
        XCTAssertNotNil(merged[0].guardSecrets)
    }

    func testMultipleAccountsInOneFile() {
        let text = """
        a1:p1:::\(shared):::\(identity)
        a2:p2:::\(shared):::\(identity)

        Username: a3
        Password: p3
        Username: a4
        Password: p4
        """
        let accounts = AccountImporter.parseText(text, filename: "list.txt")
        XCTAssertEqual(accounts.map(\.login), ["a1", "a2", "a3", "a4"])
        XCTAssertEqual(accounts[3].password, "p4")
    }

    func testPasswordsBeforeLoginsStayWithTheNextAccount() {
        let accounts = AccountImporter.parseText("Password: pa\nLogin: a\nPassword: pb\nLogin: b", filename: "list.txt")
        XCTAssertEqual(accounts.map(\.login), ["a", "b"])
        XCTAssertEqual(accounts.map(\.password), ["pa", "pb"])
        XCTAssertFalse(accounts.flatMap(\.fields).contains { $0.label == "Password (extra)" })
    }

    func testNicknameIsAFieldAndDoesNotStartAnotherAccount() throws {
        let accounts = AccountImporter.parseText("Login: alice\nNickname: Alice The Great\nPassword: s\nSteamID: 76561198000000001", filename: "alice.txt")
        XCTAssertEqual(accounts.count, 1)
        let alice = try XCTUnwrap(accounts.first)
        XCTAssertEqual(alice.login, "alice")
        XCTAssertEqual(alice.password, "s")
        XCTAssertEqual(alice.steamID, "76561198000000001")
        XCTAssertEqual(alice.fields.first { $0.label == "Nickname" }?.value, "Alice The Great")
    }

    func testMailPasswordStillBelongsToCurrentAccount() throws {
        let accounts = AccountImporter.parseText("Login: alice\nPassword: s\n>>> Mail <<<\nEmail: alice@example.com\nPassword: mailpass", filename: "alice.txt")
        XCTAssertEqual(accounts.count, 1)
        let alice = try XCTUnwrap(accounts.first)
        XCTAssertEqual(alice.password, "s")
        XCTAssertEqual(alice.fields.first { $0.label == "Email password" }?.value, "mailpass")
    }

    func testLoneValueAndNoise() {
        XCTAssertEqual(AccountImporter.loneValue(in: Data("2MRAX-4Z6WX-FGPHX\n".utf8)), "2MRAX-4Z6WX-FGPHX")
        XCTAssertNil(AccountImporter.loneValue(in: Data("line one\nline two".utf8)))
        XCTAssertNil(AccountImporter.loneValue(in: Data([0x89, 0x50, 0x4E, 0x47, 0x00, 0xFF])))
        XCTAssertTrue(AccountImporter.parseText("just some prose without structure\nsecond line", filename: "x.txt").isEmpty)
    }
}
