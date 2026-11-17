import Foundation

/// Only these destinations may be launched; arbitrary caller URLs are never accepted.
public enum BrowserAction: String, CaseIterable, Identifiable, Sendable {
    case login, profile, inventory, tradeOffers, tradePrivacy, apiKey, backpackAPI, backpackExpanders, redeemWalletCode, activateGameKey, profileSettings, groups, accountDetails, steam
    public var id: String { rawValue }
    public var title: String {
        switch self {
        case .backpackAPI: return "backpack.tf API access"
        case .login: return "Steam login"
        case .profile: return "Profile"
        case .inventory: return "Inventory"
        case .tradeOffers: return "Trade offers"
        case .tradePrivacy: return "Trade URL page"
        case .apiKey: return "API key page"
        case .backpackExpanders: return "Buy backpack expanders"
        case .redeemWalletCode: return "Redeem wallet code"
        case .activateGameKey: return "Activate game key"
        case .profileSettings: return "Edit profile"
        case .groups: return "Groups"
        case .accountDetails: return "Account details"
        case .steam: return "Steam Community"
        }
    }
    public var url: URL {
        let value: String
        switch self {
        case .backpackAPI: value = "https://next.backpack.tf/account/api-access"
        case .login: value = "https://steamcommunity.com/login/home/"
        case .profile: value = "https://steamcommunity.com/my/"
        case .inventory: value = "https://steamcommunity.com/my/inventory/"
        case .tradeOffers: value = "https://steamcommunity.com/my/tradeoffers/"
        case .tradePrivacy: value = "https://steamcommunity.com/my/tradeoffers/privacy"
        case .apiKey: value = "https://steamcommunity.com/dev/apikey"
        case .backpackExpanders: return Self.backpackExpandersURL(quantity: 1)
        case .redeemWalletCode: value = "https://store.steampowered.com/account/redeemwalletcode"
        case .activateGameKey: value = "https://store.steampowered.com/account/registerkey"
        case .profileSettings: value = "https://steamcommunity.com/my/edit"
        case .groups: value = "https://steamcommunity.com/my/groups/"
        case .accountDetails: value = "https://store.steampowered.com/account/"
        case .steam: value = "https://steamcommunity.com/"
        }
        return URL(string: value)!
    }

    /// Steam's buy page takes the quantity as its last path component.
    public static let expanderQuantities = 1...10
    public static func backpackExpandersURL(quantity: Int) -> URL {
        let count = min(max(quantity, expanderQuantities.lowerBound), expanderQuantities.upperBound)
        return URL(string: "https://store.steampowered.com/buyitem/440/5050/\(count)")!
    }
    /// The closed set of pages Vault may launch and bind a browser grant to:
    /// every action, plus each backpack expander quantity.
    public static func isLaunchPage(_ value: String) -> Bool {
        allCases.contains { $0.url.absoluteString == value }
            || expanderQuantities.contains { backpackExpandersURL(quantity: $0).absoluteString == value }
    }
}

public enum BrowserPagePolicy {
    public static func isSteamPage(_ value: String) -> Bool {
        guard value.count <= 2_000, let parts = URLComponents(string: value) else { return false }
        return parts.scheme == "https" && parts.user == nil && parts.password == nil && parts.port == nil
            && ["steamcommunity.com", "store.steampowered.com"].contains(parts.host ?? "")
    }
    public static func isLoginPage(_ value: String) -> Bool {
        guard isSteamPage(value), let parts = URLComponents(string: value), parts.fragment == nil else { return false }
        return parts.path == "/login" || parts.path.hasPrefix("/login/")
    }
    public static func validAccountName(_ value: String) -> Bool {
        value.range(of: "^[A-Za-z0-9_]{1,64}$", options: .regularExpression) != nil
    }
    public static func validSteamID(_ value: String) -> Bool {
        value.range(of: "^7656119[0-9]{10}$", options: .regularExpression) != nil
    }
}
