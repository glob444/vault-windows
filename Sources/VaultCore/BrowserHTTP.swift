import Foundation

public struct BrowserHTTPRequest: Sendable {
    public let method: String
    public let path: String
    public let headers: [String: String]
    public let body: Data
}
public enum BrowserHTTPError: Error { case malformed, tooLarge }

/// One bounded request per connection. No chunking, pipelining, duplicate headers,
/// or ambiguous framing is accepted by the credential endpoint.
public enum BrowserHTTPParser {
    public static let maximumBytes = 24_576
    public static func parse(_ data: Data) throws -> BrowserHTTPRequest? {
        guard data.count <= maximumBytes else { throw BrowserHTTPError.tooLarge }
        guard let end = data.range(of: Data("\r\n\r\n".utf8)) else {
            if data.count > 8_192 { throw BrowserHTTPError.tooLarge }
            return nil
        }
        guard end.lowerBound <= 8_192, let head = String(data: data[..<end.lowerBound], encoding: .utf8) else { throw BrowserHTTPError.malformed }
        let lines = head.components(separatedBy: "\r\n")
        let first = lines[0].split(separator: " ", omittingEmptySubsequences: false)
        guard first.count == 3, first[2] == "HTTP/1.1", ["GET", "POST", "OPTIONS"].contains(String(first[0])), first[1].hasPrefix("/"), !first[1].hasPrefix("//") else { throw BrowserHTTPError.malformed }
        var headers: [String: String] = [:]
        for line in lines.dropFirst() {
            guard let colon = line.firstIndex(of: ":"), !line.hasPrefix(" "), !line.hasPrefix("\t") else { throw BrowserHTTPError.malformed }
            let key = String(line[..<colon]).lowercased()
            let value = line[line.index(after: colon)...].trimmingCharacters(in: .whitespaces)
            guard key.range(of: "^[a-z0-9-]+$", options: .regularExpression) != nil, headers[key] == nil,
                  !value.unicodeScalars.contains(where: { $0.value < 32 || $0.value == 127 }) else { throw BrowserHTTPError.malformed }
            headers[key] = value
        }
        guard headers["host"] != nil, headers["transfer-encoding"] == nil else { throw BrowserHTTPError.malformed }
        let length: Int
        if let raw = headers["content-length"] {
            guard raw.range(of: "^[0-9]{1,5}$", options: .regularExpression) != nil, let n = Int(raw), n <= 16_384 else { throw BrowserHTTPError.tooLarge }
            length = n
        } else {
            guard first[0] != "POST" else { throw BrowserHTTPError.malformed }
            length = 0
        }
        let expected = end.upperBound + length
        guard data.count <= expected else { throw BrowserHTTPError.malformed }
        guard data.count == expected else { return nil }
        return BrowserHTTPRequest(method: String(first[0]), path: String(first[1]), headers: headers, body: Data(data[end.upperBound...]))
    }
}

public struct BrowserHTTPResponse: Sendable {
    public var status: Int
    public var headers: [String: String]
    public var body: Data
    public init(status: Int = 200, headers: [String: String] = [:], body: Data = Data()) {
        self.status = status; self.headers = headers; self.body = body
    }
    public static func json(_ value: [String: Any], status: Int = 200) -> Self {
        Self(status: status, headers: ["Content-Type": "application/json"], body: (try? JSONSerialization.data(withJSONObject: value)) ?? Data())
    }
    public var encoded: Data {
        var h = headers
        h["Content-Length"] = String(body.count)
        h["Connection"] = "close"
        h["Cache-Control"] = "no-store"
        h["X-Content-Type-Options"] = "nosniff"
        h["Referrer-Policy"] = "no-referrer"
        let reason = status == 200 ? "OK" : (status == 204 ? "No Content" : "Rejected")
        return Data(("HTTP/1.1 \(status) \(reason)\r\n" + h.sorted { $0.key < $1.key }.map { "\($0.key): \($0.value)\r\n" }.joined() + "\r\n").utf8) + body
    }
}
