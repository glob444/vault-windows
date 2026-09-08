import Foundation

/// Keeps the offset between this Mac's clock and Steam's clock so codes line up.
public actor SteamTime {
    public static let shared = SteamTime()

    private var offset: Int64 = 0
    private var lastSync: Date?

    public init() {}

    /// Unix seconds as Steam sees them.
    public func now() -> Int64 {
        Int64(Date().timeIntervalSince1970) + offset
    }

    public var currentOffset: Int64 { offset }
    public var lastSyncedAt: Date? { lastSync }

    /// Asks Steam for its clock and stores the difference. Failure leaves the old offset in place.
    @discardableResult
    public func sync(connection: SteamConnection) async -> Bool {
        guard let url = URL(string: "https://api.steampowered.com/ITwoFactorService/QueryTime/v1/") else { return false }
        var request = URLRequest(url: url)
        request.httpMethod = "POST"
        request.httpBody = Data("steamid=0".utf8)
        request.setValue("application/x-www-form-urlencoded", forHTTPHeaderField: "Content-Type")
        request.timeoutInterval = 8
        do {
            let (data, response) = try await connection.send(request)
            guard response.statusCode == 200 else { return false }
            struct Envelope: Decodable {
                struct Response: Decodable { let server_time: String }
                let response: Response
            }
            let decoded = try JSONDecoder().decode(Envelope.self, from: data)
            guard let serverTime = Int64(decoded.response.server_time) else { return false }
            offset = serverTime - Int64(Date().timeIntervalSince1970)
            lastSync = Date()
            return true
        } catch {
            return false
        }
    }
}
