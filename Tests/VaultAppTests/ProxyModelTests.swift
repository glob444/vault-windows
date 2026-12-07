import XCTest
import SwiftUI
import AppKit
import WebKit
import CryptoKit
import VaultCore
@testable import VaultApp

final class ProxyModelTests: XCTestCase {
    @MainActor private func fixture() throws -> (VaultModel, URL, Account) {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("vault-proxy-model-" + UUID().uuidString)
        let store = VaultStore(directory: root), key = SymmetricKey(size: .bits256)
        let account = Account(displayName: "Sample account", login: "sample")
        let document = VaultDocument(accounts: [account])
        try store.save(document, key: key)
        return (VaultModel(store: store, key: key, document: document, accountsDirectory: root.appendingPathComponent("inbox")), root, account)
    }
    @MainActor func testSavedPolicyAllowsBrowserAndHelperRoutesAndSurvivesAccountEdits() async throws {
        let (model, root, account) = try fixture()
        defer { try? FileManager.default.removeItem(at: root) }
        var settings = ProxySettings(); settings.enabled = true
        settings.endpoint.kind = .socks5; settings.endpoint.host = "proxy.example.com"; settings.endpoint.port = "1080"
        try model.saveProxySettings(settings)
        XCTAssertTrue(model.proxyProtected(account.id))
        XCTAssertNoThrow(try model.requireExternalConnection(for: account.id))
        XCTAssertEqual(try model.browserProxy(for: account.id), settings.endpoint)
        XCTAssertThrowsError(try model.browser.requireBrowserRoute(accountID: account.id)) { XCTAssertEqual($0 as? ProxyError, .browserRelay) }
        model.backpackUtility.inspect(accountID: account.id)
        XCTAssertTrue(model.backpacks[account.id]?.message?.contains("TF2 connection helper") == true)
        XCTAssertFalse(model.backpackUtility.hasActiveConnections)
        var edited = account; edited.displayName = "Edited"
        model.update(edited)
        XCTAssertEqual(model.proxySettings, settings)
        var staleDocument = model.document!; staleDocument.proxySettings = nil
        XCTAssertTrue(model.persist(staleDocument))
        XCTAssertEqual(model.proxySettings, settings)
        XCTAssertEqual(try model.store.load(key: model.key!).proxySettings, settings)
        model.lock()
        XCTAssertThrowsError(try model.requireExternalConnection(for: account.id)) { XCTAssertEqual($0 as? ProxyError, .locked) }
        XCTAssertThrowsError(try model.saveProxySettings(ProxySettings()))
    }
    @MainActor func testAccountProxyWorksWithGlobalOffAndExplicitDirectOverridesGlobalOn() throws {
        let (model, root, account) = try fixture()
        defer { try? FileManager.default.removeItem(at: root) }
        var settings = ProxySettings(), rule = AccountProxyRule()
        rule.mode = .custom; rule.endpoint.host = "localhost"; rule.endpoint.port = "8080"
        settings.accounts[account.id.uuidString] = rule
        try model.saveProxySettings(settings)
        XCTAssertTrue(model.proxyProtected(account.id))
        settings.enabled = true; settings.endpoint = rule.endpoint; rule.mode = .direct
        settings.accounts[account.id.uuidString] = rule
        try model.saveProxySettings(settings)
        XCTAssertFalse(model.proxyProtected(account.id))
        XCTAssertNoThrow(try model.requireExternalConnection(for: account.id))
        XCTAssertEqual(model.proxySettings.accounts[account.id.uuidString]?.endpoint, rule.endpoint)
    }
    @MainActor func testEveryAccountIncludingOnesAddedLaterGetsItsOwnProxyPort() async throws {
        let (model, root, account) = try fixture()
        defer { try? FileManager.default.removeItem(at: root) }
        var settings = ProxySettings(); settings.enabled = true
        settings.endpoint.host = "127.0.0.1"; settings.endpoint.port = "9"
        settings.accountPorts = AccountPorts(); settings.accountPorts?.first = 1; settings.accountPorts?.last = 2
        try model.saveProxySettings(settings)
        XCTAssertEqual(try model.browserProxy(for: account.id)?.port, "1")
        XCTAssertEqual(try model.store.load(key: model.key!).proxySettings?.accountPorts?.assigned, [account.id.uuidString: 1])

        // Any ordinary save that adds an account also gives it a port, in the same write.
        let added = Account(displayName: "Second", login: "second")
        XCTAssertTrue(model.add(added))
        XCTAssertEqual(try model.browserProxy(for: added.id)?.port, "2")
        XCTAssertEqual(try model.browserProxy(for: account.id)?.port, "1")
        XCTAssertEqual(try model.store.load(key: model.key!).proxySettings, model.proxySettings)
        // Vault's own Steam requests know the new port too: the request reaches
        // for the (closed) port instead of being refused for having none.
        do { _ = try await model.steamNetwork.connection(for: added.id).send(URLRequest(url: URL(string: "https://vault-proxy-test.invalid/")!)); XCTFail() }
        catch { guard case .connection? = error as? ProxyError else { return XCTFail("\(error)") } }

        // An account save still cannot change routing or take a port away.
        var stale = model.document!; stale.proxySettings = nil
        XCTAssertTrue(model.persist(stale))
        XCTAssertEqual(model.proxySettings.accountPorts?.assigned.count, 2)

        // The range is full: the third account is saved but stays blocked, never on a shared port.
        let third = Account(displayName: "Third", login: "third")
        XCTAssertTrue(model.add(third))
        XCTAssertThrowsError(try model.browserProxy(for: third.id)) { XCTAssertEqual($0 as? ProxyError, .portUnassigned) }
        XCTAssertThrowsError(try model.saveProxySettings(model.proxySettings)) { XCTAssertEqual($0 as? ProxyError, .portsExhausted) }
        var wider = model.proxySettings; wider.accountPorts?.last = 3
        try model.saveProxySettings(wider)
        XCTAssertEqual(try model.browserProxy(for: third.id)?.port, "3")

        // Turning it off returns every account to the proxy's own port.
        var off = model.proxySettings; off.accountPorts = nil
        try model.saveProxySettings(off)
        XCTAssertEqual(try model.browserProxy(for: added.id)?.port, "9")
    }
    @MainActor func testInvalidDraftCannotReplaceActivePolicy() throws {
        let (model, root, _) = try fixture()
        defer { try? FileManager.default.removeItem(at: root) }
        var settings = ProxySettings(); settings.enabled = true; settings.endpoint.host = "localhost"; settings.endpoint.port = "8080"
        try model.saveProxySettings(settings)
        var invalid = settings; invalid.endpoint.port = "0"
        XCTAssertThrowsError(try model.saveProxySettings(invalid))
        XCTAssertEqual(model.proxySettings, settings)
        XCTAssertEqual(try model.store.load(key: model.key!).proxySettings, settings)
    }

    @MainActor func testConfirmationWebViewMakesNoRemoteResourceRequests() async throws {
        let server = BrowserHTTPServer()
        let port = try await server.start()
        defer { server.stop() }
        var requests = 0
        server.handler = { _ in requests += 1; return .json(["unexpected": true]) }
        let url = "http://127.0.0.1:\(port)/leak"
        let markup = """
        <div class="mobileconf_details">Offline trade details</div>
        <img src="\(url)"><link rel="stylesheet" href="\(url)">
        <link rel="preconnect" href="\(url)"><link rel="prefetch" href="\(url)">
        <iframe src="\(url)"></iframe><video src="\(url)" autoplay></video>
        <style>@import url('\(url)'); body { background-image: url('\(url)'); }</style>
        <script>fetch('\(url)')</script>
        """
        let details = try ConfirmationDetails.parse(Data(markup.utf8), responseURL: nil)
        let ready = expectation(description: "Offline confirmation rendered")
        let hosting = NSHostingView(rootView: SteamConfirmationPage(html: details.readOnlyHTML, onReady: { ready.fulfill() }, onFailure: { XCTFail("Offline renderer failed"); ready.fulfill() }))
        let window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 400, height: 300), styleMask: [.borderless], backing: .buffered, defer: false)
        window.isReleasedWhenClosed = false; window.contentView = hosting
        window.orderFront(nil)
        defer { window.close() }
        await fulfillment(of: [ready], timeout: 10)
        try await Task.sleep(for: .milliseconds(500))
        XCTAssertEqual(requests, 0)
    }

    /// Optional local visual QA; uses only synthetic accounts and a temporary store.
    @MainActor func testRenderProxyPanelsForVisualQA() async throws {
        guard let destination = ProcessInfo.processInfo.environment["VAULT_PROXY_SNAPSHOT_DIR"] else {
            throw XCTSkip("Set VAULT_PROXY_SNAPSHOT_DIR to render the network panels.")
        }
        let (model, root, account) = try fixture()
        defer { try? FileManager.default.removeItem(at: root) }
        try FileManager.default.createDirectory(atPath: destination, withIntermediateDirectories: true)
        var settings = ProxySettings(); settings.enabled = true
        settings.endpoint.kind = .socks5; settings.endpoint.host = "proxy.example.com"; settings.endpoint.port = "1080"
        settings.endpoint.username = "vault-account"; settings.endpoint.password = "sample-password"
        var rule = AccountProxyRule(); rule.mode = .custom; rule.endpoint = settings.endpoint
        settings.accounts[account.id.uuidString] = rule
        try model.saveProxySettings(settings)
        for (name, id, scheme) in [("global-dark", nil, ColorScheme.dark), ("account-light", Optional(account.id), ColorScheme.light)] {
            let content = ProxySettingsPane(accountID: id).environmentObject(model).padding(24)
                .frame(width: 510).background(Color(nsColor: .controlBackgroundColor)).environment(\.colorScheme, scheme)
            let hosting = NSHostingView(rootView: content)
            let window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 510, height: 1100), styleMask: [.borderless], backing: .buffered, defer: false)
            window.isReleasedWhenClosed = false
            window.appearance = NSAppearance(named: scheme == .dark ? .darkAqua : .aqua)
            window.contentView = hosting
            window.orderFront(nil)
            try await Task.sleep(for: .milliseconds(300))
            hosting.layoutSubtreeIfNeeded()
            let size = hosting.fittingSize
            hosting.setFrameSize(NSSize(width: 510, height: size.height))
            window.setContentSize(hosting.frame.size)
            hosting.layoutSubtreeIfNeeded()
            let bitmap = try XCTUnwrap(hosting.bitmapImageRepForCachingDisplay(in: hosting.bounds))
            hosting.cacheDisplay(in: hosting.bounds, to: bitmap)
            try XCTUnwrap(bitmap.representation(using: .png, properties: [:])).write(to: URL(fileURLWithPath: destination).appendingPathComponent(name + ".png"))
            window.close()
            XCTAssertGreaterThan(bitmap.pixelsHigh, 500)
        }
    }
}
