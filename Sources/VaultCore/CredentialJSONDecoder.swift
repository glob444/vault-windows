import Foundation

/// Fixed errors never interpolate response bytes, keys, values or credentials.
public enum CredentialJSONError: Error, Equatable {
    case malformed, duplicateKey, limitExceeded, typeMismatch, missingValue, requiresByteDecoder
}

/// Strict Decodable without first turning every JSON string into Swift String.
/// Use CredentialBytes for secret fields; String is only for public metadata.
public struct CredentialJSONDecoder {
    public let maximumBytes: Int
    public let maximumDepth: Int
    public init(maximumBytes: Int = 8 * 1024 * 1024, maximumDepth: Int = 64) {
        self.maximumBytes = maximumBytes; self.maximumDepth = maximumDepth
    }
    public func decode<T: Decodable>(_ type: T.Type, from data: Data) throws -> T {
        guard maximumBytes > 0, maximumDepth > 0, data.count <= maximumBytes else { throw CredentialJSONError.limitExceeded }
        var parser = ByteJSONParser(data: data, maximumDepth: maximumDepth)
        defer { parser.erase() }
        let value = try parser.parse()
        defer { value.erase() }
        return try T(from: ByteValueDecoder(value: value, codingPath: []))
    }
}

private indirect enum ByteJSONValue {
    case null, boolean(Bool), number(Data), string(CredentialBytes), array([ByteJSONValue]), object([String: ByteJSONValue])
    func erase() {
        switch self {
        case .string(let bytes): bytes.zeroize()
        case .array(let values): values.forEach { $0.erase() }
        case .object(let values): values.values.forEach { $0.erase() }
        default: break
        }
    }
}

private struct ByteJSONParser {
    private var data: Data
    private var index = 0
    let maximumDepth: Int
    init(data: Data, maximumDepth: Int) {
        self.data = data.withUnsafeBytes { $0.isEmpty ? Data() : Data(bytes: $0.baseAddress!, count: $0.count) }
        self.maximumDepth = maximumDepth
    }
    mutating func erase() { data.resetBytes(in: 0..<data.count); data.removeAll() }
    mutating func parse() throws -> ByteJSONValue {
        let result = try value(depth: 0)
        whitespace()
        guard index == data.count else { throw CredentialJSONError.malformed }
        return result
    }
    private mutating func whitespace() {
        while index < data.count && [9,10,13,32].contains(data[index]) { index += 1 }
    }
    private mutating func take(_ byte: UInt8) -> Bool {
        guard index < data.count, data[index] == byte else { return false }
        index += 1; return true
    }
    private mutating func literal(_ bytes: [UInt8]) throws {
        for byte in bytes { guard take(byte) else { throw CredentialJSONError.malformed } }
    }
    private mutating func value(depth: Int) throws -> ByteJSONValue {
        guard depth <= maximumDepth else { throw CredentialJSONError.limitExceeded }
        whitespace()
        guard index < data.count else { throw CredentialJSONError.malformed }
        switch data[index] {
        case 110: try literal([110,117,108,108]); return .null
        case 116: try literal([116,114,117,101]); return .boolean(true)
        case 102: try literal([102,97,108,115,101]); return .boolean(false)
        case 34: return .string(try string())
        case 91:
            index += 1; whitespace()
            var values: [ByteJSONValue] = []
            if take(93) { return .array(values) }
            while true {
                values.append(try value(depth: depth + 1)); whitespace()
                if take(93) { return .array(values) }
                guard take(44) else { throw CredentialJSONError.malformed }
            }
        case 123:
            index += 1; whitespace()
            var values: [String: ByteJSONValue] = [:]
            if take(125) { return .object(values) }
            while true {
                whitespace()
                let keyBytes = try string()
                // JSON property names are schema metadata, never credential values.
                let key = keyBytes.withBytes { String(bytes: $0, encoding: .utf8) }
                keyBytes.zeroize()
                guard let key else { throw CredentialJSONError.malformed }
                guard values[key] == nil else { throw CredentialJSONError.duplicateKey }
                whitespace(); guard take(58) else { throw CredentialJSONError.malformed }
                values[key] = try value(depth: depth + 1); whitespace()
                if take(125) { return .object(values) }
                guard take(44) else { throw CredentialJSONError.malformed }
            }
        case 45,48...57: return .number(try number())
        default: throw CredentialJSONError.malformed
        }
    }
    private mutating func number() throws -> Data {
        let start = index
        _ = take(45)
        if !take(48) {
            guard index < data.count, (49...57).contains(data[index]) else { throw CredentialJSONError.malformed }
            digits()
        }
        if take(46) {
            let start = index; digits(); guard index > start else { throw CredentialJSONError.malformed }
        }
        if take(101) || take(69) {
            if !take(43) { _ = take(45) }
            let start = index; digits(); guard index > start else { throw CredentialJSONError.malformed }
        }
        guard index - start <= 1024 else { throw CredentialJSONError.limitExceeded }
        return Data(data[start..<index])
    }
    private mutating func digits() { while index < data.count && (48...57).contains(data[index]) { index += 1 } }
    private mutating func hex4() throws -> UInt32 {
        var result: UInt32 = 0
        for _ in 0..<4 {
            guard index < data.count else { throw CredentialJSONError.malformed }
            let byte = data[index]; index += 1
            let digit: UInt32
            switch byte { case 48...57: digit = UInt32(byte - 48); case 65...70: digit = UInt32(byte - 55); case 97...102: digit = UInt32(byte - 87); default: throw CredentialJSONError.malformed }
            result = result << 4 | digit
        }
        return result
    }
    private mutating func string() throws -> CredentialBytes {
        guard take(34) else { throw CredentialJSONError.malformed }
        let start = index
        var end = index
        // Allocate once; decoded UTF-8 cannot exceed this raw JSON string length.
        while end < data.count {
            if data[end] == 34 { break }
            if data[end] == 92 { end += 1 }
            end += 1
        }
        guard end < data.count else { throw CredentialJSONError.malformed }
        var decoded = Data(count: end - start)
        defer { decoded.resetBytes(in: 0..<decoded.count) }
        var count = 0
        try decoded.withUnsafeMutableBytes { (output: UnsafeMutableRawBufferPointer) in
            func append(_ byte: UInt8) { output[count] = byte; count += 1 }
            func scalar(_ value: UInt32) {
                if value <= 0x7f { append(UInt8(value)) }
                else if value <= 0x7ff { append(UInt8(0xc0 | value >> 6)); append(UInt8(0x80 | value & 63)) }
                else if value <= 0xffff { append(UInt8(0xe0 | value >> 12)); append(UInt8(0x80 | value >> 6 & 63)); append(UInt8(0x80 | value & 63)) }
                else { append(UInt8(0xf0 | value >> 18)); append(UInt8(0x80 | value >> 12 & 63)); append(UInt8(0x80 | value >> 6 & 63)); append(UInt8(0x80 | value & 63)) }
            }
            while index < end {
                let byte = data[index]; index += 1
                guard byte >= 32 else { throw CredentialJSONError.malformed }
                if byte != 92 { append(byte); continue }
                guard index < end else { throw CredentialJSONError.malformed }
                let escape = data[index]; index += 1
                switch escape {
                case 34,47,92: append(escape)
                case 98: append(8)
                case 102: append(12)
                case 110: append(10)
                case 114: append(13)
                case 116: append(9)
                case 117:
                    var value = try hex4()
                    if (0xd800...0xdbff).contains(value) {
                        guard take(92), take(117) else { throw CredentialJSONError.malformed }
                        let low = try hex4()
                        guard (0xdc00...0xdfff).contains(low) else { throw CredentialJSONError.malformed }
                        value = 0x10000 + ((value - 0xd800) << 10) + low - 0xdc00
                    } else if (0xdc00...0xdfff).contains(value) { throw CredentialJSONError.malformed }
                    scalar(value)
                default: throw CredentialJSONError.malformed
                }
                guard index <= end else { throw CredentialJSONError.malformed }
            }
        }
        guard Self.validUTF8(decoded.prefix(count)) else { throw CredentialJSONError.malformed }
        index = end + 1
        return decoded.withUnsafeBytes { CredentialBytes(copying: UnsafeRawBufferPointer(rebasing: $0[..<count])) }
    }
    private static func validUTF8(_ bytes: Data.SubSequence) -> Bool {
        var index = bytes.startIndex
        while index < bytes.endIndex {
            let first = bytes[index]; index += 1
            if first < 128 { continue }
            let length: Int, minimum: UInt32
            var scalar: UInt32
            switch first {
            case 0xc2...0xdf: length = 1; minimum = 0x80; scalar = UInt32(first & 31)
            case 0xe0...0xef: length = 2; minimum = 0x800; scalar = UInt32(first & 15)
            case 0xf0...0xf4: length = 3; minimum = 0x10000; scalar = UInt32(first & 7)
            default: return false
            }
            for _ in 0..<length {
                guard index < bytes.endIndex, (0x80...0xbf).contains(bytes[index]) else { return false }
                scalar = scalar << 6 | UInt32(bytes[index] & 63); index += 1
            }
            if scalar < minimum || scalar > 0x10ffff || (0xd800...0xdfff).contains(scalar) { return false }
        }
        return true
    }
}

private struct ByteIndex: CodingKey {
    let intValue: Int?
    let stringValue: String
    init(_ index: Int) { intValue = index; stringValue = "Index \(index)" }
    init?(intValue: Int) { self.init(intValue) }
    init?(stringValue: String) { self.stringValue = stringValue; intValue = nil }
}

private final class ByteValueDecoder: Decoder, CredentialByteDecoding {
    let value: ByteJSONValue
    let codingPath: [CodingKey]
    let userInfo: [CodingUserInfoKey: Any] = [:]
    init(value: ByteJSONValue, codingPath: [CodingKey]) { self.value = value; self.codingPath = codingPath }
    func credentialData() throws -> Data {
        guard case .string(let bytes) = value else { throw CredentialJSONError.typeMismatch }
        return bytes.withBytes { $0.isEmpty ? Data() : Data(bytes: $0.baseAddress!, count: $0.count) }
    }
    func container<Key: CodingKey>(keyedBy type: Key.Type) throws -> KeyedDecodingContainer<Key> {
        guard case .object(let values) = value else { throw CredentialJSONError.typeMismatch }
        return KeyedDecodingContainer(ByteKeyedContainer<Key>(values: values, codingPath: codingPath))
    }
    func unkeyedContainer() throws -> UnkeyedDecodingContainer {
        guard case .array(let values) = value else { throw CredentialJSONError.typeMismatch }
        return ByteUnkeyedContainer(values: values, codingPath: codingPath)
    }
    func singleValueContainer() throws -> SingleValueDecodingContainer { ByteSingleContainer(decoder: self) }
    func unbox<T: Decodable>(_ type: T.Type) throws -> T {
        if type == String.self {
            guard case .string(let bytes) = value, let result = bytes.withBytes({ String(bytes: $0, encoding: .utf8) }) else { throw CredentialJSONError.typeMismatch }
            return result as! T
        }
        if type == Bool.self {
            guard case .boolean(let value) = value else { throw CredentialJSONError.typeMismatch }; return value as! T
        }
        if [Double.self, Float.self, Int.self, Int8.self, Int16.self, Int32.self, Int64.self,
            UInt.self, UInt8.self, UInt16.self, UInt32.self, UInt64.self].contains(where: { $0 == type }) {
            guard case .number(let bytes) = value else { throw CredentialJSONError.typeMismatch }
            // This input is already restricted to JSON number grammar: no secret
            // string reaches Foundation, while integer range/exponent semantics agree.
            do { return try JSONDecoder().decode(type, from: bytes) }
            catch { throw CredentialJSONError.typeMismatch }
        }
        return try T(from: self)
    }
}

private struct ByteKeyedContainer<Key: CodingKey>: KeyedDecodingContainerProtocol {
    let values: [String: ByteJSONValue]
    let codingPath: [CodingKey]
    var allKeys: [Key] { values.keys.compactMap(Key.init(stringValue:)) }
    func contains(_ key: Key) -> Bool { values[key.stringValue] != nil }
    private func child(_ key: Key) throws -> ByteValueDecoder {
        guard let value = values[key.stringValue] else { throw CredentialJSONError.missingValue }
        return ByteValueDecoder(value: value, codingPath: codingPath + [key])
    }
    func decodeNil(forKey key: Key) throws -> Bool { if case .null = try child(key).value { return true }; return false }
    func decode<T: Decodable>(_ type: T.Type, forKey key: Key) throws -> T { try child(key).unbox(type) }
    func nestedContainer<NestedKey: CodingKey>(keyedBy type: NestedKey.Type, forKey key: Key) throws -> KeyedDecodingContainer<NestedKey> { try child(key).container(keyedBy: type) }
    func nestedUnkeyedContainer(forKey key: Key) throws -> UnkeyedDecodingContainer { try child(key).unkeyedContainer() }
    func superDecoder() throws -> Decoder { ByteValueDecoder(value: values["super"] ?? .null, codingPath: codingPath + [ByteIndex(stringValue: "super")!]) }
    func superDecoder(forKey key: Key) throws -> Decoder { try child(key) }
}

private struct ByteUnkeyedContainer: UnkeyedDecodingContainer {
    let values: [ByteJSONValue]
    let codingPath: [CodingKey]
    var currentIndex = 0
    var count: Int? { values.count }
    var isAtEnd: Bool { currentIndex == values.count }
    private func child() throws -> ByteValueDecoder {
        guard !isAtEnd else { throw CredentialJSONError.missingValue }
        return ByteValueDecoder(value: values[currentIndex], codingPath: codingPath + [ByteIndex(currentIndex)])
    }
    mutating func decodeNil() throws -> Bool {
        if case .null = try child().value { currentIndex += 1; return true }; return false
    }
    mutating func decode<T: Decodable>(_ type: T.Type) throws -> T {
        let result = try child().unbox(type); currentIndex += 1; return result
    }
    mutating func nestedContainer<NestedKey: CodingKey>(keyedBy type: NestedKey.Type) throws -> KeyedDecodingContainer<NestedKey> {
        let result = try child().container(keyedBy: type); currentIndex += 1; return result
    }
    mutating func nestedUnkeyedContainer() throws -> UnkeyedDecodingContainer {
        let result = try child().unkeyedContainer(); currentIndex += 1; return result
    }
    mutating func superDecoder() throws -> Decoder { let result = try child(); currentIndex += 1; return result }
}

private struct ByteSingleContainer: SingleValueDecodingContainer {
    let decoder: ByteValueDecoder
    var codingPath: [CodingKey] { decoder.codingPath }
    func decodeNil() -> Bool { if case .null = decoder.value { return true }; return false }
    func decode<T: Decodable>(_ type: T.Type) throws -> T { try decoder.unbox(type) }
}
