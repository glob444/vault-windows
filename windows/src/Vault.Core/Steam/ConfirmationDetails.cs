using System.Text.RegularExpressions;

namespace Vault.Core;

// Port of Sources/VaultCore/ConfirmationDetails.swift.
//
// - `responseURL?.path` is Foundation's percent-decoded path, read through SwiftURLComponents from the URL as written.
// - `range(of:options: .caseInsensitive)` with the ASCII needles "mobileconf" and "tradeoffer" is an ordinal
//   case-insensitive search. Foundation folds case fully, so it would also find the needle spelled with a
//   compatibility ligature ("ﬀ" for "ff"); ordinal search does not. Such a page is refused here, which errs on the
//   side of showing nothing.
// - The page is assembled from lines joined with "\n" rather than a raw string literal, so the bytes do not
//   depend on how the source file's line endings were checked out.

/// <summary>Steam's read-only detail page. No session cookies are passed to the renderer.</summary>
public sealed record ConfirmationDetails
{
    public required string Html { get; init; }

    public static ConfirmationDetails Parse(ReadOnlySpan<byte> data, Uri? responseURL)
    {
        if (responseURL is not null && (SwiftURLComponents.Parse(responseURL.OriginalString)?.Path ?? "").StartsWith("/login", StringComparison.Ordinal))
        {
            throw SteamWebError.SessionExpired;
        }
        if (data.Length > 4_000_000) throw SteamWebError.BadResponse;
        string html;
        if (VaultJson.ParseObject(data) is { } json)
        {
            if (SteamJSONBridge.AsBool(json["needauth"]) == true) throw SteamWebError.SessionExpired;
            if (SteamJSONBridge.AsBool(json["success"]) != true || SteamJSONBridge.AsString(json["html"]) is not { } body)
            {
                throw SteamWebError.Steam(SteamJSONBridge.AsString(json["message"])
                    ?? "Steam could not load this confirmation’s details. Refresh the list and try again.");
            }
            html = body;
        }
        else
        {
            html = ModelText.DecodeUtf8(data) ?? throw SteamWebError.BadResponse;
        }
        // A successful HTTP status can still contain Steam's sign-in/error page.
        if (!html.Contains("mobileconf", StringComparison.OrdinalIgnoreCase) && !html.Contains("tradeoffer", StringComparison.OrdinalIgnoreCase))
        {
            throw SteamWebError.Steam("Steam did not return confirmation details. Refresh the list or sign in again.");
        }
        html = html.TrimmingWhitespaceAndNewlines();
        return new ConfirmationDetails { Html = html };
    }

    /// <summary>
    /// Put the policy before all server-provided markup. Multiple CSPs intersect,
    /// so a page cannot loosen this policy. Scripts, forms, frames, and network
    /// connections are disabled, including remote images, fonts, and styles.
    /// </summary>
    public string ReadOnlyHTML => string.Join("\n",
        "<!doctype html><html><head><meta charset=\"utf-8\">",
        "<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; script-src 'none'; connect-src 'none'; frame-src 'none'; object-src 'none'; form-action 'none'; base-uri 'none'; img-src data:; style-src 'unsafe-inline'; font-src 'none'; media-src 'none'\">",
        "<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">",
        "<meta name=\"referrer\" content=\"no-referrer\">",
        "</head><body>" + Html,
        "<style>",
        ":root { color-scheme: dark; }",
        "html, body { margin: 0 !important; padding: 0 !important; background: #202223 !important; color: #f0f1f3 !important; font: 15px/1.5 -apple-system, BlinkMacSystemFont, sans-serif !important; }",
        "body { padding: 18px !important; box-sizing: border-box; overflow-wrap: anywhere; }",
        "#global_header, #global_actions, .responsive_header, #footer, .responsive_page_menu_ctn, .mobileconf_buttons, .mobileconf_footer { display: none !important; }",
        "form, input, button, iframe { display: none !important; }",
        "a { color: #80bcff !important; cursor: default !important; text-decoration: none !important; }",
        "img { max-width: 100%; }",
        ".mobileconf_details, .mobileconf_details_content, .tradeoffer, .tradeoffer_items, .tradeoffer_item_list { max-width: 100% !important; box-sizing: border-box; }",
        ".tradeoffer { width: 100% !important; margin: 0 !important; padding: 0 !important; }",
        ".tradeoffer_partner { position: static !important; display: block !important; margin-bottom: 10px !important; }",
        ".tradeoffer_items_ctn { background: #25292f !important; border: 1px solid #414751 !important; border-radius: 12px !important; padding: 14px !important; }",
        ".tradeoffer_items, .tradeoffer_items_ctn.inactive .tradeoffer_items { padding: 12px 0 !important; opacity: 1 !important; }",
        ".tradeoffer_items .tradeoffer_avatar { position: static !important; float: left !important; margin-right: 10px !important; }",
        ".tradeoffer_header { font-size: 18px !important; line-height: 1.5 !important; color: #f4f5f7 !important; }",
        ".tradeoffer_items_header { font-size: 16px !important; line-height: 1.5 !important; color: #f4f5f7 !important; margin-bottom: 12px !important; }",
        ".tradeoffer_item_list { display: flex !important; flex-wrap: wrap !important; gap: 8px !important; clear: both !important; }",
        ".tradeoffer_item_list .trade_item { flex: 0 0 88px !important; float: none !important; width: 88px !important; max-width: none !important; height: 88px !important; margin: 0 !important; border-radius: 8px !important; }",
        ".tradeoffer_items .trade_item img { width: 100% !important; height: 100% !important; object-fit: contain !important; }",
        ".tradeoffer_items .trade_item .item_currency_amount { top: auto !important; bottom: 4px !important; right: 5px !important; font-size: 15px !important; }",
        ".tradeoffer_footer { font-size: 14px !important; line-height: 1.5 !important; color: #c4cbd5 !important; }",
        ".tradeoffer_items_banner { white-space: normal !important; overflow: visible !important; font-size: 15px !important; line-height: 1.5 !important; }",
        ".tradeoffer_items_ctn .link_overlay { display: none !important; }",
        "</style></body></html>");
}

public sealed partial class SteamConfirmations
{
    // NSRegularExpression's "$" also matches before a final newline; "\z" keeps "123\n" out, as PORTING.md requires.
    [GeneratedRegex(@"\A[0-9]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex DigitsOnly();

    public URLRequest DetailsRequest(Confirmation confirmation, long time)
    {
        if (!DigitsOnly().IsMatch(confirmation.Id)) throw SteamWebError.BadResponse;
        var items = QueryItems(tag: "details", time: time);
        var url = Base + "detailspage/" + confirmation.Id + "?" + SteamHTTP.FormEncode(items);
        var request = new URLRequest(url);
        request.SetValue(SteamHTTP.MobileUA, forHTTPHeaderField: "User-Agent");
        request.SetValue(Session.CookieHeader, forHTTPHeaderField: "Cookie");
        request.SetValue("text/html, application/json", forHTTPHeaderField: "Accept");
        return request;
    }

    public async Task<ConfirmationDetails> DetailsAsync(Confirmation confirmation, long time, CancellationToken cancellationToken = default)
    {
        var (data, http) = await SteamHTTP.SendAsync(DetailsRequest(confirmation, time), Connection, cancellationToken).ConfigureAwait(false);
        CheckAuth(http);
        return ConfirmationDetails.Parse(data, responseURL: http.Url);
    }
}
