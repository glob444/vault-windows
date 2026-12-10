import XCTest
import CryptoKit
@testable import VaultCore

final class CustomerLedgerTests: XCTestCase {
    private var root: URL!
    private let key = SymmetricKey(size: .bits256)

    override func setUpWithError() throws {
        root = FileManager.default.temporaryDirectory.appendingPathComponent("vault-customers-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
    }

    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: root) }

    func testMissingFileIsAnEmptyLedger() throws {
        let store = VaultStore(directory: root)
        XCTAssertEqual(try store.loadCustomers(key: key), CustomerLedger())
    }

    func testRoundTripKeepsCustomerAndScreenshot() throws {
        let store = VaultStore(directory: root)
        let shot = Attachment(filename: "chat.png", label: "chat", byteCount: 4)
        let customer = Customer(name: "Alice", steam: "76561198000000001", discord: "alice#1", tags: "vip, repeat",
                                fields: [Field(label: "Telegram", value: "@alice")], notes: "Pays in USDT",
                                attachments: [shot])
        try store.saveCustomers(CustomerLedger(customers: [customer]), key: key)
        try store.saveCustomerFile(Data([1, 2, 3, 4]), id: shot.id, key: key)

        let loaded = try store.loadCustomers(key: key)
        XCTAssertEqual(loaded.customers.count, 1)
        XCTAssertEqual(loaded.customers[0].name, "Alice")
        XCTAssertEqual(loaded.customers[0].fields.first?.value, "@alice")
        XCTAssertEqual(loaded.customers[0].attachments.map(\.id), [shot.id])
        XCTAssertEqual(try store.loadCustomerFile(id: shot.id, key: key), Data([1, 2, 3, 4]))
        // Sealed on disk: the name is not readable in the file.
        let raw = try Data(contentsOf: store.customersURL)
        XCTAssertNil(raw.range(of: Data("Alice".utf8)))
    }

    func testWrongKeyThrowsInsteadOfReturningEmpty() throws {
        let store = VaultStore(directory: root)
        try store.saveCustomers(CustomerLedger(customers: [Customer(name: "Bob")]), key: key)
        XCTAssertThrowsError(try store.loadCustomers(key: SymmetricKey(size: .bits256)))
    }

    func testSavesKeepBackups() throws {
        let store = VaultStore(directory: root)
        try store.saveCustomers(CustomerLedger(customers: [Customer(name: "One")]), key: key)
        try store.saveCustomers(CustomerLedger(customers: [Customer(name: "Two")]), key: key)
        let backups = try FileManager.default.contentsOfDirectory(atPath: store.backupsDirectory.path)
        XCTAssertTrue(backups.contains { $0.hasPrefix("customers-") })
    }

    func testOlderFileWithMissingKeysStillOpens() throws {
        let id = UUID()
        let json = Data(#"{"customers":[{"id":"\#(id.uuidString)","name":"Old"}]}"#.utf8)
        let ledger = try JSONDecoder().decode(CustomerLedger.self, from: json)
        XCTAssertEqual(ledger.version, 1)
        XCTAssertEqual(ledger.customers.first?.id, id)
        XCTAssertEqual(ledger.customers.first?.notes, "")
    }

    func testSearchMatchesEverythingTyped() {
        let customer = Customer(name: "Zoë", steam: "765611", discord: "zz", tags: "scammer",
                                fields: [Field(label: "Email", value: "z@example.com")], notes: "asked for refund",
                                attachments: [Attachment(filename: "a.png", label: "trade offer", byteCount: 1)])
        for query in ["zoe", "765611", "ZZ", "scam", "example.com", "REFUND", "trade offer", ""] {
            XCTAssertTrue(customer.matches(query), query)
        }
        XCTAssertFalse(customer.matches("nothing like it"))
    }

    func testSteamProfileLink() {
        XCTAssertEqual(Customer(name: "", steam: " 76561198000000001 ").steamProfileURL?.absoluteString,
                       "https://steamcommunity.com/profiles/76561198000000001")
        XCTAssertEqual(Customer(name: "", steam: "steamcommunity.com/id/alice").steamProfileURL?.absoluteString,
                       "https://steamcommunity.com/id/alice")
        XCTAssertEqual(Customer(name: "", steam: "https://steamcommunity.com/id/bob").steamProfileURL?.absoluteString,
                       "https://steamcommunity.com/id/bob")
        XCTAssertNil(Customer(name: "", steam: "alice").steamProfileURL)
        XCTAssertNil(Customer(name: "", steam: "javascript:alert(1)").steamProfileURL)
    }

    func testDisplayNameAndTags() {
        XCTAssertEqual(Customer(name: "  ").displayName, "Unnamed customer")
        XCTAssertEqual(Customer(name: "x", tags: "vip, , repeat buyer ").tagList, ["vip", "repeat buyer"])
    }
}

extension CustomerLedgerTests {
    private func customerBackups(_ store: VaultStore) throws -> [String] {
        try FileManager.default.contentsOfDirectory(atPath: store.backupsDirectory.path).filter { $0.hasPrefix("customers-") }
    }

    func testKeystrokeSavesKeepOneBackupPerTenMinutes() throws {
        let store = VaultStore(directory: root)
        let start = Date()
        try store.saveCustomers(CustomerLedger(customers: [Customer(name: "A")]), key: key, now: start)
        for (i, name) in ["Al", "Ali", "Alic", "Alice"].enumerated() {
            try store.saveCustomers(CustomerLedger(customers: [Customer(name: name)]), key: key,
                                    now: start.addingTimeInterval(Double(i)))
        }
        XCTAssertEqual(try customerBackups(store).count, 1, "one backup for a burst of typing")
        try store.saveCustomers(CustomerLedger(customers: [Customer(name: "Alice B")]), key: key,
                                now: Date().addingTimeInterval(601))
        XCTAssertEqual(try customerBackups(store).count, 2, "a new backup once ten minutes have passed")
    }

    func testRemovalAlwaysTakesABackup() throws {
        let store = VaultStore(directory: root)
        try store.saveCustomers(CustomerLedger(customers: [Customer(name: "A")]), key: key)
        try store.saveCustomers(CustomerLedger(customers: [Customer(name: "B")]), key: key)
        XCTAssertEqual(try customerBackups(store).count, 1)
        try store.saveCustomers(CustomerLedger(), key: key, forceBackup: true)
        XCTAssertEqual(try customerBackups(store).count, 2)
    }
}

/// Public example account: 76561197960287930 = STEAM_0:0:11101 = [U:1:22202].
final class SteamIdentityTests: XCTestCase {
    private let id: UInt64 = 76561197960287930

    func testEveryFormReadsAsTheSameAccount() {
        for text in ["76561197960287930", " https://steamcommunity.com/profiles/76561197960287930/ ",
                     "steamcommunity.com/profiles/76561197960287930/inventory", "STEAM_0:0:11101", "steam_1:0:11101",
                     "[U:1:22202]", "U:1:22202", "https://steamcommunity.com/tradeoffer/new/?partner=22202&token=AbCd1234"] {
            XCTAssertEqual(SteamIdentity.id64(in: text), id, text)
        }
        XCTAssertEqual(SteamIdentity.id64(in: "22202", bareAccountNumber: true), id)
        XCTAssertNil(SteamIdentity.id64(in: "22202"), "plain digits are an account number only where a Steam ID is expected")
    }

    func testOtherFormsOfTheAccount() throws {
        let formats = try XCTUnwrap(SteamIdentity.formats(id))
        XCTAssertEqual(formats.steam2, "STEAM_0:0:11101")
        XCTAssertEqual(formats.steam3, "[U:1:22202]")
        XCTAssertEqual(formats.accountNumber, 22202)
        XCTAssertEqual(SteamIdentity.id64(in: formats.steam2), id)
        XCTAssertEqual(SteamIdentity.formats(76561197960287931)?.steam2, "STEAM_0:1:11101")
    }

    func testThingsThatAreNotSteamIDs() {
        for text in ["", "hello", "12345678901234567", "76561197960265728", "STEAM_0:2:5", "185.220.101.4",
                     "0xab76561197960287930cd", "order 765611979602879301", "99999999999"] {
            XCTAssertNil(SteamIdentity.id64(in: text, bareAccountNumber: true), text)
        }
    }

    func testCustomLinksAreTheirOwnKey() {
        XCTAssertEqual(SteamIdentity.keys(in: "https://steamcommunity.com/id/Some_Trader/"), ["id:some_trader"])
        XCTAssertEqual(SteamIdentity.keys(in: "steamcommunity.com/id/some_trader"), ["id:some_trader"])
        XCTAssertEqual(SteamIdentity.profileURL("steamcommunity.com/id/Some_Trader")?.absoluteString,
                       "https://steamcommunity.com/id/Some_Trader")
        XCTAssertEqual(SteamIdentity.profileURL("STEAM_0:0:11101")?.absoluteString,
                       "https://steamcommunity.com/profiles/76561197960287930")
        XCTAssertEqual(SteamIdentity.profileURL("https://steamcommunity.com/tradeoffer/new/?partner=22202&token=x")?.absoluteString,
                       "https://steamcommunity.com/profiles/76561197960287930")
    }
}

extension CustomerLedgerTests {
    func testSearchFindsTheCustomerByAnyFormOfTheirSteamID() {
        let saved = [Customer(name: "A", steam: "STEAM_0:0:11101"),
                     Customer(name: "B", steam: "https://steamcommunity.com/profiles/76561197960287930"),
                     Customer(name: "C", steam: "22202"),
                     Customer(name: "D", alts: [AltAccount(note: "trade bot", steam: "[U:1:22202]")]),
                     Customer(name: "E", fields: [Field(label: "Trade URL", value: "https://steamcommunity.com/tradeoffer/new/?partner=22202&token=x")]),
                     Customer(name: "F", notes: "paid for 76561197960287930's keys")]
        for query in ["76561197960287930", "STEAM_0:0:11101", "STEAM_1:0:11101", "[U:1:22202]", "22202",
                      "https://steamcommunity.com/profiles/76561197960287930/", "steamcommunity.com/tradeoffer/new/?partner=22202"] {
            for customer in saved { XCTAssertTrue(customer.matches(query), "\(customer.name) by \(query)") }
        }
        for customer in saved { XCTAssertFalse(customer.matches("[U:1:22203]"), customer.name) }
        XCTAssertTrue(saved[3].matches("trade bot"))
    }

    func testEveryWordHasToMatch() {
        let customer = Customer(name: "John", steam: "76561197960287930", tags: "vip, repeat buyer")
        XCTAssertTrue(customer.matches("john vip"))
        XCTAssertTrue(customer.matches("VIP  john"))
        XCTAssertTrue(customer.matches("john [U:1:22202]"))
        XCTAssertFalse(customer.matches("john scammer"))
        XCTAssertFalse(customer.matches("STEAM_0:0:11101 zzz"))
        XCTAssertFalse(customer.matches("[U:1:22202] scammer"))
    }

    func testSharedSteamAccountLinksBothWays() {
        let main = Customer(name: "Main", steam: "76561198000000001", alts: [AltAccount(steam: "STEAM_0:0:11101")])
        let alt = Customer(name: "Alt", steam: "https://steamcommunity.com/profiles/76561197960287930")
        let trader = Customer(name: "Trader", fields: [Field(label: "Trade URL", value: "https://steamcommunity.com/tradeoffer/new/?partner=22202&token=x")])
        let other = Customer(name: "Other", steam: "76561198000000002")
        let mentions = Customer(name: "Mentions", steam: "76561198000000003",
                                fields: [Field(label: "Middleman", value: "76561197960287930"), Field(label: "IP address", value: "22202")],
                                notes: "scammed by [U:1:22202]")
        let ledger = CustomerLedger(customers: [main, alt, trader, other, mentions])
        XCTAssertEqual(ledger.linkedCustomers(to: main.id).map(\.name), ["Alt", "Trader"])
        XCTAssertEqual(ledger.linkedCustomers(to: alt.id).map(\.name), ["Main", "Trader"])
        XCTAssertEqual(ledger.linkedCustomers(to: other.id), [])
        XCTAssertEqual(ledger.linkedCustomers(to: mentions.id), [], "details other than a trade link and the context never link")
    }

    func testOlderCustomerWithoutAltsStillOpens() throws {
        let json = Data(#"{"customers":[{"id":"\#(UUID().uuidString)","name":"Old","steam":"STEAM_0:0:11101"}]}"#.utf8)
        let customer = try XCTUnwrap(JSONDecoder().decode(CustomerLedger.self, from: json).customers.first)
        XCTAssertEqual(customer.alts, [])
        XCTAssertEqual(customer.steamKeys, ["64:76561197960287930"])
    }

    func testDetailChoicesAreTheOnesInUse() {
        XCTAssertEqual(Customer.detailPresets, ["Telegram", "Trade URL", "Wallet address", "IP address"])
    }
}
