import Foundation

/// The subset of an SDA maFile that Vault needs. Decoding is lenient about
/// number-vs-string fields because different SDA versions disagree.
public struct MaFile: Codable, Equatable, Sendable {
    public var accountName: String
    public var sharedSecret: String
    public var identitySecret: String
    public var steamID: String?
    public var revocationCode: String?
    public var deviceID: String?

    enum CodingKeys: String, CodingKey {
        case accountName = "account_name"
        case sharedSecret = "shared_secret"
        case identitySecret = "identity_secret"
        case steamID = "steamid"
        case revocationCode = "revocation_code"
        case deviceID = "device_id"
        case session = "Session"
    }

    enum SessionKeys: String, CodingKey { case steamID = "SteamID" }

    public init(accountName: String, sharedSecret: String, identitySecret: String,
                steamID: String? = nil, revocationCode: String? = nil, deviceID: String? = nil) {
        self.accountName = accountName
        self.sharedSecret = sharedSecret
        self.identitySecret = identitySecret
        self.steamID = steamID
        self.revocationCode = revocationCode
        self.deviceID = deviceID
    }

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        accountName = try c.decode(String.self, forKey: .accountName)
        sharedSecret = try c.decode(String.self, forKey: .sharedSecret)
        identitySecret = try c.decode(String.self, forKey: .identitySecret)
        revocationCode = try c.decodeIfPresent(String.self, forKey: .revocationCode)
        deviceID = try c.decodeIfPresent(String.self, forKey: .deviceID)
        steamID = Self.flexibleString(c, .steamID)
        if steamID == nil, let s = try? c.nestedContainer(keyedBy: SessionKeys.self, forKey: .session) {
            steamID = Self.flexibleString(s, .steamID)
        }
    }

    public func encode(to encoder: Encoder) throws {
        var c = encoder.container(keyedBy: CodingKeys.self)
        try c.encode(accountName, forKey: .accountName)
        try c.encode(sharedSecret, forKey: .sharedSecret)
        try c.encode(identitySecret, forKey: .identitySecret)
        try c.encodeIfPresent(steamID, forKey: .steamID)
        try c.encodeIfPresent(revocationCode, forKey: .revocationCode)
        try c.encodeIfPresent(deviceID, forKey: .deviceID)
    }

    private static func flexibleString<K: CodingKey>(_ c: KeyedDecodingContainer<K>, _ key: K) -> String? {
        if let s = try? c.decode(String.self, forKey: key) { return s }
        if let n = try? c.decode(Int64.self, forKey: key) { return String(n) }
        if let n = try? c.decode(UInt64.self, forKey: key) { return String(n) }
        return nil
    }

    public static func parse(_ data: Data) throws -> MaFile {
        try JSONDecoder().decode(MaFile.self, from: data)
    }
}
