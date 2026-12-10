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
