import Foundation

public enum CredentialHTTPError: Error, Equatable {
    case invalidRequest, erased, invalidResponse
}

/// Header names are public metadata; values can contain credentials.
public struct CredentialHTTPHeader: Sendable, CustomStringConvertible, CustomReflectable {
    public let name: String
    public let value: CredentialBytes
    public init(_ name: String, value: CredentialBytes) { self.name = name; self.value = value }
    public var description: String { "<CredentialHTTPHeader: redacted>" }
    public var customMirror: Mirror { Mirror(self, children: [:]) }
}

extension CredentialBytes {
    func independentCopy() -> CredentialBytes { withBytes { CredentialBytes(copying: $0) } }

    /// Allocate once, before copying secrets; growing Data can leave old allocations.
    static func joined(_ parts: [CredentialBytes]) -> CredentialBytes {
        let copies = parts.map { $0.independentCopy() }
        defer { copies.forEach { $0.zeroize() } }
        var data = Data(count: copies.reduce(0) { $0 + $1.count })
        defer { data.resetBytes(in: 0..<data.count) }
        data.withUnsafeMutableBytes { (destination: UnsafeMutableRawBufferPointer) in
            var offset = 0
            for part in copies {
                part.withBytes { bytes in
                    if !bytes.isEmpty { destination.baseAddress!.advanced(by: offset).copyMemory(from: bytes.baseAddress!, byteCount: bytes.count) }
                    offset += bytes.count
                }
            }
        }
        return CredentialBytes(copying: data)
    }

    /// C borrows an independently owned, terminated copy only for this call.
    func withCString<T>(_ body: (UnsafePointer<CChar>) throws -> T) rethrows -> T {
        var terminated = withBytes { bytes -> Data in
            var result = Data(count: bytes.count + 1)
            result.withUnsafeMutableBytes { target in
                if !bytes.isEmpty { target.baseAddress!.copyMemory(from: bytes.baseAddress!, byteCount: bytes.count) }
            }
            return result
        }
        defer { terminated.resetBytes(in: 0..<terminated.count) }
        return try terminated.withUnsafeBytes { try body($0.baseAddress!.assumingMemoryBound(to: CChar.self)) }
    }
}

/// No Foundation URL or header dictionary ever receives the query or header secrets.
/// The base URL must contain public endpoint metadata only, without a query.
public final class CredentialHTTPRequest: @unchecked Sendable, CustomStringConvertible, CustomReflectable {
    private let mutex = NSLock()
    private var erased = false
    let urlBytes: CredentialBytes
    let headerBytes: CredentialBytes
    let bodyBytes: CredentialBytes
    let hasBody: Bool
    let method: String
    let timeoutMilliseconds: Int

    public init(url: URL, query: CredentialBytes? = nil, method: String = "GET",
                headers: [CredentialHTTPHeader] = [], body: CredentialBytes? = nil,
                timeout: TimeInterval = 30) throws {
        guard url.scheme == "https", url.host != nil, url.user == nil, url.password == nil,
              url.query == nil, url.fragment == nil, !method.isEmpty,
              method.utf8.allSatisfy(Self.isToken), timeout.isFinite, timeout > 0,
              url.absoluteString.utf8.count <= 65_536, headers.count <= 256 else { throw CredentialHTTPError.invalidRequest }
        let queryCopy = query?.independentCopy()
        defer { queryCopy?.zeroize() }
        guard (queryCopy?.count ?? 0) <= 65_536,
              queryCopy?.withBytes({ $0.allSatisfy { (33...126).contains($0) && $0 != 35 } }) ?? true else { throw CredentialHTTPError.invalidRequest }
        var parts = [CredentialBytes(copying: Data(url.absoluteString.utf8))]
        if let queryCopy { parts.append(CredentialBytes(copying: Data([63]))); parts.append(queryCopy) }
        urlBytes = CredentialBytes.joined(parts)
        defer { parts.forEach { $0.zeroize() } }
        var headerParts: [CredentialBytes] = []
        defer { headerParts.forEach { $0.zeroize() } }
        var total = 0
        for header in headers {
            let value = header.value.independentCopy()
            guard !header.name.isEmpty, header.name.utf8.allSatisfy(Self.isToken),
                  !["host", "proxy-authorization", "content-length", "transfer-encoding"].contains(header.name.lowercased()),
                  value.withBytes({ $0.allSatisfy { $0 != 0 && $0 != 10 && $0 != 13 } }) else {
                value.zeroize(); throw CredentialHTTPError.invalidRequest
            }
            total += header.name.utf8.count + value.count + 3
            guard total <= 128 * 1024 else { value.zeroize(); throw CredentialHTTPError.invalidRequest }
            headerParts += [CredentialBytes(copying: Data((header.name + ": ").utf8)), value, CredentialBytes(copying: Data([10]))]
        }
        headerBytes = CredentialBytes.joined(headerParts)
        bodyBytes = body?.independentCopy() ?? CredentialBytes(copying: Data())
        guard bodyBytes.count <= 8 * 1024 * 1024 else { throw CredentialHTTPError.invalidRequest }
        hasBody = body != nil; self.method = method
        timeoutMilliseconds = Int(max(100, min(30_000, timeout * 1000)))
    }
    private init(snapshot: CredentialHTTPRequest) {
        urlBytes = snapshot.urlBytes.independentCopy(); headerBytes = snapshot.headerBytes.independentCopy()
        bodyBytes = snapshot.bodyBytes.independentCopy(); hasBody = snapshot.hasBody
        method = snapshot.method; timeoutMilliseconds = snapshot.timeoutMilliseconds
    }
    func snapshot() throws -> CredentialHTTPRequest {
        mutex.lock(); defer { mutex.unlock() }
        guard !erased else { throw CredentialHTTPError.erased }
        return CredentialHTTPRequest(snapshot: self)
    }
    public func zeroize() {
        mutex.lock(); defer { mutex.unlock() }
        erased = true; urlBytes.zeroize(); headerBytes.zeroize(); bodyBytes.zeroize()
    }
    deinit { zeroize() }
    private static func isToken(_ byte: UInt8) -> Bool {
        (48...57).contains(byte) || (65...90).contains(byte) || (97...122).contains(byte) ||
        [33,35,36,37,38,39,42,43,45,46,94,95,96,124,126].contains(byte)
    }
    public var description: String { "<CredentialHTTPRequest: redacted>" }
    public var customMirror: Mirror { Mirror(self, children: [:]) }
}

/// Raw response headers preserve separate Set-Cookie fields and interim blocks.
public final class CredentialHTTPResponse: Sendable, CustomStringConvertible, CustomReflectable {
    public let statusCode: Int
    public let body: CredentialBytes
    public let headers: CredentialBytes
    init(statusCode: Int, body: CredentialBytes, headers: CredentialBytes) {
        self.statusCode = statusCode; self.body = body; self.headers = headers
    }
    public func zeroize() { body.zeroize(); headers.zeroize() }
    deinit { zeroize() }
    public var description: String { "<CredentialHTTPResponse: redacted>" }
    public var customMirror: Mirror { Mirror(self, children: [:]) }

    /// Extract only the final HTTP block, keeping duplicate values as bytes.
    public func headerValues(named name: String) throws -> [CredentialBytes] {
        let target = Array(name.lowercased().utf8)
        return try headers.withBytes { bytes in
            var values: [CredentialBytes] = [], start = 0, inBlock = false
            do {
                while start < bytes.count {
                    var end = start
                    while end + 1 < bytes.count && !(bytes[end] == 13 && bytes[end + 1] == 10) { end += 1 }
                    guard end + 1 < bytes.count else { throw CredentialHTTPError.invalidResponse }
                    let line = UnsafeRawBufferPointer(rebasing: bytes[start..<end])
                    start = end + 2
                    if line.starts(with: [72,84,84,80,47]) {
                        values.forEach { $0.zeroize() }; values.removeAll(); inBlock = true; continue
                    }
                    if line.isEmpty { inBlock = false; continue }
                    guard inBlock else { continue } // Trailers cannot set response cookies.
                    guard let colon = line.firstIndex(of: 58), colon > 0 else { throw CredentialHTTPError.invalidResponse }
                    let matches = colon == target.count && (0..<colon).allSatisfy {
                        let byte = line[$0]; return ((65...90).contains(byte) ? byte + 32 : byte) == target[$0]
                    }
                    if matches {
                        var first = colon + 1, last = line.count
                        while first < last && (line[first] == 32 || line[first] == 9) { first += 1 }
                        while last > first && (line[last - 1] == 32 || line[last - 1] == 9) { last -= 1 }
                        values.append(CredentialBytes(copying: UnsafeRawBufferPointer(rebasing: line[first..<last])))
                    }
                }
                return values
            } catch { values.forEach { $0.zeroize() }; throw error }
        }
    }
}
