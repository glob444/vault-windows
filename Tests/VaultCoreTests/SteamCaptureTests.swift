import XCTest
@testable import VaultCore

final class SteamCaptureTests: XCTestCase {
    func testWalletCaptureIsLimitedToTheExactHTTPSStorePage() throws {
        let page = BrowserAction.redeemWalletCode.url.absoluteString
        XCTAssertEqual(page, "https://store.steampowered.com/account/redeemwalletcode")
        XCTAssertEqual(BrowserAction.backpackExpanders.url.absoluteString, "https://store.steampowered.com/buyitem/440/5050/1")
        XCTAssertEqual(SteamCapturePolicy.detail(for: page + "?l=turkish"), .walletCode)
        XCTAssertEqual(try SteamCapturePolicy.validatedValue(" aaaaa-bbbbb-ccccc ", detail: .walletCode, page: page, steamID: "76561198000000001"), "AAAAA-BBBBB-CCCCC")
        for invalidPage in [page.replacingOccurrences(of: "https:", with: "http:"), page + "#fragment", page + "/other",
                            "https://steamcommunity.com/account/redeemwalletcode", "https://store.steampowered.com.evil.test/account/redeemwalletcode"] {
            XCTAssertNil(SteamCapturePolicy.detail(for: invalidPage))
        }
        for value in ["short", "AAAAA\nBBBBB\nCCCCC", "<script>alert(1)</script>", String(repeating: "A", count: 65)] {
            XCTAssertThrowsError(try SteamCapturePolicy.validatedValue(value, detail: .walletCode, page: page, steamID: "76561198000000001"))
        }
    }
    func testExpanderQuantityPagesAreAClosedSetOfLaunchPages() throws {
        for quantity in BrowserAction.expanderQuantities {
            let url = BrowserAction.backpackExpandersURL(quantity: quantity).absoluteString
            XCTAssertEqual(url, "https://store.steampowered.com/buyitem/440/5050/\(quantity)")
            XCTAssertTrue(BrowserAction.isLaunchPage(url), url)
        }
        XCTAssertEqual(BrowserAction.expanderQuantities, 1...10)
        // Out-of-range quantities clamp instead of building a new page.
        XCTAssertEqual(BrowserAction.backpackExpandersURL(quantity: 0), BrowserAction.backpackExpandersURL(quantity: 1))
        XCTAssertEqual(BrowserAction.backpackExpandersURL(quantity: 99), BrowserAction.backpackExpandersURL(quantity: 10))
        for action in BrowserAction.allCases { XCTAssertTrue(BrowserAction.isLaunchPage(action.url.absoluteString), action.rawValue) }
        for bad in ["https://store.steampowered.com/buyitem/440/5050/0", "https://store.steampowered.com/buyitem/440/5050/11",
                    "https://store.steampowered.com/buyitem/440/5050/5?x=1", "https://store.steampowered.com/buyitem/440/5051/5",
                    "http://store.steampowered.com/buyitem/440/5050/5", "https://store.steampowered.com/", "https://evil.test/"] {
            XCTAssertFalse(BrowserAction.isLaunchPage(bad), bad)
        }
        let tokens = try BrowserCaptureTokens(extensionID: String(repeating: "a", count: 32))
        let five = BrowserAction.backpackExpandersURL(quantity: 5).absoluteString
        XCTAssertNoThrow(try tokens.issue(AssistBinding(accountID: UUID(), accountName: "account_one", steamID: "76561198000000001", pageURL: five)))
        XCTAssertThrowsError(try tokens.issue(AssistBinding(accountID: UUID(), accountName: "account_one", steamID: "76561198000000001",
                                                            pageURL: "https://store.steampowered.com/buyitem/440/5050/11")))
    }
    func testGameKeyCaptureIsLimitedToTheExactHTTPSActivationPage() throws {
        let page = BrowserAction.activateGameKey.url.absoluteString
        XCTAssertEqual(page, "https://store.steampowered.com/account/registerkey")
        XCTAssertEqual(SteamCapturePolicy.detail(for: page + "?l=turkish"), .gameKey)
        XCTAssertEqual(try SteamCapturePolicy.validatedValue(" aaaaa-bbbbb-ccccc ", detail: .gameKey, page: page, steamID: "76561198000000001"), "AAAAA-BBBBB-CCCCC")
        for invalidPage in [page.replacingOccurrences(of: "https:", with: "http:"), page + "#fragment", page + "/other",
                            "https://steamcommunity.com/account/registerkey", "https://store.steampowered.com.evil.test/account/registerkey"] {
            XCTAssertNil(SteamCapturePolicy.detail(for: invalidPage))
        }
        for value in ["short", "AAAAA\nBBBBB\nCCCCC", "<script>alert(1)</script>", String(repeating: "A", count: 65)] {
            XCTAssertThrowsError(try SteamCapturePolicy.validatedValue(value, detail: .gameKey, page: page, steamID: "76561198000000001"))
        }
    }
    private let steamID = "76561198000000001"
    private let apiKey = "0123456789ABCDEF0123456789ABCDEF"
    private let tradeURL = "https://steamcommunity.com/tradeoffer/new/?partner=39734273&token=Ab_c-123"
    private let apiPage = "https://steamcommunity.com/dev/apikey"
    private var binding: AssistBinding { AssistBinding(accountID: UUID(), accountName: "example", steamID: steamID, pageURL: apiPage) }

    func testPageAndValueValidation() throws {
        let tradePage = "https://steamcommunity.com/profiles/\(steamID)/tradeoffers/privacy"
        XCTAssertEqual(try SteamCapturePolicy.validatedValue(apiKey, detail: .apiKey, page: apiPage, steamID: steamID), apiKey)
        XCTAssertEqual(try SteamCapturePolicy.validatedValue(tradeURL, detail: .tradeURL, page: tradePage, steamID: steamID), tradeURL)
        for page in ["https://steamcommunity.com.evil.test/dev/apikey", "http://steamcommunity.com/dev/apikey", "https://user@steamcommunity.com/dev/apikey", "https://steamcommunity.com:444/dev/apikey", "https://steamcommunity.com/market/", apiPage + "#untrusted"] {
            XCTAssertNil(SteamCapturePolicy.detail(for: page))
        }
        for value in [tradeURL + "&extra=1", tradeURL + "#fragment", tradeURL.replacingOccurrences(of: "steamcommunity.com", with: "evil.test"), tradeURL.replacingOccurrences(of: "39734273", with: "39734274")] {
            XCTAssertThrowsError(try SteamCapturePolicy.validatedValue(value, detail: .tradeURL, page: tradePage, steamID: steamID))
        }
        XCTAssertThrowsError(try SteamCapturePolicy.validatedValue(apiKey, detail: .apiKey, page: tradePage, steamID: steamID))
        XCTAssertThrowsError(try SteamCapturePolicy.validatedValue("invalid-key", detail: .apiKey, page: apiPage, steamID: steamID))
        XCTAssertThrowsError(try SteamCapturePolicy.validatedValue(tradeURL, detail: .tradeURL, page: tradePage.replacingOccurrences(of: steamID, with: "76561198000000002"), steamID: steamID))
    }

    func testProfileCaptureIsNormalizedAndNeverSavesAnotherNumericAccount() throws {
        let profile = "https://steamcommunity.com/profiles/\(steamID)"
        XCTAssertEqual(try SteamCapturePolicy.validatedValue(profile + "/", detail: .profileURL, page: profile, steamID: steamID), profile)
        XCTAssertThrowsError(try SteamCapturePolicy.validatedValue(profile, detail: .profileURL, page: "https://steamcommunity.com/profiles/76561198000000002", steamID: steamID))
        XCTAssertThrowsError(try SteamCapturePolicy.validatedValue("https://steamcommunity.com/profiles/76561198000000002", detail: .profileURL, page: profile, steamID: steamID))
    }

    func testCaptureGrantHasIndependentIdentityExpiryAndRevocation() throws {
        var clock: TimeInterval = 100
        let tokens = try BrowserCaptureTokens(extensionID: String(repeating: "a", count: 32), now: { clock })
        let binding = binding, origin = tokens.extensionOrigin
        let token = try tokens.issue(binding)
        func check(_ token: String, _ b: AssistBinding? = nil, origin o: String? = nil, observed: String? = nil, page: String? = nil) throws {
            try tokens.validate(token, binding: b ?? binding, origin: o ?? origin, observedSteamID: observed ?? steamID, page: page ?? apiPage)
        }
        XCTAssertNoThrow(try check(token))
        XCTAssertNoThrow(try check(token), "Write-only captures can repeat when a page value changes")
        XCTAssertThrowsError(try check(token, AssistBinding(accountID: UUID(), accountName: binding.accountName, steamID: steamID, pageURL: apiPage)))
        XCTAssertThrowsError(try check(token, origin: "https://steamcommunity.com"))
        XCTAssertThrowsError(try check(token, observed: "76561198000000002"))
        XCTAssertThrowsError(try check(token, page: "https://steamcommunity.com/login/"))
        let loginTokens = try LoginAssistTokens(extensionID: String(repeating: "a", count: 32))
        let loginToken = try loginTokens.issue(binding, purpose: .bind)
        XCTAssertThrowsError(try check(loginToken))
        XCTAssertThrowsError(try loginTokens.consume(token, binding: binding, purpose: .bind, origin: origin))
        clock += BrowserCaptureTokens.lifetime
        XCTAssertThrowsError(try check(token))
        let next = try tokens.issue(binding)
        tokens.revoke(accountID: binding.accountID)
        XCTAssertThrowsError(try check(next))
        let last = try tokens.issue(binding)
        tokens.revokeAll()
        XCTAssertThrowsError(try check(last))
    }

    func testOldAccountsStayOptedOutAndAliasesAreRecognizedAsSecrets() throws {
        let old = Account(displayName: "Example", login: "example")
        let data = try JSONEncoder().encode(old)
        XCTAssertFalse(String(decoding: data, as: UTF8.self).contains("steamDetailsOptions"))
        XCTAssertNil(try JSONDecoder().decode(Account.self, from: data).steamDetailsOptions)
        XCTAssertFalse(SteamDetailsOptions().enabled)
        XCTAssertTrue(SteamDetail.apiKey.matches(Field(label: "API key", value: "")))
        XCTAssertTrue(SteamDetail.tradeURL.matches(Field(label: "Trade link", value: "")))
        XCTAssertEqual(Field.presetKind(for: "Steam API key"), .secret)
        var enabled = old; enabled.steamDetailsOptions = SteamDetailsOptions(); enabled.steamDetailsOptions?.enabled = true
        XCTAssertEqual(try JSONDecoder().decode(Account.self, from: JSONEncoder().encode(enabled)), enabled)
    }

    func testOpeningAnotherTabKeepsEarlierCaptureGrantValidUntilExplicitRevocation() throws {
        let tokens = try BrowserCaptureTokens(extensionID: String(repeating: "a", count: 32))
        let first = binding
        let second = AssistBinding(accountID: first.accountID, accountName: first.accountName, steamID: steamID,
                                   pageURL: BrowserAction.tradePrivacy.url.absoluteString)
        let a = try tokens.issue(first), b = try tokens.issue(second)
        for (token, binding) in [(a, first), (b, second)] {
            XCTAssertNoThrow(try tokens.validate(token, binding: binding, origin: tokens.extensionOrigin, observedSteamID: steamID, page: apiPage))
        }
        tokens.revoke(accountID: first.accountID)
        for (token, binding) in [(a, first), (b, second)] {
            XCTAssertThrowsError(try tokens.validate(token, binding: binding, origin: tokens.extensionOrigin, observedSteamID: steamID, page: apiPage))
        }
    }

    func testBackpackCaptureRequiresExactPageKindAndCredentialShape() throws {
        let page = BrowserAction.backpackAPI.url.absoluteString
        let key = String(repeating: "a", count: 24)
        for detail in [SteamDetail.backpackAPIKey, .backpackAccessToken] {
            XCTAssertEqual(try SteamCapturePolicy.validatedValue(key, detail: detail, page: page, steamID: "76561198000000001"), key)
            XCTAssertEqual(detail.kind, .secret)
            for invalid in [page + "?key=x", page + "#x", page + "/other", page.replacingOccurrences(of: "https:", with: "http:"),
                            page.replacingOccurrences(of: "next.backpack.tf", with: "next.backpack.tf.evil.test"), "https://steamcommunity.com/dev/apikey"] {
                XCTAssertThrowsError(try SteamCapturePolicy.validatedValue(key, detail: detail, page: invalid, steamID: "76561198000000001"))
            }
            for invalid in ["", key + "a", " " + key, key + "\n", String(repeating: "z", count: 24)] {
                XCTAssertThrowsError(try SteamCapturePolicy.validatedValue(invalid, detail: detail, page: page, steamID: "76561198000000001"))
            }
        }
        XCTAssertFalse(SteamCapturePolicy.allows(.apiKey, on: page))
        XCTAssertFalse(SteamDetail.apiKey.matches(Field(label: SteamDetail.backpackAPIKey.label, value: key, kind: .secret)))
        XCTAssertFalse(SteamDetail.backpackAPIKey.matches(Field(label: "Steam API key", value: key, kind: .secret)))
        XCTAssertFalse(BrowserPagePolicy.isLoginPage(page))
    }
}
