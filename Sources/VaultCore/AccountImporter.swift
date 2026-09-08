import Foundation

/// One account's worth of data gathered from any number of files. Everything is
/// optional because sellers ship accounts in wildly different shapes; `merge`
/// combines partial records for the same login.
public struct ImportedAccount: Equatable, Sendable {
    public var login: String
    public var password: String?
    public var steamID: String?
    public var sharedSecret: String?
    public var identitySecret: String?
    public var revocationCode: String?
    public var deviceID: String?
    /// Original maFile JSON if one was among the sources.
    public var maFileJSON: String?
    public var fields: [Field] = []
    public var sources: [String] = []

    public init(login: String) { self.login = login }

    public var hasGuard: Bool { sharedSecret != nil && identitySecret != nil }

    /// Fills gaps from `other` without overwriting anything already present.
    public mutating func merge(_ other: ImportedAccount) {
        password = password ?? other.password
        steamID = steamID ?? other.steamID
        sharedSecret = sharedSecret ?? other.sharedSecret
        identitySecret = identitySecret ?? other.identitySecret
        revocationCode = revocationCode ?? other.revocationCode
        deviceID = deviceID ?? other.deviceID
        maFileJSON = maFileJSON ?? other.maFileJSON
        for f in other.fields { addField(f.label, f.value, kind: f.kind) }
        for s in other.sources where !sources.contains(s) { sources.append(s) }
    }

    /// Redeemed codes accumulate by value; other details fill one field per label.
    public mutating func addField(_ label: String, _ value: String, kind: FieldKind? = nil) {
        let v = value.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !v.isEmpty, !AccountImporter.isNullish(v) else { return }
        let redemption = SteamDetail.allCases.first { $0.isRedemption && $0.matches(Field(label: label, value: v)) }
        if fields.contains(where: {
            $0.value == v || (redemption == nil && $0.label.caseInsensitiveCompare(label) == .orderedSame) ||
            (redemption?.matches($0) == true && WalletCode.fingerprint($0.value) == WalletCode.fingerprint(v))
        }) { return }
        fields.append(Field(label: label, value: v, kind: kind ?? AccountImporter.kind(forLabel: label)))
    }

    public var guardSecrets: GuardSecrets? {
        guard let s = sharedSecret, let i = identitySecret else { return nil }
        return GuardSecrets(sharedSecret: s, identitySecret: i, revocationCode: revocationCode, deviceID: deviceID, maFileJSON: maFileJSON)
    }
}

/// Understands the formats accounts arrive in:
///  - maFile JSON
///  - "Steam Combine" lines   login:password:::shared_secret:::identity_secret
///  - "Steam Auth" lines      login:password:::shared:::identity::::::steamid::::::trade_url
///  - key/value sheets        <Username>: x   Password: y   api key: z ...
/// Anything it does not recognise is left alone; callers decide what to do with
/// leftover files (images, single CD keys) based on folder context.
public enum AccountImporter {
    public static func parse(_ data: Data, filename: String) -> [ImportedAccount] {
        if let ma = try? MaFile.parse(data) {
            var acc = ImportedAccount(login: ma.accountName)
            acc.steamID = ma.steamID
            acc.sharedSecret = ma.sharedSecret
            acc.identitySecret = ma.identitySecret
            acc.revocationCode = ma.revocationCode
            acc.deviceID = ma.deviceID
            acc.maFileJSON = String(data: data, encoding: .utf8)
            acc.sources = [filename]
            return [acc]
        }
        guard let text = decodeText(data) else { return [] }
        return parseText(text, filename: filename)
    }

    public static func parseText(_ text: String, filename: String) -> [ImportedAccount] {
        var results: [ImportedAccount] = []
        var sheet: ImportedAccount?        // the key/value account being built
        var lastLabel = ""                  // to tell "Password" under Mail from the Steam password
        var inMailSection = false

        func flushSheet() {
            if let s = sheet, !s.login.isEmpty { results.append(s) }
            sheet = nil; lastLabel = ""; inMailSection = false
        }

        for rawLine in text.components(separatedBy: .newlines) {
            let line = rawLine.trimmingCharacters(in: .whitespaces)
            if line.isEmpty { continue }

            if let combined = parseCombineLine(line) {
                var acc = combined
                acc.sources = [filename]
                if let s = sheet, s.login.caseInsensitiveCompare(acc.login) == .orderedSame {
                    sheet!.merge(acc)
                } else {
                    results.append(acc)
                }
                continue
            }

            guard let (key, value) = parseKeyValue(line) else {
                // Section markers in seller sheets.
                let lower = line.lowercased()
                if lower.contains("mail") && lower.hasPrefix(">>>") { inMailSection = true }
                else if lower.hasPrefix(">>>") && !lower.contains("mail") { inMailSection = false }
                continue
            }
            if isNullish(value) { lastLabel = key.lowercased(); continue }

            let k = normalize(key)
            switch k {
            case "username", "login", "account", "accountname", "steamlogin", "steamaccount":
                // A second login in the same file starts a second account.
                if let s = sheet, !s.login.isEmpty { flushSheet() }
                ensureSheet(&sheet, filename); sheet!.login = value
            case "nickname":
                ensureSheet(&sheet, filename); sheet!.addField("Nickname", value, kind: .text)
            case "password", "pass", "pwd":
                if sheet == nil { sheet = ImportedAccount(login: ""); sheet!.sources = [filename] }
                if inMailSection || lastLabel.contains("mail") {
                    sheet!.addField("Email password", value, kind: .secret)
                } else if sheet!.password == nil {
                    sheet!.password = value
                } else if !sheet!.login.isEmpty {
                    // Sellers may put each password before its login. A second
                    // password starts the next account unless this is Mail.
                    flushSheet()
                    ensureSheet(&sheet, filename); sheet!.password = value
                } else {
                    sheet!.addField("Password (extra)", value, kind: .secret)
                }
            case "steamid", "steamid64", "id64":
                ensureSheet(&sheet, filename); sheet!.steamID = value
            case "sharedsecret":
                ensureSheet(&sheet, filename); sheet!.sharedSecret = value
            case "identitysecret":
                ensureSheet(&sheet, filename); sheet!.identitySecret = value
            case "rcode", "revocationcode", "revocation", "recoverycode":
                ensureSheet(&sheet, filename); sheet!.revocationCode = value
            case "deviceid":
                ensureSheet(&sheet, filename); sheet!.deviceID = value
            case "steamcombine", "steamauth", "combine", "auth":
                if let c = parseCombineLine(value) { ensureSheet(&sheet, filename); if sheet!.login.isEmpty { sheet!.login = c.login }; sheet!.merge(c) }
            case "apikey", "api", "steamapikey", "webapikey":
                ensureSheet(&sheet, filename); sheet!.addField("API key", value, kind: .secret)
            case "tradeoffer", "tradeurl", "tradelink", "trade":
                ensureSheet(&sheet, filename); sheet!.addField("Trade URL", value, kind: .text)
            case "profile", "profileurl", "link":
                ensureSheet(&sheet, filename); sheet!.addField("Profile", value, kind: .text)
            case "email", "mail", "emailaddress", "e-mail":
                ensureSheet(&sheet, filename); sheet!.addField("Email", value, kind: .text)
                inMailSection = true
            case "phone", "phonenumber", "number", "tel":
                ensureSheet(&sheet, filename); sheet!.addField("Phone number", value, kind: .text)
            case "country", "region", "geo":
                ensureSheet(&sheet, filename); sheet!.addField("Country", value, kind: .text)
            case "personaldata", "personal", "owner", "name", "fullname":
                ensureSheet(&sheet, filename); sheet!.addField("Personal data", value, kind: .text)
            case "birthday", "dob", "birthdate":
                ensureSheet(&sheet, filename); sheet!.addField("Birthday", value, kind: .text)
            case "steamcode", "guardcode", "code":
                break // one-time codes are useless later
            default:
                // Unknown label: keep it, unless it is clearly boilerplate (long
                // prose before a colon, or a link to somewhere other than Steam).
                let isLink = value.lowercased().hasPrefix("http")
                let redemptionRecord = key.count <= 40 && SteamDetail.allCases.contains { $0.isRedemption && $0.matches(Field(label: key, value: value)) }
                guard key.count <= 30 || redemptionRecord, !(isLink && !value.lowercased().contains("steam")) else { break }
                ensureSheet(&sheet, filename)
                sheet!.addField(prettyLabel(key), value)
            }
            lastLabel = key.lowercased()
        }
        flushSheet()
        return merge(results)
    }

    /// Combines records that share a login (case-insensitive), first one wins on conflicts.
    public static func merge(_ accounts: [ImportedAccount]) -> [ImportedAccount] {
        var out: [ImportedAccount] = []
        for acc in accounts where !acc.login.isEmpty {
            if let i = out.firstIndex(where: { $0.login.caseInsensitiveCompare(acc.login) == .orderedSame }) {
                out[i].merge(acc)
            } else {
                out.append(acc)
            }
        }
        return out
    }

    // MARK: Line formats

    /// `login:password:::shared:::identity[::::::steamid::::::tradeurl]`
    public static func parseCombineLine(_ line: String) -> ImportedAccount? {
        guard line.contains(":::") else { return nil }
        let parts = line.components(separatedBy: ":::").map { $0.trimmingCharacters(in: .whitespaces) }.filter { !$0.isEmpty }
        guard parts.count >= 3, let colon = parts[0].firstIndex(of: ":") else { return nil }
        let login = String(parts[0][..<colon]).trimmingCharacters(in: .whitespaces)
        let password = String(parts[0][parts[0].index(after: colon)...])
        guard !login.isEmpty, !login.contains(" "), !login.hasPrefix("<") else { return nil }
        var acc = ImportedAccount(login: login)
        acc.password = password.isEmpty ? nil : password
        var secrets: [String] = []
        for p in parts.dropFirst() {
            if looksLikeSteamID(p) { acc.steamID = p }
            else if p.lowercased().hasPrefix("http") { acc.addField(p.contains("tradeoffer") ? "Trade URL" : "Link", p, kind: .text) }
            else if looksLikeSecret(p) { secrets.append(p) }
            else if p.uppercased().hasPrefix("R") && p.count <= 8 { acc.revocationCode = p }
        }
        guard secrets.count >= 2 else { return nil }
        acc.sharedSecret = secrets[0]
        acc.identitySecret = secrets[1]
        return acc
    }

    /// `<Key>: value`, `Key: value`, `Key = value`. Rejects URLs and combine lines.
    static func parseKeyValue(_ line: String) -> (String, String)? {
        if line.lowercased().hasPrefix("http") { return nil }
        var key: Substring, value: Substring
        if line.hasPrefix("<"), let close = line.firstIndex(of: ">") {
            key = line[line.index(after: line.startIndex)..<close]
            var rest = line[line.index(after: close)...].drop { $0 == " " }
            guard rest.first == ":" || rest.first == "=" else { return nil }
            rest = rest.dropFirst()
            value = rest
        } else {
            guard let sep = line.firstIndex(where: { $0 == ":" || $0 == "=" }) else { return nil }
            key = line[..<sep]
            value = line[line.index(after: sep)...]
            guard key.count <= 40, !key.contains("/") else { return nil }
            // "login:pass:::secret" is a combine line, not "login" = "pass:::secret".
            if line.contains(":::"), !key.contains(" ") { return nil }
        }
        let k = key.trimmingCharacters(in: .whitespaces)
        let v = value.trimmingCharacters(in: .whitespaces)
        guard !k.isEmpty else { return nil }
        return (k, v)
    }

    // MARK: Heuristics

    static func normalize(_ key: String) -> String {
        key.lowercased().filter { $0.isLetter || $0.isNumber || $0 == "-" }.replacingOccurrences(of: "-", with: "")
    }

    public static func prettyLabel(_ key: String) -> String {
        let cleaned = key.replacingOccurrences(of: "_", with: " ").trimmingCharacters(in: .whitespaces)
        return cleaned.prefix(1).uppercased() + cleaned.dropFirst()
    }

    public static func isNullish(_ v: String) -> Bool {
        ["", "null", "none", "n/a", "-", "nil", "нет"].contains(v.lowercased())
    }

    /// Secret-looking labels get the secret field kind so they are masked in the UI.
    public static func kind(forLabel label: String) -> FieldKind {
        let l = label.lowercased()
        let secretWords = ["pass", "secret", "key", "token", "cvv", "cvc", "card", "pin", "code", "iban", "account number", "ssn"]
        return secretWords.contains { l.contains($0) } ? .secret : .text
    }

    static func looksLikeSteamID(_ s: String) -> Bool {
        s.count == 17 && s.hasPrefix("7656") && s.allSatisfy(\.isNumber)
    }

    static func looksLikeSecret(_ s: String) -> Bool {
        guard s.count >= 24, s.count <= 48, let d = Data(base64Encoded: s) else { return false }
        return d.count == 20 || d.count >= 16
    }

    /// Text-like files only; binary data (images, archives) is left to the caller.
    static func decodeText(_ data: Data) -> String? {
        if data.count > 512 * 1024 || data.isEmpty { return nil }
        let head = data.prefix(4096)
        // Binary files (images, archives) have NULs or lots of control bytes.
        if head.contains(0) { return nil }
        let control = head.filter { $0 < 0x20 && $0 != 0x09 && $0 != 0x0A && $0 != 0x0D }.count
        if control * 20 > head.count { return nil }
        if let s = String(data: data, encoding: .utf8) { return s }
        return String(data: data, encoding: .windowsCP1251)
    }

    /// A short single token, like a CD key or a wallet code, that means nothing alone
    /// but is worth keeping as a field when it sits in an account's folder.
    public static func loneValue(in data: Data) -> String? {
        guard let text = decodeText(data) else { return nil }
        let lines = text.components(separatedBy: .newlines).map { $0.trimmingCharacters(in: .whitespaces) }.filter { !$0.isEmpty }
        guard lines.count == 1, lines[0].count <= 120, !lines[0].contains(" ") || lines[0].count <= 40 else { return nil }
        return lines[0]
    }

    public static let imageExtensions: Set<String> = ["png", "jpg", "jpeg", "gif", "webp", "heic", "bmp", "tiff"]

    private static func ensureSheet(_ sheet: inout ImportedAccount?, _ filename: String) {
        if sheet == nil { sheet = ImportedAccount(login: ""); sheet!.sources = [filename] }
    }
}
