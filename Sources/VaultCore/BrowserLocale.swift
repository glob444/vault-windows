import Foundation
import CryptoKit
import VaultTransport

/// Timezone and language that match a proxy's exit country, so an account
/// browser never shows a German IP with this Mac's own timezone and language.
public struct BrowserLocale: Codable, Equatable, Sendable {
    public let countryCode: String
    public let timeZone: String
    public let language: String

    public init?(countryCode: String, timeZone: String) {
        let country = countryCode.uppercased()
        guard country.range(of: "^[A-Z]{2}$", options: .regularExpression) != nil,
              timeZone.range(of: "^[A-Za-z_]+(?:/[A-Za-z0-9_+-]+){0,2}$", options: .regularExpression) != nil,
              TimeZone(identifier: timeZone) != nil else { return nil }
        self.countryCode = country; self.timeZone = timeZone
        self.language = Self.language(for: country)
    }

    /// Countries where browsers are overwhelmingly set to English even though
    /// CLDR's most likely language is a local one.
    static let englishBrowserCountries: Set<String> = ["IN", "PH", "PK", "NG", "KE", "GH", "UG", "ZA", "MT"]

    static func language(for country: String) -> String {
        if englishBrowserCountries.contains(country) { return "en-\(country)" }
        let likely = Locale.Language(identifier: "und-\(country)").maximalIdentifier
        let base = Locale.Language(identifier: likely).languageCode?.identifier ?? "en"
        guard base.range(of: "^[a-z]{2,3}$", options: .regularExpression) != nil else { return "en-\(country)" }
        return "\(base)-\(country)"
    }

    /// Chrome's `intl.accept_languages` value. Non-English locales keep English
    /// as a fallback, the way most real browsers outside English countries do.
    public var acceptLanguages: String {
        let base = String(language.prefix(while: { $0 != "-" }))
        var list = [language, base]
        if base != "en" { list += ["en-US", "en"] }
        return list.joined(separator: ",")
    }

    public var countryName: String { Locale.current.localizedString(forRegionCode: countryCode) ?? countryCode }

    /// `-AppleLanguages` drives Intl and date formatting on macOS Chrome. The
    /// value is an XML plist because Chrome opens the short `(de-DE)` form as
    /// a tab, while it drops this one as an invalid URL. The marker lets Vault
    /// see which locale a running profile was started with.
    public var launchArguments: [String] {
        ["-AppleLanguages", "<array><string>\(language)</string></array>", Self.marker + "\(language)@\(timeZone)"]
    }
    public static let marker = "--vault-locale="
    public var environment: [String: String] { ["TZ": timeZone] }

    // MARK: Exit IP lookup

    static let lookupURLs = ["https://ipinfo.io/json", "https://ipwho.is/"]
    /// The only destinations a location check's relay may reach.
    public static let lookupHosts = ["ipinfo.io", "ipwho.is"]

    /// Accepts ipinfo.io (`country`, `timezone`) or ipwho.is
    /// (`country_code`, `timezone.id`) responses.
    public static func parse(_ data: Data) -> BrowserLocale? {
        guard data.count < 64_000, let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else { return nil }
        if let country = json["country"] as? String, let zone = json["timezone"] as? String {
            return BrowserLocale(countryCode: country, timeZone: zone)
        }
        if json["success"] as? Bool != false, let country = json["country_code"] as? String,
           let zone = (json["timezone"] as? [String: Any])?["id"] as? String {
            return BrowserLocale(countryCode: country, timeZone: zone)
        }
        return nil
    }

    /// Asks a geo-IP service where the proxy exits, through the same local relay
    /// the browser uses. The service only ever sees the proxy's IP.
    public static func lookup(relayPort: UInt16) async -> BrowserLocale? {
        await lookup(relayPort: relayPort, urls: lookupURLs, certificateAuthority: "")
    }

    static func lookup(relayPort: UInt16, urls: [String], certificateAuthority: String) async -> BrowserLocale? {
        for address in urls {
            if let locale = await fetch(address, proxy: "socks5h://127.0.0.1:\(relayPort)", certificateAuthority: certificateAuthority) { return locale }
        }
        return nil
    }

    private static func fetch(_ address: String, proxy: String, certificateAuthority: String) async -> BrowserLocale? {
        await withCheckedContinuation { continuation in
            DispatchQueue.global(qos: .userInitiated).async {
                guard let transfer = vault_transfer_create() else { continuation.resume(returning: nil); return }
                defer { vault_transfer_free(transfer) }
                let code = vault_transfer_send(transfer, address, "GET", "Accept: application/json", nil, 0, proxy, "", "", 5000,
                                              certificateAuthority.isEmpty ? nil : certificateAuthority)
                guard code == 0, vault_transfer_status(transfer) == 200 else { continuation.resume(returning: nil); return }
                var count = 0
                let body = vault_transfer_body(transfer, &count).map { Data(bytes: $0, count: count) } ?? Data()
                continuation.resume(returning: parse(body))
            }
        }
    }

    // MARK: Saved results

    /// Identifies a proxy route without writing its address or credentials to disk.
    public static func routeKey(_ endpoint: ProxyEndpoint) -> String {
        let material = "\(endpoint.kind.rawValue)|\(endpoint.host.lowercased())|\(endpoint.port)|\(endpoint.username)"
        return SHA256.hash(data: Data(material.utf8)).map { String(format: "%02x", $0) }.joined()
    }

    /// Marks a profile whose toolbar already got Vault's extension pinned once.
    static let pinMarkerName = "Vault Extension Pinned"

    /// Writes the language list and blocks geolocation in the Chrome profile.
    /// Pins `pinExtension` to the toolbar once per profile, so its icon is not
    /// hidden in the extensions menu; a later unpin in Chrome is kept.
    /// Call only while that profile's Chrome is closed, or Chrome overwrites it.
    public static func applyPreferences(profile: URL, locale: BrowserLocale?, pinExtension: String? = nil) throws {
        let directory = profile.appendingPathComponent("Default", isDirectory: true)
        let url = directory.appendingPathComponent("Preferences")
        var root: [String: Any] = [:]
        if let data = try? Data(contentsOf: url) {
            // Never replace a profile Vault cannot read; Chrome owns its format.
            guard let parsed = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else { return }
            root = parsed
        }
        var profileSection = root["profile"] as? [String: Any] ?? [:]
        var defaults = profileSection["default_content_setting_values"] as? [String: Any] ?? [:]
        defaults["geolocation"] = 2 // Block: Chrome never reveals the Mac's real location.
        profileSection["default_content_setting_values"] = defaults
        root["profile"] = profileSection
        // Without a locale Chrome follows this Mac, so drop any language left
        // from an earlier proxy rather than mixing two countries.
        var intl = root["intl"] as? [String: Any] ?? [:]
        intl["accept_languages"] = locale?.acceptLanguages
        intl["selected_languages"] = locale?.acceptLanguages
        root["intl"] = intl.isEmpty ? nil : intl
        let marker = profile.appendingPathComponent(pinMarkerName)
        let pin = pinExtension.flatMap { $0.range(of: "^[a-p]{32}$", options: .regularExpression) != nil ? $0 : nil }
            .flatMap { FileManager.default.fileExists(atPath: marker.path) ? nil : $0 }
        if let pin {
            var extensions = root["extensions"] as? [String: Any] ?? [:]
            var pinned = extensions["pinned_extensions"] as? [String] ?? []
            if !pinned.contains(pin) { pinned.append(pin) }
            extensions["pinned_extensions"] = pinned
            root["extensions"] = extensions
        }
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
        try JSONSerialization.data(withJSONObject: root).write(to: url, options: .atomic)
        try FileManager.default.setAttributes([.posixPermissions: 0o600], ofItemAtPath: url.path)
        if pin != nil {
            FileManager.default.createFile(atPath: marker.path, contents: Data(), attributes: [.posixPermissions: 0o600])
        }
    }
}

/// Exit locations found for saved proxies, keyed by `BrowserLocale.routeKey`,
/// so the proxy's host, port and credentials never reach this file.
public struct ProxyLocationCache {
    public let file: URL
    public init(file: URL) { self.file = file }
    public func load() -> [String: BrowserLocale] {
        guard let data = try? Data(contentsOf: file),
              let stored = try? JSONDecoder().decode([String: BrowserLocale].self, from: data) else { return [:] }
        // Re-validate: the file is outside the encrypted vault.
        return stored.compactMapValues { BrowserLocale(countryCode: $0.countryCode, timeZone: $0.timeZone) }
            .filter { $0.key.range(of: "^[0-9a-f]{64}$", options: .regularExpression) != nil }
    }
    public func save(_ entries: [String: BrowserLocale]) {
        guard let data = try? JSONEncoder().encode(entries) else { return }
        try? FileManager.default.createDirectory(at: file.deletingLastPathComponent(), withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
        try? data.write(to: file, options: .atomic)
        try? FileManager.default.setAttributes([.posixPermissions: 0o600], ofItemAtPath: file.path)
    }
}
