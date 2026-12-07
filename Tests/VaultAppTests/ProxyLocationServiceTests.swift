import XCTest
@testable import VaultCore
@testable import VaultApp

@MainActor
final class ProxyLocationServiceTests: XCTestCase {
    private let germany = BrowserLocale(countryCode: "DE", timeZone: "Europe/Berlin")!
    private let france = BrowserLocale(countryCode: "FR", timeZone: "Europe/Paris")!

    private func service() -> (ProxyLocationService, URL) {
        let file = FileManager.default.temporaryDirectory.appendingPathComponent("vault-proxy-locations-\(UUID())/Proxy Locations.json")
        addTeardownBlock { try? FileManager.default.removeItem(at: file.deletingLastPathComponent()) }
        let service = ProxyLocationService(file: file)
        service.makeRelay = { try BrowserProxy(endpoint: $0, allowedHosts: ["vault-proxy-test.invalid"]) }
        return (service, file)
    }

    private func settings(username: String = "user-country-de") -> (ProxySettings, ProxyEndpoint) {
        var settings = ProxySettings()
        settings.enabled = true
        settings.endpoint.kind = .socks5; settings.endpoint.host = "proxy.example"; settings.endpoint.port = "1080"
        settings.endpoint.username = username; settings.endpoint.password = "secret"
        return (settings, settings.endpoint)
    }

    private func settle(_ service: ProxyLocationService, _ endpoint: ProxyEndpoint) async throws {
        for _ in 0..<200 where service.state(for: endpoint) == .checking { try await Task.sleep(nanoseconds: 10_000_000) }
    }

    func testSavingAProxyFindsItsCountryOnceAndOpeningNeverLooksItUp() async throws {
        let (service, file) = service()
        var calls = 0
        service.lookup = { [germany] _ in calls += 1; return germany }
        let (proxy, endpoint) = settings()
        service.refresh(proxy)
        XCTAssertEqual(service.state(for: endpoint), .checking)
        try await settle(service, endpoint)
        XCTAssertEqual(service.state(for: endpoint), .found(germany))
        let opened = await service.locale(for: endpoint)
        XCTAssertEqual(opened, germany)
        service.refresh(proxy)
        XCTAssertEqual(calls, 1, "A known proxy is not checked again on open or refresh")
        // Survives a restart of Vault.
        let reopened = ProxyLocationService(file: file)
        reopened.lookup = { _ in XCTFail("Must use the saved result"); return nil }
        let again = await reopened.locale(for: endpoint)
        XCTAssertEqual(again, germany)
    }

    func testOpeningDuringACheckWaitsForItAndUnknownProxyDoesNotBlock() async throws {
        let (service, _) = service()
        service.lookup = { [germany] _ in try? await Task.sleep(nanoseconds: 50_000_000); return germany }
        let (proxy, endpoint) = settings()
        service.refresh(proxy)
        let waited = await service.locale(for: endpoint)
        XCTAssertEqual(waited, germany)

        let (_, unknown) = settings(username: "user-country-fr")
        let none = await service.locale(for: unknown)
        XCTAssertNil(none, "An unchecked proxy opens at once and is checked in the background")
        XCTAssertEqual(service.state(for: unknown), .checking)
    }

    func testFailedRecheckKeepsTheEarlierCountry() async throws {
        let (service, _) = service()
        service.lookup = { [germany] _ in germany }
        let (proxy, endpoint) = settings()
        service.refresh(proxy)
        try await settle(service, endpoint)
        service.lookup = { _ in nil }
        service.refresh(proxy, force: [endpoint])
        XCTAssertTrue(service.isChecking(endpoint), "A recheck shows as running")
        try await Task.sleep(nanoseconds: 100_000_000)
        XCTAssertFalse(service.isChecking(endpoint))
        XCTAssertEqual(service.state(for: endpoint), .found(germany))

        let (other, otherEndpoint) = settings(username: "user-country-fr")
        service.refresh(other)
        try await settle(service, otherEndpoint)
        XCTAssertEqual(service.state(for: otherEndpoint), .failed)
    }

    func testAnAccountPortIsLocatedBeforeItsBrowserOpensAndARecentResultIsReused() async throws {
        let (service, _) = service()
        var calls = 0
        service.lookup = { [germany] _ in calls += 1; try? await Task.sleep(nanoseconds: 30_000_000); return germany }
        var (proxy, endpoint) = settings()
        endpoint.port = "10007" // An account's own port is not among the saved proxies.
        let first = await service.currentLocale(for: endpoint)
        XCTAssertEqual(first, germany, "Opening waits for the location instead of using this Mac's")
        let again = await service.currentLocale(for: endpoint)
        XCTAssertEqual(again, germany)
        XCTAssertEqual(calls, 1)
        // "Check again" on the account's Network tab reaches it as well.
        service.lookup = { [france] _ in calls += 1; return france }
        service.refresh(proxy, force: [endpoint])
        XCTAssertTrue(service.isChecking(endpoint))
        try await Task.sleep(nanoseconds: 100_000_000)
        XCTAssertEqual(service.state(for: endpoint), .found(france))
        XCTAssertEqual(calls, 2 + 1, "The saved global proxy is located once too")
        // A slow exit that misses one check is asked a second time.
        var other = endpoint; other.port = "10008"
        calls = 0
        service.lookup = { [germany] _ in calls += 1; return calls == 1 ? nil : germany }
        let retried = await service.currentLocale(for: other)
        XCTAssertEqual(retried, germany)
        XCTAssertEqual(calls, 2)
        // Two failures give up: nothing for a port never located.
        other.port = "10009"; calls = 0
        service.lookup = { _ in calls += 1; return nil }
        let unknown = await service.currentLocale(for: other)
        XCTAssertNil(unknown)
        XCTAssertEqual(calls, 2)
        XCTAssertEqual(service.state(for: other), .failed)
    }

    func testLockIgnoresAResultThatArrivesLate() async throws {
        let (service, file) = service()
        service.lookup = { [france] _ in try? await Task.sleep(nanoseconds: 100_000_000); return france }
        let (proxy, endpoint) = settings()
        service.refresh(proxy)
        service.lock()
        XCTAssertNil(service.state(for: endpoint))
        try await Task.sleep(nanoseconds: 250_000_000)
        XCTAssertNil(service.state(for: endpoint))
        XCTAssertFalse(FileManager.default.fileExists(atPath: file.path))
    }
}
