import Foundation

/// Steam's read-only detail page. No session cookies are passed to the renderer.
public struct ConfirmationDetails: Equatable, Sendable {
    public let html: String

    public static func parse(_ data: Data, responseURL: URL?) throws -> ConfirmationDetails {
        if responseURL?.path.hasPrefix("/login") == true { throw SteamWebError.sessionExpired }
        guard data.count <= 4_000_000 else { throw SteamWebError.badResponse }
        var html: String
        if let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any] {
            if json["needauth"] as? Bool == true { throw SteamWebError.sessionExpired }
            guard json["success"] as? Bool == true, let body = json["html"] as? String else {
                throw SteamWebError.steam(json["message"] as? String ?? "Steam could not load this confirmation’s details. Refresh the list and try again.")
            }
            html = body
        } else {
            guard let body = String(data: data, encoding: .utf8) else { throw SteamWebError.badResponse }
            html = body
        }
        // A successful HTTP status can still contain Steam's sign-in/error page.
        guard html.range(of: "mobileconf", options: .caseInsensitive) != nil || html.range(of: "tradeoffer", options: .caseInsensitive) != nil else {
            throw SteamWebError.steam("Steam did not return confirmation details. Refresh the list or sign in again.")
        }
        html = html.trimmingCharacters(in: .whitespacesAndNewlines)
        return ConfirmationDetails(html: html)
    }

    /// Put the policy before all server-provided markup. Multiple CSPs intersect,
    /// so a page cannot loosen this policy. Scripts, forms, frames, and network
    /// connections are disabled, including remote images, fonts, and styles.
    public var readOnlyHTML: String {
        """
        <!doctype html><html><head><meta charset="utf-8">
        <meta http-equiv="Content-Security-Policy" content="default-src 'none'; script-src 'none'; connect-src 'none'; frame-src 'none'; object-src 'none'; form-action 'none'; base-uri 'none'; img-src data:; style-src 'unsafe-inline'; font-src 'none'; media-src 'none'">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <meta name="referrer" content="no-referrer">
        </head><body>\(html)
        <style>
        :root { color-scheme: dark; }
        html, body { margin: 0 !important; padding: 0 !important; background: #202223 !important; color: #f0f1f3 !important; font: 15px/1.5 -apple-system, BlinkMacSystemFont, sans-serif !important; }
        body { padding: 18px !important; box-sizing: border-box; overflow-wrap: anywhere; }
        #global_header, #global_actions, .responsive_header, #footer, .responsive_page_menu_ctn, .mobileconf_buttons, .mobileconf_footer { display: none !important; }
        form, input, button, iframe { display: none !important; }
        a { color: #80bcff !important; cursor: default !important; text-decoration: none !important; }
        img { max-width: 100%; }
        .mobileconf_details, .mobileconf_details_content, .tradeoffer, .tradeoffer_items, .tradeoffer_item_list { max-width: 100% !important; box-sizing: border-box; }
        .tradeoffer { width: 100% !important; margin: 0 !important; padding: 0 !important; }
        .tradeoffer_partner { position: static !important; display: block !important; margin-bottom: 10px !important; }
        .tradeoffer_items_ctn { background: #25292f !important; border: 1px solid #414751 !important; border-radius: 12px !important; padding: 14px !important; }
        .tradeoffer_items, .tradeoffer_items_ctn.inactive .tradeoffer_items { padding: 12px 0 !important; opacity: 1 !important; }
        .tradeoffer_items .tradeoffer_avatar { position: static !important; float: left !important; margin-right: 10px !important; }
        .tradeoffer_header { font-size: 18px !important; line-height: 1.5 !important; color: #f4f5f7 !important; }
        .tradeoffer_items_header { font-size: 16px !important; line-height: 1.5 !important; color: #f4f5f7 !important; margin-bottom: 12px !important; }
        .tradeoffer_item_list { display: flex !important; flex-wrap: wrap !important; gap: 8px !important; clear: both !important; }
        .tradeoffer_item_list .trade_item { flex: 0 0 88px !important; float: none !important; width: 88px !important; max-width: none !important; height: 88px !important; margin: 0 !important; border-radius: 8px !important; }
        .tradeoffer_items .trade_item img { width: 100% !important; height: 100% !important; object-fit: contain !important; }
        .tradeoffer_items .trade_item .item_currency_amount { top: auto !important; bottom: 4px !important; right: 5px !important; font-size: 15px !important; }
        .tradeoffer_footer { font-size: 14px !important; line-height: 1.5 !important; color: #c4cbd5 !important; }
        .tradeoffer_items_banner { white-space: normal !important; overflow: visible !important; font-size: 15px !important; line-height: 1.5 !important; }
        .tradeoffer_items_ctn .link_overlay { display: none !important; }
        </style></body></html>
        """
    }
}

extension SteamConfirmations {
    public func detailsRequest(for confirmation: Confirmation, time: Int64) throws -> URLRequest {
        guard confirmation.id.range(of: "^[0-9]+$", options: .regularExpression) != nil else { throw SteamWebError.badResponse }
        let items = queryItems(tag: "details", time: time)
        let url = URL(string: Self.base + "detailspage/" + confirmation.id + "?" + SteamHTTP.formEncode(items))!
        var request = URLRequest(url: url)
        request.setValue(SteamHTTP.mobileUA, forHTTPHeaderField: "User-Agent")
        request.setValue(session.cookieHeader, forHTTPHeaderField: "Cookie")
        request.setValue("text/html, application/json", forHTTPHeaderField: "Accept")
        return request
    }

    public func details(for confirmation: Confirmation, time: Int64) async throws -> ConfirmationDetails {
        let (data, http) = try await SteamHTTP.send(detailsRequest(for: confirmation, time: time), using: connection)
        try Self.checkAuth(http)
        return try ConfirmationDetails.parse(data, responseURL: http.url)
    }
}
