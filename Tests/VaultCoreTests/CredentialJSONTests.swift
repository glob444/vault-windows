import XCTest
@testable import VaultCore

final class CredentialJSONTests: XCTestCase {
    struct Account: Decodable {
        let label: String
        let token: CredentialBytes
        let enabled: Bool
        let count: Int
        let optional: CredentialBytes?
    }
    func testOwnedCopiesEraseBeforeReleaseAndNeverDescribeBytes() throws {
        var source = Data("SYNTHETIC-CREDENTIAL-CANARY".utf8)
        var erasures = 0
        var bytes: CredentialBytes? = CredentialBytes(copying: source, afterErasure: {
            XCTAssertTrue($0.allSatisfy { $0 == 0 }); erasures += 1
        })
        source.resetBytes(in: 0..<source.count)
        XCTAssertEqual(bytes!.withBytes { Data($0) }, Data("SYNTHETIC-CREDENTIAL-CANARY".utf8))
        XCTAssertFalse(String(describing: bytes!).contains("CANARY"))
        XCTAssertFalse(String(reflecting: bytes!).contains("CANARY"))
        XCTAssertTrue(Mirror(reflecting: bytes!).children.isEmpty)
        bytes!.zeroize(); bytes!.zeroize(); XCTAssertEqual(erasures, 1)
        XCTAssertEqual(bytes!.count, 0); bytes = nil; XCTAssertEqual(erasures, 1)
        var released = false
        var deinitialized: CredentialBytes? = CredentialBytes(copying: Data(repeating: 4, count: 64), afterErasure: {
            XCTAssertTrue($0.allSatisfy { $0 == 0 }); released = true
        })
        XCTAssertEqual(deinitialized?.count, 64)
        deinitialized = nil; XCTAssertTrue(released)
    }
    func testSecretEscapesStayBytesAndPublicMetadataDecodesNormally() throws {
        let input = Data(#"{"label":"café 🚀","token":"CANARY\u002dTOKEN\/\"\\\b\f\n\r\t\u0000\ud83d\ude80","enabled":true,"count":3,"optional":null,"unknown":{"secret":"IGNORED-CANARY"}}"#.utf8)
        let value = try CredentialJSONDecoder().decode(Account.self, from: input)
        defer { value.token.zeroize() }
        XCTAssertEqual(value.label, "café 🚀"); XCTAssertTrue(value.enabled)
        XCTAssertEqual(value.count, 3); XCTAssertNil(value.optional)
        XCTAssertEqual(value.token.withBytes { Data($0) }, Data("CANARY-TOKEN/\"\\\u{8}\u{c}\n\r\t\0🚀".utf8))
        XCTAssertEqual(input.first, 123, "Decoding must not mutate its caller's input")
        XCTAssertThrowsError(try JSONDecoder().decode(Account.self, from: input)) {
            XCTAssertEqual($0 as? CredentialJSONError, .requiresByteDecoder)
        }
    }
    func testTopLevelNestedOptionalArrayAndDictionaryValues() throws {
        let decoder = CredentialJSONDecoder()
        let token = try decoder.decode(CredentialBytes.self, from: Data(#""CANARY""#.utf8))
        defer { token.zeroize() }
        XCTAssertEqual(token.withBytes { Data($0) }, Data("CANARY".utf8))
        let values = try decoder.decode([CredentialBytes?].self, from: Data(#"["A",null,"B",""]"#.utf8))
        defer { values.compactMap { $0 }.forEach { $0.zeroize() } }
        XCTAssertEqual(values.map { $0?.count }, [1,nil,1,0])
        let object = try decoder.decode([String:[Int?]].self, from: Data(#"{"a":[1,null,2],"b":[]}"#.utf8))
        XCTAssertEqual(object, ["a":[1,nil,2],"b":[]])
        XCTAssertNil(try decoder.decode(String?.self, from: Data("null".utf8)))
    }
    func testMalformedJSONAndDuplicateKeysNeverEchoInput() {
        let invalid = ["", " ", "{}x", "[1,]", "{\"a\":1,}", "{\"a\":1,\"a\":2}",
            #"{"a":1,"\u0061":2}"#, "[01]", "[-]", "[1.]", "[1e+]", "[+1]", "[NaN]", "[Infinity]",
            #""CANARY\q""#, #""CANARY\uD800""#, #""CANARY\uDC00""#, #""CANARY\uD800\u1234""#,
            #""CANARY\u12""#, "\"CANARY\n\"", "\"unfinished"]
        for input in invalid {
            XCTAssertThrowsError(try CredentialJSONDecoder().decode(Ignored.self, from: Data(input.utf8))) {
                XCTAssertTrue($0 is CredentialJSONError)
                XCTAssertFalse(String(describing: $0).contains("CANARY"))
                XCTAssertFalse(String(reflecting: $0).contains("CANARY"))
            }
        }
        for malformed: [UInt8] in [[34,0xc0,0x80,34],[34,0xed,0xa0,0x80,34],[34,0xf4,0x90,0x80,0x80,34],[34,0x80,34],[34,0xe2,0x82,34]] {
            XCTAssertThrowsError(try CredentialJSONDecoder().decode(CredentialBytes.self, from: Data(malformed)))
        }
    }
    func testTypeMismatchOverflowAndMissingValuesAreBounded() {
        let decoder = CredentialJSONDecoder()
        for input in ["null", "42", "true", "[]", "{}"] {
            XCTAssertThrowsError(try decoder.decode(CredentialBytes.self, from: Data(input.utf8))) {
                XCTAssertEqual($0 as? CredentialJSONError, .typeMismatch)
            }
        }
        for input in ["128", "-129", "1.5", "1e9999", #""CANARY""#, "true"] {
            XCTAssertThrowsError(try decoder.decode(Int8.self, from: Data(input.utf8)))
        }
        XCTAssertThrowsError(try decoder.decode(Account.self, from: Data("{}".utf8))) {
            XCTAssertEqual($0 as? CredentialJSONError, .missingValue)
        }
    }
    func testNumericSemanticsAgreeWithFoundationAtBoundaries() throws {
        let decoder = CredentialJSONDecoder()
        for source in ["0", "-0", "1", "-5", "1.0", "1e2", "9223372036854775807", "-9223372036854775808"] {
            let input = Data(source.utf8)
            XCTAssertEqual(try decoder.decode(Int64.self, from: input), try JSONDecoder().decode(Int64.self, from: input))
        }
        let input = Data("18446744073709551615".utf8)
        XCTAssertEqual(try decoder.decode(UInt64.self, from: input), UInt64.max)
        XCTAssertEqual(try decoder.decode(Double.self, from: Data("-1.25e-3".utf8)), -0.00125)
        XCTAssertEqual(try decoder.decode(Float.self, from: Data("1.5".utf8)), 1.5)
    }
    func testDepthAndByteLimitsApplyEvenToIgnoredValues() {
        XCTAssertThrowsError(try CredentialJSONDecoder(maximumBytes: 3).decode(Ignored.self, from: Data("[0,1]".utf8))) {
            XCTAssertEqual($0 as? CredentialJSONError, .limitExceeded)
        }
        XCTAssertThrowsError(try CredentialJSONDecoder(maximumDepth: 2).decode(Ignored.self, from: Data("[[[0]]]".utf8))) {
            XCTAssertEqual($0 as? CredentialJSONError, .limitExceeded)
        }
        XCTAssertThrowsError(try CredentialJSONDecoder().decode(Ignored.self, from: Data(("1" + String(repeating: "0", count: 1024)).utf8))) {
            XCTAssertEqual($0 as? CredentialJSONError, .limitExceeded)
        }
    }
    func testStandardMetadataStructsAndUnicodeMatchFoundation() throws {
        struct Metadata: Codable, Equatable { let id: UUID; let words: [String]; let numbers: [Double]; let flag: Bool }
        let expected = Metadata(id: UUID(), words: ["", "a\"b", "é", "مرحبا", "🚀", "\0", "\\/"], numbers: [0, -2, 0.5, 1e5], flag: false)
        let input = try JSONEncoder().encode(expected)
        XCTAssertEqual(try CredentialJSONDecoder().decode(Metadata.self, from: input), expected)
    }
    private struct Ignored: Decodable { init(from decoder: Decoder) throws {} }
}
