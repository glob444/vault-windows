import Foundation

public struct Confirmation: Identifiable, Equatable, Sendable {
    public enum Kind: Int, Sendable { case invalid = 0, test = 1, trade = 2, marketListing = 3, featureOptOut = 4, phoneNumberChange = 5, accountRecovery = 6 }

    public var id: String
    public var nonce: String
    public var creatorID: String
    public var type: Int
    public var typeName: String
    public var headline: String
    public var summary: [String]
    public var acceptLabel: String
    public var cancelLabel: String
    public var icon: String?
    public var creationTime: Date?

    public var kind: Kind { Kind(rawValue: type) ?? .invalid }

    public init(id: String, nonce: String, creatorID: String = "", type: Int, typeName: String = "", headline: String = "", summary: [String] = [],
                acceptLabel: String = "Accept", cancelLabel: String = "Cancel", icon: String? = nil, creationTime: Date? = nil) {
        self.id = id; self.nonce = nonce; self.creatorID = creatorID; self.type = type; self.typeName = typeName; self.headline = headline
        self.summary = summary; self.acceptLabel = acceptLabel; self.cancelLabel = cancelLabel; self.icon = icon; self.creationTime = creationTime
    }

    /// Steam sends ids as numbers or strings depending on the day; accept both.
    static func parse(_ raw: [String: Any]) -> Confirmation? {
        func str(_ k: String) -> String? {
            if let s = raw[k] as? String { return s }
            if let n = raw[k] as? NSNumber { return n.stringValue }
            return nil
        }
        guard let id = str("id"), let nonce = str("nonce") else { return nil }
        let type = (raw["type"] as? NSNumber)?.intValue ?? Int(str("type") ?? "") ?? 0
        let created = (raw["creation_time"] as? NSNumber).map { Date(timeIntervalSince1970: $0.doubleValue) }
        return Confirmation(id: id, nonce: nonce, creatorID: str("creator_id") ?? "", type: type,
                            typeName: raw["type_name"] as? String ?? "Confirm", headline: raw["headline"] as? String ?? "",
                            summary: (raw["summary"] as? [String]) ?? [], acceptLabel: raw["accept"] as? String ?? "Accept",
                            cancelLabel: raw["cancel"] as? String ?? "Cancel", icon: raw["icon"] as? String, creationTime: created)
    }

    public static func parseList(_ data: Data) throws -> [Confirmation] {
        guard let obj = try JSONSerialization.jsonObject(with: data) as? [String: Any] else { throw SteamWebError.badResponse }
        if obj["needauth"] as? Bool == true { throw SteamWebError.sessionExpired }
        guard obj["success"] as? Bool == true else {
            throw SteamWebError.steam((obj["message"] as? String) ?? (obj["detail"] as? String) ?? "Could not load confirmations.")
        }
        return ((obj["conf"] as? [[String: Any]]) ?? []).compactMap(parse)
    }
}

/// mobileconf client: list, accept, deny. Needs the identity secret, device id
/// and a web session.
public struct SteamConfirmations: Sendable {
    public var session: WebSession
    public var identitySecret: Data
    public var deviceID: String
    public let connection: SteamConnection

    public init(session: WebSession, identitySecret: Data, deviceID: String, connection: SteamConnection = .blocked) {
        self.connection = connection
        self.session = session; self.identitySecret = identitySecret; self.deviceID = deviceID
    }

    static let base = "https://steamcommunity.com/mobileconf/"

    /// Query items shared by every mobileconf call.
    public func queryItems(tag: String, time: Int64) -> [(String, String)] {
        [("p", deviceID), ("a", session.steamID),
         ("k", SteamGuard.confirmationKey(identitySecret: identitySecret, time: time, tag: tag)),
         ("t", String(time)), ("m", "react"), ("tag", tag)]
    }

    public func fetch(time: Int64) async throws -> [Confirmation] {
        let url = URL(string: SteamConfirmations.base + "getlist?" + SteamHTTP.formEncode(queryItems(tag: "conf", time: time)))!
        var req = URLRequest(url: url)
        decorate(&req)
        let (data, http) = try await SteamHTTP.send(req, using: connection)
        try SteamConfirmations.checkAuth(http)
        return try Confirmation.parseList(data)
    }

    /// Accepts (or denies) one or more confirmations. `time` must be fresh and unique per action.
    public func respond(_ confs: [Confirmation], accept: Bool, time: Int64) async throws {
        guard !confs.isEmpty else { return }
        let op = accept ? "allow" : "cancel"
        let tag = accept ? "accept" : "reject"
        var req: URLRequest
        if confs.count == 1 {
            let items = [("op", op)] + queryItems(tag: tag, time: time) + [("cid", confs[0].id), ("ck", confs[0].nonce)]
            req = URLRequest(url: URL(string: SteamConfirmations.base + "ajaxop?" + SteamHTTP.formEncode(items))!)
        } else {
            var items = [("op", op)] + queryItems(tag: tag, time: time)
            for c in confs { items.append(("cid[]", c.id)); items.append(("ck[]", c.nonce)) }
            req = URLRequest(url: URL(string: SteamConfirmations.base + "multiajaxop")!)
            req.httpMethod = "POST"
            req.setValue("application/x-www-form-urlencoded; charset=UTF-8", forHTTPHeaderField: "Content-Type")
            req.setValue("https://steamcommunity.com", forHTTPHeaderField: "Origin")
            req.httpBody = Data(SteamHTTP.formEncode(items).utf8)
        }
        decorate(&req)
        let (data, http) = try await SteamHTTP.send(req, using: connection)
        try SteamConfirmations.checkAuth(http)
        guard let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else { throw SteamWebError.badResponse }
        if obj["needauth"] as? Bool == true { throw SteamWebError.sessionExpired }
        guard obj["success"] as? Bool == true else {
            throw SteamWebError.steam((obj["message"] as? String) ?? "Steam refused the confirmation. It may already be gone; refresh the list.")
        }
    }

    private func decorate(_ req: inout URLRequest) {
        req.setValue(SteamHTTP.mobileUA, forHTTPHeaderField: "User-Agent")
        req.setValue(session.cookieHeader, forHTTPHeaderField: "Cookie")
        req.setValue("application/json, text/javascript, */*; q=0.01", forHTTPHeaderField: "Accept")
    }

    static func checkAuth(_ http: HTTPURLResponse) throws {
        if (300..<400).contains(http.statusCode), (http.value(forHTTPHeaderField: "Location") ?? "").contains("/login") {
            throw SteamWebError.sessionExpired
        }
        if http.statusCode == 401 || http.statusCode == 403 { throw SteamWebError.sessionExpired }
        guard (200..<300).contains(http.statusCode) else { throw SteamWebError.http(http.statusCode) }
    }
}
