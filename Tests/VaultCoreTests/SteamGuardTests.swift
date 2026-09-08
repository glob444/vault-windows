import XCTest
@testable import VaultCore

/// Vectors were produced with steam-totp (the engine's reference library)
/// from an invented 20-byte secret. No real account data is involved.
final class SteamGuardTests: XCTestCase {
    let shared = Data(base64Encoded: "AAECAwQFBgcICQoLDA0ODxAREhM=")!
    let identity = Data(base64Encoded: "yMfGxcTDwsHAv769vLu6ubi3trU=")!

    func testCodeMatchesReference() {
        XCTAssertEqual(SteamGuard.code(sharedSecret: shared, time: 1_700_000_000), "7MQGM")
        XCTAssertEqual(SteamGuard.code(sharedSecret: shared, time: 1_700_000_029), "MQV58")
        XCTAssertEqual(SteamGuard.code(sharedSecret: shared, time: 1_700_000_030), "MQV58")
        XCTAssertEqual(SteamGuard.code(sharedSecret: shared, time: 0), "YFG53")
    }

    func testBase64Entry() {
        XCTAssertEqual(SteamGuard.code(sharedSecretBase64: "AAECAwQFBgcICQoLDA0ODxAREhM=", time: 1_700_000_000), "7MQGM")
        XCTAssertNil(SteamGuard.code(sharedSecretBase64: "not base64!", time: 0))
    }

    func testSecondsRemaining() {
        XCTAssertEqual(SteamGuard.secondsRemaining(at: 1_700_000_020), 20)
        XCTAssertEqual(SteamGuard.secondsRemaining(at: 1_700_000_039), 1)
        XCTAssertEqual(SteamGuard.secondsRemaining(at: 1_700_000_040), 30)
    }

    func testConfirmationKeyMatchesReference() {
        XCTAssertEqual(SteamGuard.confirmationKey(identitySecret: identity, time: 1_700_000_000, tag: "allow"),
                       "GgM7FKNAmMRlh2qMP4FjCKizXg0=")
        XCTAssertEqual(SteamGuard.confirmationKey(identitySecret: identity, time: 1_700_000_000, tag: "conf"),
                       "iFAehV1PaEut2Sb3UwCDrxPAAZg=")
    }

    func testDeviceID() {
        XCTAssertEqual(SteamGuard.deviceID(steamID: "76561198000000001"), "android:ca748b58-133d-73d0-adcd-109baa02c0fa")
    }

    func testMaFileParsingIsLenient() throws {
        let numeric = #"{"account_name":"sample","shared_secret":"AAECAwQFBgcICQoLDA0ODxAREhM=","identity_secret":"yMfGxcTDwsHAv769vLu6ubi3trU=","Session":{"SteamID":76561198000000001}}"#
        let m = try MaFile.parse(Data(numeric.utf8))
        XCTAssertEqual(m.accountName, "sample")
        XCTAssertEqual(m.steamID, "76561198000000001")

        let stringy = #"{"account_name":"sample","shared_secret":"a","identity_secret":"b","steamid":"76561198000000002"}"#
        XCTAssertEqual(try MaFile.parse(Data(stringy.utf8)).steamID, "76561198000000002")
    }
}
