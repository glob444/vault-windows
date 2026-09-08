import Foundation

/// Just enough protobuf to talk to Steam's IAuthenticationService: varints,
/// fixed64 and length-delimited fields, no schema.
public struct ProtobufWriter {
    public private(set) var data = Data()
    public init() {}

    public mutating func varint(_ field: Int, _ value: UInt64) {
        tag(field, wire: 0); writeVarint(value)
    }
    public mutating func bool(_ field: Int, _ value: Bool) { varint(field, value ? 1 : 0) }
    public mutating func fixed64(_ field: Int, _ value: UInt64) {
        tag(field, wire: 1)
        var v = value.littleEndian
        data.append(Data(bytes: &v, count: 8))
    }
    public mutating func bytes(_ field: Int, _ value: Data) {
        tag(field, wire: 2); writeVarint(UInt64(value.count)); data.append(value)
    }
    public mutating func string(_ field: Int, _ value: String) { bytes(field, Data(value.utf8)) }
    public mutating func message(_ field: Int, _ nested: ProtobufWriter) { bytes(field, nested.data) }

    private mutating func tag(_ field: Int, wire: UInt64) { writeVarint(UInt64(field) << 3 | wire) }
    private mutating func writeVarint(_ value: UInt64) {
        var v = value
        while v >= 0x80 { data.append(UInt8(v & 0x7F) | 0x80); v >>= 7 }
        data.append(UInt8(v))
    }
}

public enum ProtobufValue: Equatable, Sendable {
    case varint(UInt64)
    case fixed64(UInt64)
    case fixed32(UInt32)
    case bytes(Data)
}

public struct ProtobufReader {
    public let fields: [Int: [ProtobufValue]]

    public init(_ data: Data) throws {
        var fields: [Int: [ProtobufValue]] = [:]
        var i = data.startIndex
        func varint() throws -> UInt64 {
            var result: UInt64 = 0, shift: UInt64 = 0
            while true {
                guard i < data.endIndex, shift < 64 else { throw ProtobufError.truncated }
                let b = data[i]; i += 1
                result |= UInt64(b & 0x7F) << shift
                if b & 0x80 == 0 { return result }
                shift += 7
            }
        }
        while i < data.endIndex {
            let key = try varint()
            let field = Int(key >> 3), wire = key & 7
            let value: ProtobufValue
            switch wire {
            case 0: value = .varint(try varint())
            case 1:
                guard data.distance(from: i, to: data.endIndex) >= 8 else { throw ProtobufError.truncated }
                value = .fixed64(data[i..<i + 8].reduce(0) { $0 >> 8 | UInt64($1) << 56 }); i += 8
            case 2:
                let n = Int(try varint())
                guard data.distance(from: i, to: data.endIndex) >= n else { throw ProtobufError.truncated }
                value = .bytes(Data(data[i..<i + n])); i += n
            case 5:
                guard data.distance(from: i, to: data.endIndex) >= 4 else { throw ProtobufError.truncated }
                value = .fixed32(data[i..<i + 4].reduce(0) { $0 >> 8 | UInt32($1) << 24 }); i += 4
            default: throw ProtobufError.badWireType(Int(wire))
            }
            fields[field, default: []].append(value)
        }
        self.fields = fields
    }

    public func uint64(_ field: Int) -> UInt64? {
        switch fields[field]?.last { case .varint(let v)?, .fixed64(let v)?: return v; default: return nil }
    }
    public func bool(_ field: Int) -> Bool? { uint64(field).map { $0 != 0 } }
    public func float(_ field: Int) -> Float? {
        if case .fixed32(let v)? = fields[field]?.last { return Float(bitPattern: v) }
        return nil
    }
    public func data(_ field: Int) -> Data? {
        if case .bytes(let d)? = fields[field]?.last { return d }
        return nil
    }
    public func string(_ field: Int) -> String? { data(field).flatMap { String(data: $0, encoding: .utf8) } }
    public func messages(_ field: Int) -> [ProtobufReader] {
        (fields[field] ?? []).compactMap { if case .bytes(let d) = $0 { return try? ProtobufReader(d) }; return nil }
    }
}

public enum ProtobufError: Error, Equatable { case truncated, badWireType(Int) }
