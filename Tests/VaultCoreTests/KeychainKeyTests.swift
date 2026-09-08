import XCTest
import CryptoKit
import Security
import LocalAuthentication
@testable import VaultCore

final class KeychainKeyTests: XCTestCase {
    private final class FakeKeychain {
        var items: [Bool: [String: Any]] = [:]
        var queries: [[String: Any]] = []
        var additions: [[String: Any]] = []
        var deletions: [Bool] = []
        var readErrors: [Bool: OSStatus] = [:]
        var addErrors: [Bool: OSStatus] = [:]
        var client: KeychainClient {
            KeychainClient(copy: { query in
                self.queries.append(query)
                let dp = query[kSecUseDataProtectionKeychain as String] as! Bool
                if let status = self.readErrors[dp] { return (status, nil) }
                return self.items[dp].map { (errSecSuccess, $0) } ?? (errSecItemNotFound, nil)
            }, add: { item in
                self.additions.append(item)
                let dp = item[kSecUseDataProtectionKeychain as String] as! Bool
                if let status = self.addErrors[dp] { return status }
                guard self.items[dp] == nil else { return errSecDuplicateItem }
                self.items[dp] = item
                return errSecSuccess
            }, delete: { query in
                let dp = query[kSecUseDataProtectionKeychain as String] as! Bool
                self.deletions.append(dp)
                self.items.removeValue(forKey: dp)
                return errSecSuccess
            })
        }
    }

    func testProtectedKeyIsFoundOnNextUnlockInSameKeychain() throws {
        let f = FakeKeychain()
        let context = LAContext()
        let created = try KeychainKey.create(context: context, client: f.client)
        let reopened = try XCTUnwrap(KeychainKey.load(context: context, client: f.client))
        XCTAssertEqual(created.0, reopened.0)
        XCTAssertEqual(reopened.1, .userPresence)
        XCTAssertEqual(f.additions.count, 1)
        XCTAssertTrue(f.additions[0][kSecUseDataProtectionKeychain as String] as! Bool)
        XCTAssertTrue(f.queries.allSatisfy { ($0[kSecUseAuthenticationContext as String] as? LAContext) === context })
    }

    func testLegacyKeyRemainsUsableAndCreateDoesNotDuplicateIt() throws {
        let f = FakeKeychain()
        let bytes = Data(repeating: 7, count: 32)
        f.items[false] = [kSecValueData as String: bytes]
        let result = try KeychainKey.create(client: f.client)
        XCTAssertEqual(result.0, SymmetricKey(data: bytes))
        XCTAssertEqual(result.1, .loginKeychain)
        XCTAssertTrue(f.additions.isEmpty)
    }

    func testMissingEntitlementUsesExplicitLegacyKeychainAndReopens() throws {
        let f = FakeKeychain()
        f.readErrors[true] = errSecMissingEntitlement
        f.addErrors[true] = errSecMissingEntitlement
        let created = try KeychainKey.create(client: f.client)
        XCTAssertEqual(created.1, .loginKeychain)
        XCTAssertEqual(try KeychainKey.load(client: f.client)?.0, created.0)
        XCTAssertEqual(f.additions.map { $0[kSecUseDataProtectionKeychain as String] as! Bool }, [true, false])
    }

    func testReadErrorsCannotBecomeMissingKeyOrTriggerCreation() throws {
        for status in [errSecUserCanceled, errSecAuthFailed, errSecInteractionNotAllowed, errSecNotAvailable] {
            for dp in [false, true] {
                let f = FakeKeychain(); f.readErrors[dp] = status
                XCTAssertThrowsError(try KeychainKey.create(client: f.client)) {
                    XCTAssertEqual(($0 as? KeychainError)?.status, status)
                }
                XCTAssertTrue(f.additions.isEmpty)
            }
        }
    }

    func testProtectedAddFailureNeverFallsBackToAnotherKey() throws {
        for status in [errSecDuplicateItem, errSecUserCanceled, errSecAuthFailed, errSecInteractionNotAllowed, errSecNotAvailable] {
            let f = FakeKeychain(); f.addErrors[true] = status
            XCTAssertThrowsError(try KeychainKey.create(client: f.client)) {
                XCTAssertEqual(($0 as? KeychainError)?.status, status)
            }
            XCTAssertEqual(f.additions.count, 1)
            XCTAssertNil(f.items[false])
        }
    }

    func testInvalidKeyIsAnErrorWithoutTryingAnotherStore() throws {
        let f = FakeKeychain()
        f.items[false] = [kSecValueData as String: Data(repeating: 1, count: 16)]
        XCTAssertThrowsError(try KeychainKey.create(client: f.client)) {
            XCTAssertEqual($0 as? VaultStorageError, .invalidKey)
        }
        XCTAssertTrue(f.additions.isEmpty)
        XCTAssertEqual(f.queries.count, 1)
    }

    func testExplicitDeleteTargetsBothStoresAndOnlyVaultIdentity() throws {
        let f = FakeKeychain()
        _ = try KeychainKey.create(client: f.client)
        try KeychainKey.delete(client: f.client)
        XCTAssertEqual(f.deletions, [true, false])
        XCTAssertTrue(f.items.isEmpty)
        XCTAssertTrue((f.queries + f.additions).allSatisfy {
            $0[kSecAttrService as String] as? String == KeychainKey.defaultService &&
            $0[kSecAttrAccount as String] as? String == KeychainKey.defaultAccount
        })
    }

    func testInstanceNamespacesCannotLoadOverwriteOrDeleteEachOthersKeys() throws {
        var items: [String:[String:Any]] = [:]
        var touched = [String]()
        func identity(_ query: [String:Any]) -> String {
            "\(query[kSecAttrService as String] as! String)/\(query[kSecAttrAccount as String] as! String)/\(query[kSecUseDataProtectionKeychain as String] as! Bool)"
        }
        let client = KeychainClient(copy: { query in
            let id = identity(query); touched.append(id)
            return items[id].map { (errSecSuccess,$0) } ?? (errSecItemNotFound,nil)
        },add: { query in
            let id = identity(query); touched.append(id)
            guard items[id] == nil else { return errSecDuplicateItem }
            items[id] = query; return errSecSuccess
        },delete: { query in
            let id = identity(query); touched.append(id)
            return items.removeValue(forKey:id) == nil ? errSecItemNotFound : errSecSuccess
        })
        let identities = [KeychainKey(), KeychainKey(service:"local.cargo",account:"store-key"),
                          KeychainKey(service:"local.cargo",account:"credential-key"),
                          KeychainKey(service:"fixture.other",account:"store-key")]
        let keys = try identities.map { try $0.create(client:client).0 }
        for a in keys.indices {
            for b in keys.indices where a != b { XCTAssertNotEqual(keys[a],keys[b]) }
        }
        touched.removeAll()
        try identities[2].delete(client:client)
        XCTAssertEqual(touched,["local.cargo/credential-key/true","local.cargo/credential-key/false"])
        XCTAssertNil(try identities[2].load(client:client))
        for index in [0,1,3] { XCTAssertEqual(try identities[index].create(client:client).0,keys[index]) }
        XCTAssertEqual(items.count,3)
    }

    func testNamespacedFallbackNeverQueriesVaultIdentity() throws {
        let f = FakeKeychain()
        f.readErrors[true] = errSecMissingEntitlement
        f.addErrors[true] = errSecMissingEntitlement
        let key = KeychainKey(service:"local.cargo",account:"credential-key")
        let created = try key.create(client:f.client)
        XCTAssertEqual(created.1,.loginKeychain)
        XCTAssertEqual(try key.load(client:f.client)?.0,created.0)
        XCTAssertTrue((f.queries + f.additions).allSatisfy {
            $0[kSecAttrService as String] as? String == "local.cargo" &&
            $0[kSecAttrAccount as String] as? String == "credential-key"
        })
    }
}
