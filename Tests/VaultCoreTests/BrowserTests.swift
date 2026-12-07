import XCTest
@testable import VaultCore

final class BrowserTests: XCTestCase {
    private let extensionID = String(repeating: "a", count: 32)
    private let id = UUID()
    private var page: String { BrowserAction.login.url.absoluteString }
    private func binding(page: String? = nil, accountID: UUID? = nil, name: String = "account_one", steamID: String = "76561198000000001") -> AssistBinding {
        AssistBinding(accountID: accountID ?? id, accountName: name, steamID: steamID, pageURL: page ?? self.page)
    }
    func testOneTimeAndEveryBindingBurnsOnFailure() throws {
        let origin = "chrome-extension://" + extensionID
        let cases: [(AssistBinding, AssistPurpose, String, String?)] = [
            (binding(name: "account_two"), .login, origin, nil),
            (binding(accountID: UUID()), .login, origin, nil),
            (binding(steamID: "76561198000000002"), .login, origin, nil),
            (binding(page: page + "?other=page"), .login, origin, nil),
            (binding(), .guardCode, origin, nil),
            (binding(), .login, "chrome-extension://" + String(repeating: "b", count: 32), nil),
            (binding(), .login, "https://steamcommunity.com", nil),
            (binding(), .login, origin, "76561198000000002"),
        ]
        for (wrong, purpose, suppliedOrigin, observed) in cases {
            let store = try LoginAssistTokens(extensionID: extensionID)
            let token = try store.issue(binding(), purpose: .login)
            XCTAssertThrowsError(try store.consume(token, binding: wrong, purpose: purpose, origin: suppliedOrigin, observedSteamID: observed))
            XCTAssertThrowsError(try store.consume(token, binding: binding(), purpose: .login, origin: origin))
            XCTAssertEqual(store.activeCount, 0)
        }
        let store = try LoginAssistTokens(extensionID: extensionID)
        let token = try store.issue(binding(), purpose: .login)
        XCTAssertEqual(try store.consume(token, binding: binding(), purpose: .login, origin: origin).binding, binding())
        XCTAssertThrowsError(try store.consume(token, binding: binding(), purpose: .login, origin: origin))
    }
    func testExpiryAndRevokeAndPageBindingDoesNotExtendLaunch() throws {
        var time: TimeInterval = 100
        let store = try LoginAssistTokens(extensionID: extensionID, ttl: 60, now: { time })
        let token = try store.issue(binding(page: BrowserAction.inventory.url.absoluteString), purpose: .bind)
        time = 150
        let grant = try store.consume(token, binding: binding(page: BrowserAction.inventory.url.absoluteString), purpose: .bind, origin: store.extensionOrigin)
        let fill = try store.issue(binding(), purpose: .login, expiresAt: grant.expiresAt)
        time = 160
        XCTAssertThrowsError(try store.consume(fill, binding: binding(), purpose: .login, origin: store.extensionOrigin))
        let a = try store.issue(binding(), purpose: .login)
        let other = binding(accountID: UUID())
        let b = try store.issue(other, purpose: .login)
        store.revoke(accountID: id)
        XCTAssertThrowsError(try store.consume(a, binding: binding(), purpose: .login, origin: store.extensionOrigin))
        XCTAssertNoThrow(try store.consume(b, binding: other, purpose: .login, origin: store.extensionOrigin))
        let c = try store.issue(binding(), purpose: .guardCode)
        store.revokeAll()
        XCTAssertThrowsError(try store.consume(c, binding: binding(), purpose: .guardCode, origin: store.extensionOrigin))
    }
    func testPageAndNamePolicy() throws {
        for bad in ["https://steamcommunity.com.evil.test/login/", "https://help.steamcommunity.com/login/", "http://steamcommunity.com/login/", "https://steamcommunity.com:444/login/", "https://x@steamcommunity.com/login/", "https://steamcommunity.com/login/#x", "https://steamcommunity.com/my/"] {
            XCTAssertFalse(BrowserPagePolicy.isLoginPage(bad), bad)
        }
        XCTAssertTrue(BrowserPagePolicy.isLoginPage("https://store.steampowered.com/login/?redir=account"))
        XCTAssertTrue(BrowserPagePolicy.validAccountName("_account"))
        for bad in ["../account", "a/b", "a b", "a\n", ""] { XCTAssertFalse(BrowserPagePolicy.validAccountName(bad)) }
        let store = try LoginAssistTokens(extensionID: extensionID)
        XCTAssertThrowsError(try store.issue(binding(page: BrowserAction.inventory.url.absoluteString), purpose: .login))
    }
    func testProfileArgumentsAndExactProcessSelection() {
        let root = URL(fileURLWithPath: "/tmp/Profiles with spaces")
        let profile = AccountBrowser.profileDirectory(root: root, accountID: id)
        XCTAssertEqual(profile, AccountBrowser.profileDirectory(root: root, accountID: id))
        XCTAssertNotEqual(profile, AccountBrowser.profileDirectory(root: root, accountID: UUID()))
        let chrome = URL(fileURLWithPath: "/Applications/Google Chrome for Testing.app/Contents/MacOS/Google Chrome for Testing")
        let args = AccountBrowser.arguments(profile: profile, extensionDirectory: URL(fileURLWithPath: "/tmp/Extension folder"), url: BrowserAction.inventory.url)
        XCTAssertTrue(args.contains("--user-data-dir=\(profile.path)"))
        XCTAssertTrue(args.contains("--load-extension=/tmp/Extension folder"))
        XCTAssertFalse(args.contains("--new-window"), "Links should reuse the account's Chrome window")
        XCTAssertFalse(args.contains(AccountBrowser.brandFlag))
        XCTAssertTrue(args.contains(AccountBrowser.restoreFlag), "Tabs and session cookies come back after Vault closes the browser")
        let featureSwitches = args.filter { $0.hasPrefix("--disable-features=") }
        XCTAssertEqual(featureSwitches.count, 1, "Chrome reads only one --disable-features switch")
        XCTAssertTrue(featureSwitches[0].dropFirst("--disable-features=".count).split(separator: ",").contains(Substring(AccountBrowser.cookieKeyFeature)),
                      "Chrome 158 deletes the cookies older Chrome saved unless this feature is off")
        let brand = URL(fileURLWithPath: "/tmp/Brand folder")
        let branded = AccountBrowser.arguments(profile: profile, extensionDirectory: URL(fileURLWithPath: "/tmp/Extension folder"), url: BrowserAction.inventory.url, brandExtension: brand)
        XCTAssertTrue(branded.contains("--load-extension=/tmp/Extension folder,/tmp/Brand folder"))
        XCTAssertTrue(branded.contains("--disable-extensions-except=/tmp/Extension folder,/tmp/Brand folder"))
        XCTAssertTrue(branded.contains(AccountBrowser.brandFlag))
        // A browser opened before the brand was added reopens once to pick it up.
        XCTAssertFalse(AccountBrowser.matchesNetwork(arguments: args, expected: branded))
        XCTAssertTrue(AccountBrowser.matchesNetwork(arguments: branded, expected: branded))
        // Without Vault's own extension loading, nothing is loaded at all.
        XCTAssertFalse(AccountBrowser.arguments(profile: profile, extensionDirectory: nil, url: BrowserAction.inventory.url, brandExtension: brand).contains { $0.contains("Brand folder") || $0 == AccountBrowser.brandFlag })
        XCTAssertEqual(args.last, BrowserAction.inventory.url.absoluteString)
        let process = BrowserProcessInfo(pid: 10, parentPID: 1, arguments: [chrome.path] + args)
        let child = BrowserProcessInfo(pid: 11, parentPID: 10, arguments: ["chrome-helper"])
        let grandchild = BrowserProcessInfo(pid: 12, parentPID: 11, arguments: ["renderer"])
        let other = BrowserProcessInfo(pid: 20, parentPID: 1, arguments: [chrome.path, "--user-data-dir=\(profile.path)-other"])
        let unrelated = BrowserProcessInfo(pid: 30, parentPID: 1, arguments: ["/bin/echo", "--user-data-dir=\(profile.path)"])
        XCTAssertEqual(Set(AccountBrowser.profileProcesses([other, child, grandchild, process, unrelated], profile: profile, executable: chrome).map(\.pid)), Set([10, 11, 12]))
    }
    func testDetachedLaunchAndCloseOnlyMatchingProfile() async throws {
        let executable = URL(fileURLWithPath: "/bin/sh")
        let profile = URL(fileURLWithPath: "/tmp/vault-process-test-" + UUID().uuidString)
        let other = URL(fileURLWithPath: profile.path + "-other")
        let first = try AccountBrowser.launch(executable: executable, arguments: ["-c", "sleep 30 & wait", "--user-data-dir=\(profile.path)"])
        let second = try AccountBrowser.launch(executable: executable, arguments: ["-c", "sleep 30 & wait", "--user-data-dir=\(other.path)"])
        defer {
            _ = try? AccountBrowser.close(profile: profile, executable: executable)
            _ = try? AccountBrowser.close(profile: other, executable: executable)
        }
        var matched: [BrowserProcessInfo] = []
        for _ in 0..<20 {
            matched = AccountBrowser.profileProcesses(try AccountBrowser.processes(), profile: profile, executable: executable)
            if matched.count >= 2 { break }
            try await Task.sleep(for: .milliseconds(50))
        }
        XCTAssertTrue(matched.contains { $0.pid == first })
        XCTAssertGreaterThanOrEqual(matched.count, 2)
        XCTAssertGreaterThanOrEqual(try AccountBrowser.close(profile: profile, executable: executable), 1)
        try await Task.sleep(for: .milliseconds(100))
        XCTAssertNotNil(AccountBrowser.processArguments(pid: second), "Another account's browser must stay alive")
    }
    func testCloseStillClosesABrowserThatIgnoresTheRequest() async throws {
        XCTAssertEqual(AccountBrowser.closeSignal, SIGINT, "Chrome 158 saves no tabs when closed with SIGTERM")
        let executable = URL(fileURLWithPath: "/bin/sh")
        let profile = URL(fileURLWithPath: "/tmp/vault-process-test-" + UUID().uuidString)
        // Stands in for a browser that does not leave when asked, with one helper.
        let stuck = try AccountBrowser.launch(executable: executable, arguments: ["-c", "trap '' INT; sleep 30 & wait", "--user-data-dir=\(profile.path)"])
        defer { _ = try? AccountBrowser.close(profile: profile, executable: executable, grace: 0) }
        var matched: [BrowserProcessInfo] = []
        for _ in 0..<20 {
            matched = AccountBrowser.profileProcesses(try AccountBrowser.processes(), profile: profile, executable: executable)
            if matched.count >= 2 { break }
            try await Task.sleep(for: .milliseconds(50))
        }
        XCTAssertGreaterThanOrEqual(matched.count, 2)
        XCTAssertGreaterThanOrEqual(try AccountBrowser.close(profile: profile, executable: executable, grace: 0.3), 2)
        try await Task.sleep(for: .milliseconds(200))
        XCTAssertNil(AccountBrowser.processArguments(pid: stuck), "The browser is stopped after the wait")
        for process in matched { XCTAssertNotEqual(AccountBrowser.processArguments(pid: process.pid), process.arguments, "No helper is left behind") }
    }

    func testHTTPFramingAndLimits() throws {
        let request = "POST /api/browser/assist/login HTTP/1.1\r\nHost: 127.0.0.1:1234\r\nContent-Length: 2\r\nContent-Type: application/json\r\n\r\n{}"
        let bytes = Data(request.utf8)
        XCTAssertNil(try BrowserHTTPParser.parse(bytes.dropLast()))
        XCTAssertEqual(try BrowserHTTPParser.parse(bytes)?.body, Data("{}".utf8))
        for raw in [request + "x", request.replacingOccurrences(of: "Content-Length: 2", with: "Content-Length: 2\r\ncontent-length: 2"), request.replacingOccurrences(of: "Content-Length: 2", with: "Transfer-Encoding: chunked"), request.replacingOccurrences(of: "Content-Length: 2", with: "Content-Length: 99999"), request.replacingOccurrences(of: "Host: ", with: " Host: ")] {
            XCTAssertThrowsError(try BrowserHTTPParser.parse(Data(raw.utf8)))
        }
        XCTAssertThrowsError(try BrowserHTTPParser.parse(Data(repeating: 65, count: 25_000)))
    }
    @MainActor func testLoopbackServerHostValidationAndRestart() async throws {
        let server = BrowserHTTPServer()
        server.handler = { _ in .json(["ok": true]) }
        let first = try await server.start()
        var request = URLRequest(url: URL(string: "http://127.0.0.1:\(first)/test")!)
        request.setValue("evil.test", forHTTPHeaderField: "Host")
        let (_, denied) = try await URLSession.shared.data(for: request)
        XCTAssertEqual((denied as? HTTPURLResponse)?.statusCode, 403)
        request.setValue("127.0.0.1:\(first)", forHTTPHeaderField: "Host")
        let (_, allowed) = try await URLSession.shared.data(for: request)
        XCTAssertEqual((allowed as? HTTPURLResponse)?.statusCode, 200)
        XCTAssertEqual((allowed as? HTTPURLResponse)?.value(forHTTPHeaderField: "Cache-Control"), "no-store")
        server.stop()
        XCTAssertNil(server.port)
        _ = try await server.start()
        server.stop()
    }
}
