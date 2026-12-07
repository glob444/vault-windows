import XCTest
@testable import VaultCore

final class BrowserLocaleTests: XCTestCase {
    func testParsesBothGeoServices() throws {
        let ipinfo = Data(#"{"ip":"203.0.113.9","country":"DE","timezone":"Europe/Berlin","loc":"52.5,13.4"}"#.utf8)
        let ipwho = Data(#"{"success":true,"country_code":"br","timezone":{"id":"America/Sao_Paulo"}}"#.utf8)
        XCTAssertEqual(BrowserLocale.parse(ipinfo), BrowserLocale(countryCode: "DE", timeZone: "Europe/Berlin"))
        let brazil = try XCTUnwrap(BrowserLocale.parse(ipwho))
        XCTAssertEqual(brazil.countryCode, "BR")
        XCTAssertEqual(brazil.language, "pt-BR")
        XCTAssertNil(BrowserLocale.parse(Data(#"{"success":false,"country_code":"DE","timezone":{"id":"Europe/Berlin"}}"#.utf8)))
        XCTAssertNil(BrowserLocale.parse(Data("not json".utf8)))
    }

    func testRejectsUnsafeOrUnknownValues() {
        XCTAssertNil(BrowserLocale(countryCode: "DEU", timeZone: "Europe/Berlin"))
        XCTAssertNil(BrowserLocale(countryCode: "DE", timeZone: "Mars/Olympus"))
        XCTAssertNil(BrowserLocale(countryCode: "DE", timeZone: "../../etc/passwd"))
        XCTAssertNil(BrowserLocale(countryCode: "D1", timeZone: "Europe/Berlin"))
    }

    func testLanguagesMatchCountry() throws {
        let cases = ["DE": ("de-DE", "de-DE,de,en-US,en"), "US": ("en-US", "en-US,en"), "FR": ("fr-FR", "fr-FR,fr,en-US,en"),
                     "JP": ("ja-JP", "ja-JP,ja,en-US,en"), "IN": ("en-IN", "en-IN,en"), "GB": ("en-GB", "en-GB,en")]
        for (country, expected) in cases {
            let locale = try XCTUnwrap(BrowserLocale(countryCode: country, timeZone: "UTC"))
            XCTAssertEqual(locale.language, expected.0, country)
            XCTAssertEqual(locale.acceptLanguages, expected.1, country)
        }
    }

    func testLaunchArgumentsSetLanguageWithoutExtraTabAndForceRelaunch() throws {
        let profile = URL(fileURLWithPath: "/tmp/profile")
        let germany = try XCTUnwrap(BrowserLocale(countryCode: "DE", timeZone: "Europe/Berlin"))
        let france = try XCTUnwrap(BrowserLocale(countryCode: "FR", timeZone: "Europe/Paris"))
        let url = URL(string: "https://steamcommunity.com/")!
        let args = AccountBrowser.arguments(profile: profile, extensionDirectory: nil, url: url, proxyPort: 4000, locale: germany)
        let value = try XCTUnwrap(args.firstIndex(of: "-AppleLanguages")).advanced(by: 1)
        XCTAssertEqual(args[value], "<array><string>de-DE</string></array>")
        XCTAssertEqual(args.last, url.absoluteString)
        XCTAssertEqual(germany.environment, ["TZ": "Europe/Berlin"])
        let same = AccountBrowser.arguments(profile: profile, extensionDirectory: nil, url: url, proxyPort: 4000, locale: germany)
        let moved = AccountBrowser.arguments(profile: profile, extensionDirectory: nil, url: url, proxyPort: 4000, locale: france)
        let none = AccountBrowser.arguments(profile: profile, extensionDirectory: nil, url: url, proxyPort: 4000)
        XCTAssertTrue(AccountBrowser.matchesNetwork(arguments: same, expected: args))
        XCTAssertFalse(AccountBrowser.matchesNetwork(arguments: moved, expected: args))
        XCTAssertFalse(AccountBrowser.matchesNetwork(arguments: none, expected: args))
    }

    func testPreferencesBlockGeolocationAndKeepChromeSettings() throws {
        let profile = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: profile) }
        let file = profile.appendingPathComponent("Default/Preferences")
        try FileManager.default.createDirectory(at: file.deletingLastPathComponent(), withIntermediateDirectories: true)
        try Data(#"{"browser":{"has_seen_welcome_page":true},"profile":{"name":"Vault","default_content_setting_values":{"notifications":2}}}"#.utf8).write(to: file)
        try BrowserLocale.applyPreferences(profile: profile, locale: BrowserLocale(countryCode: "DE", timeZone: "Europe/Berlin"))
        let root = try XCTUnwrap(JSONSerialization.jsonObject(with: Data(contentsOf: file)) as? [String: Any])
        let section = try XCTUnwrap(root["profile"] as? [String: Any])
        let defaults = try XCTUnwrap(section["default_content_setting_values"] as? [String: Any])
        XCTAssertEqual(defaults["geolocation"] as? Int, 2)
        XCTAssertEqual(defaults["notifications"] as? Int, 2)
        XCTAssertEqual(section["name"] as? String, "Vault")
        XCTAssertEqual((root["browser"] as? [String: Any])?["has_seen_welcome_page"] as? Bool, true)
        XCTAssertEqual((root["intl"] as? [String: Any])?["accept_languages"] as? String, "de-DE,de,en-US,en")

        try BrowserLocale.applyPreferences(profile: profile, locale: nil)
        let direct = try XCTUnwrap(JSONSerialization.jsonObject(with: Data(contentsOf: file)) as? [String: Any])
        XCTAssertNil(direct["intl"], "A direct route must not keep the last proxy's language")
        XCTAssertEqual(((direct["profile"] as? [String: Any])?["default_content_setting_values"] as? [String: Any])?["geolocation"] as? Int, 2)

        try Data("{broken".utf8).write(to: file)
        try BrowserLocale.applyPreferences(profile: profile, locale: nil)
        XCTAssertEqual(try String(contentsOf: file, encoding: .utf8), "{broken", "Never overwrite a profile Vault cannot parse")
    }

    func testPreferencesPinVaultExtensionOnceAndKeepLaterUnpin() throws {
        let profile = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: profile) }
        let file = profile.appendingPathComponent("Default/Preferences")
        let extensionID = String(repeating: "a", count: 32), other = String(repeating: "b", count: 32)
        try FileManager.default.createDirectory(at: file.deletingLastPathComponent(), withIntermediateDirectories: true)
        try Data(#"{"extensions":{"pinned_extensions":["\#(other)"]}}"#.utf8).write(to: file)
        func pinned() throws -> [String]? {
            let root = try XCTUnwrap(JSONSerialization.jsonObject(with: Data(contentsOf: file)) as? [String: Any])
            return (root["extensions"] as? [String: Any])?["pinned_extensions"] as? [String]
        }
        try BrowserLocale.applyPreferences(profile: profile, locale: nil, pinExtension: "not-an-extension-id")
        XCTAssertEqual(try pinned(), [other])
        try BrowserLocale.applyPreferences(profile: profile, locale: nil, pinExtension: extensionID)
        XCTAssertEqual(try pinned(), [other, extensionID], "Keeps the user's own pins")
        try BrowserLocale.applyPreferences(profile: profile, locale: nil, pinExtension: extensionID)
        XCTAssertEqual(try pinned(), [other, extensionID])
        // The user unpins Vault in Chrome: later launches must not pin it again.
        try Data(#"{"extensions":{"pinned_extensions":[]}}"#.utf8).write(to: file)
        try BrowserLocale.applyPreferences(profile: profile, locale: nil, pinExtension: extensionID)
        XCTAssertEqual(try pinned(), [])
    }

    func testLookupGoesThroughRelayAndFallsBackToSecondService() async throws {
        let fixture = try ProxyFixture()
        let relay = try BrowserProxy(endpoint: fixture.endpoint("socks_auth"), certificateAuthority: fixture.certificate)
        defer { relay.stop() }
        let urls = ["https://vault-proxy-test.invalid/geo-down", "https://vault-proxy-test.invalid/geo"]
        let locale = await BrowserLocale.lookup(relayPort: relay.port, urls: urls, certificateAuthority: fixture.certificate)
        XCTAssertEqual(locale, BrowserLocale(countryCode: "DE", timeZone: "Europe/Berlin"))
        let paths = fixture.events.compactMap { $0["request"] as? String }
        XCTAssertTrue(paths.contains { $0.contains("/geo-down") } && paths.contains { $0.range(of: "/geo(\\s|$)", options: .regularExpression) != nil })
        XCTAssertTrue(fixture.events.contains { $0["event"] as? String == "socks" && $0["host"] as? String == "vault-proxy-test.invalid" })
        XCTAssertFalse(fixture.events.contains { $0["event"] as? String == "DIRECT_LEAK" })
        let down = await BrowserLocale.lookup(relayPort: relay.port, urls: [urls[0]], certificateAuthority: fixture.certificate)
        XCTAssertNil(down)
    }

    func testRestrictedRelayCarriesLookupAndRefusesOtherHosts() async throws {
        for url in BrowserLocale.lookupURLs {
            XCTAssertTrue(BrowserLocale.lookupHosts.contains(try XCTUnwrap(URL(string: url)?.host)), url)
        }
        let fixture = try ProxyFixture()
        let allowed = try BrowserProxy(endpoint: fixture.endpoint("socks_auth"), certificateAuthority: fixture.certificate,
                                       allowedHosts: ["vault-proxy-test.invalid"])
        defer { allowed.stop() }
        let found = await BrowserLocale.lookup(relayPort: allowed.port, urls: ["https://vault-proxy-test.invalid/geo"], certificateAuthority: fixture.certificate)
        XCTAssertEqual(found, BrowserLocale(countryCode: "DE", timeZone: "Europe/Berlin"))

        let denied = try BrowserProxy(endpoint: fixture.endpoint("socks_auth"), certificateAuthority: fixture.certificate,
                                      allowedHosts: ["other.invalid"])
        defer { denied.stop() }
        let before = fixture.events.filter { $0["request"] != nil }.count
        let refused = await BrowserLocale.lookup(relayPort: denied.port, urls: ["https://vault-proxy-test.invalid/geo"], certificateAuthority: fixture.certificate)
        XCTAssertNil(refused)
        XCTAssertEqual(fixture.events.filter { $0["request"] != nil }.count, before, "A refused host never reaches the proxy")
    }

    func testSavedLocationsAreKeyedByRouteAndStoreNoProxySecrets() throws {
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: directory) }
        let cache = ProxyLocationCache(file: directory.appendingPathComponent("Proxy Locations.json"))
        var endpoint = ProxyEndpoint()
        endpoint.kind = .socks5; endpoint.host = "proxy.example"; endpoint.port = "1080"
        endpoint.username = "user-country-de"; endpoint.password = "hunter2"
        var other = endpoint; other.username = "user-country-fr"
        var rotated = endpoint; rotated.password = "new-password"
        XCTAssertNotEqual(BrowserLocale.routeKey(endpoint), BrowserLocale.routeKey(other))
        XCTAssertEqual(BrowserLocale.routeKey(endpoint), BrowserLocale.routeKey(rotated), "A new password keeps the same exit")
        let locale = try XCTUnwrap(BrowserLocale(countryCode: "DE", timeZone: "Europe/Berlin"))
        cache.save([BrowserLocale.routeKey(endpoint): locale, "not-a-route-key": locale])
        XCTAssertEqual(cache.load(), [BrowserLocale.routeKey(endpoint): locale])
        let stored = try String(contentsOf: cache.file, encoding: .utf8)
        for secret in ["proxy.example", "user-country-de", "hunter2"] { XCTAssertFalse(stored.contains(secret)) }
        let mode = try FileManager.default.attributesOfItem(atPath: cache.file.path)[.posixPermissions] as? Int
        XCTAssertEqual(mode, 0o600)
        try Data(#"{"\#(BrowserLocale.routeKey(other))":{"countryCode":"FR","timeZone":"../../x","language":"fr-FR"}}"#.utf8).write(to: cache.file)
        XCTAssertEqual(cache.load(), [:], "Tampered entries are dropped")
    }
}
