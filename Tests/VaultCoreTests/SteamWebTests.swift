import XCTest
import Security
@testable import VaultCore

final class SteamWebTests: XCTestCase {
    func testProtobufRoundTrip() throws {
        var w = ProtobufWriter()
        w.varint(1, 300)
        w.fixed64(2, 76561198000000001)
        w.string(3, "héllo")
        w.bytes(4, Data([1, 2, 3]))
        var nested = ProtobufWriter(); nested.varint(1, 3); nested.string(2, "x")
        w.message(5, nested); w.message(5, nested)
        w.bool(6, true)
        let r = try ProtobufReader(w.data)
        XCTAssertEqual(r.uint64(1), 300)
        XCTAssertEqual(r.uint64(2), 76561198000000001)
        XCTAssertEqual(r.string(3), "héllo")
        XCTAssertEqual(r.data(4), Data([1, 2, 3]))
        XCTAssertEqual(r.messages(5).count, 2)
        XCTAssertEqual(r.messages(5)[1].string(2), "x")
        XCTAssertEqual(r.bool(6), true)
        XCTAssertNil(r.uint64(9))
        // Known encoding: field 1 varint 150 -> 08 96 01
        var k = ProtobufWriter(); k.varint(1, 150)
        XCTAssertEqual([UInt8](k.data), [0x08, 0x96, 0x01])
        // fixed32 float
        let f = try ProtobufReader(Data([0x1D, 0x00, 0x00, 0xA0, 0x40]))
        XCTAssertEqual(f.float(3), 5.0)
        XCTAssertThrowsError(try ProtobufReader(Data([0x0A, 0x05, 0x01])))
    }

    func testRSAEncryptsWithHexKey() throws {
        let attrs: [CFString: Any] = [kSecAttrKeyType: kSecAttrKeyTypeRSA, kSecAttrKeySizeInBits: 2048]
        var err: Unmanaged<CFError>?
        let priv = SecKeyCreateRandomKey(attrs as CFDictionary, &err)!
        let pub = SecKeyCopyPublicKey(priv)!
        let der = SecKeyCopyExternalRepresentation(pub, &err)! as Data
        // PKCS#1 RSAPublicKey: SEQUENCE { INTEGER n, INTEGER e }
        var i = der.startIndex
        func len() -> Int {
            let b = der[i]; i += 1
            if b < 0x80 { return Int(b) }
            var n = 0; for _ in 0..<Int(b & 0x7F) { n = n << 8 | Int(der[i]); i += 1 }; return n
        }
        XCTAssertEqual(der[i], 0x30); i += 1; _ = len()
        XCTAssertEqual(der[i], 0x02); i += 1; let nl = len(); let n = der[i..<i + nl]; i += nl
        XCTAssertEqual(der[i], 0x02); i += 1; let el = len(); let e = der[i..<i + el]
        let hex = { (d: Data) in d.map { String(format: "%02x", $0) }.joined() }
        let cipher = try RSA.encryptPKCS1(Data("s3cret pass".utf8), modulusHex: hex(Data(n)), exponentHex: hex(Data(e)))
        XCTAssertEqual(cipher.count, 256)
        let plain = SecKeyCreateDecryptedData(priv, .rsaEncryptionPKCS1, cipher as CFData, &err)! as Data
        XCTAssertEqual(String(decoding: plain, as: UTF8.self), "s3cret pass")
    }

    func testConfirmationKeyMatchesSteamTotp() {
        let secret = Data(base64Encoded: "AAECAwQFBgcICQoLDA0ODxAREhMU")!
        XCTAssertEqual(SteamGuard.confirmationKey(identitySecret: secret, time: 1_700_000_000, tag: "conf"), "+DG/1Un4IQLxCSbXJx7blqbyeaI=")
        XCTAssertEqual(SteamGuard.confirmationKey(identitySecret: secret, time: 1_700_000_000, tag: "accept"), "vifPm7tFKRT76KU8XYP+RoYINGA=")
        XCTAssertEqual(SteamGuard.deviceID(steamID: "76561198000000001"), "android:ca748b58-133d-73d0-adcd-109baa02c0fa")
    }

    func testQueryEncodingAndCookies() {
        let s = WebSession(steamID: "76561198000000001", accessToken: "eyJ.abc.def", refreshToken: "r", sessionID: "0123456789abcdef01234567")
        let c = SteamConfirmations(session: s, identitySecret: Data(base64Encoded: "AAECAwQFBgcICQoLDA0ODxAREhMU")!, deviceID: "android:ca748b58-133d-73d0-adcd-109baa02c0fa")
        let q = SteamHTTP.formEncode(c.queryItems(tag: "conf", time: 1_700_000_000))
        XCTAssertEqual(q, "p=android%3Aca748b58-133d-73d0-adcd-109baa02c0fa&a=76561198000000001&k=%2BDG%2F1Un4IQLxCSbXJx7blqbyeaI%3D&t=1700000000&m=react&tag=conf")
        XCTAssertTrue(s.cookieHeader.hasPrefix("steamLoginSecure=76561198000000001%7C%7CeyJ.abc.def; sessionid=0123456789abcdef01234567; mobileClient=android;"))
    }

    func testWebsiteCookiesOmitMobileFlagsAndKeepExistingMobileDefault() {
        let session = WebSession(steamID: "76561198000000001", accessToken: "SYNTHETIC-ACCESS", refreshToken: "SYNTHETIC-REFRESH", sessionID: "0123456789abcdef01234567")
        let website = "steamLoginSecure=76561198000000001%7C%7CSYNTHETIC-ACCESS; sessionid=0123456789abcdef01234567; Steam_Language=english"
        XCTAssertEqual(session.cookieHeader(mobile: false), website)
        XCTAssertEqual(session.cookieHeader, session.cookieHeader(mobile: true))
        XCTAssertTrue(session.cookieHeader.contains("; mobileClient=android; mobileClientVersion=777777 3.6.4;"))
        XCTAssertFalse(session.cookieHeader(mobile: false).contains("mobileClient"))
        XCTAssertFalse(session.cookieHeader.contains("SYNTHETIC-REFRESH"))
    }

    func testJWTExpiryAndSubject() {
        // {"iss":"steam","sub":"76561198000000001","exp":1900000000}
        let payload = Data(#"{"iss":"steam","sub":"76561198000000001","exp":1900000000}"#.utf8).base64EncodedString()
            .replacingOccurrences(of: "=", with: "").replacingOccurrences(of: "+", with: "-").replacingOccurrences(of: "/", with: "_")
        let token = "eyJ0eXAiOiJKV1QifQ.\(payload).sig"
        XCTAssertEqual(JWT.subject(token), "76561198000000001")
        XCTAssertEqual(JWT.expiry(token), Date(timeIntervalSince1970: 1_900_000_000))
        let s = WebSession(steamID: "1", accessToken: token, refreshToken: token)
        XCTAssertFalse(s.refreshTokenExpired)
        XCTAssertFalse(s.accessTokenStale)
        let old = WebSession(steamID: "1", accessToken: token, refreshToken: token, accessTokenSetAt: Date().addingTimeInterval(-3600))
        XCTAssertTrue(old.accessTokenStale)
        XCTAssertTrue(WebSession(steamID: "1", accessToken: "bad", refreshToken: "bad").refreshTokenExpired)
    }

    func testConfirmationListParsing() throws {
        let json = #"""
        {"success":true,"conf":[
          {"type":2,"type_name":"Trade Offer","id":"15000000001","creator_id":"7000000001","nonce":"12345678901234567890",
           "creation_time":1700000000,"cancel":"Cancel","accept":"Accept","icon":"https://x/y.jpg","multi":false,
           "headline":"Partner Name","summary":["You will give up your Mann Co. Key","You will receive 60 Refined Metal"]},
          {"type":3,"id":15000000002,"nonce":222,"creator_id":9,"headline":"Sell - Key","summary":[]}
        ]}
        """#
        let list = try Confirmation.parseList(Data(json.utf8))
        XCTAssertEqual(list.count, 2)
        XCTAssertEqual(list[0].kind, .trade)
        XCTAssertEqual(list[0].id, "15000000001")
        XCTAssertEqual(list[0].nonce, "12345678901234567890")
        XCTAssertEqual(list[0].creatorID, "7000000001")
        XCTAssertEqual(list[0].summary.count, 2)
        XCTAssertEqual(list[0].creationTime, Date(timeIntervalSince1970: 1_700_000_000))
        XCTAssertEqual(list[1].kind, .marketListing)
        XCTAssertEqual(list[1].id, "15000000002")
        XCTAssertEqual(list[1].nonce, "222")
        XCTAssertThrowsError(try Confirmation.parseList(Data(#"{"success":false,"needauth":true}"#.utf8))) {
            XCTAssertEqual($0 as? SteamWebError, .sessionExpired)
        }
        XCTAssertThrowsError(try Confirmation.parseList(Data(#"{"success":false,"message":"Oops"}"#.utf8))) {
            XCTAssertEqual($0 as? SteamWebError, .steam("Oops"))
        }
    }

    func testAccountWithoutSessionStillDecodes() throws {
        // Documents saved before webSession existed must still open.
        let json = #"{"id":"6F9619FF-8B86-D011-B42D-00C04FC964FF","displayName":"A","login":"a","password":"","archived":false,"agentVisible":false,"fields":[],"notes":"","attachments":[],"createdAt":0,"updatedAt":0}"#
        let a = try JSONDecoder().decode(Account.self, from: Data(json.utf8))
        XCTAssertNil(a.webSession)
    }
}
