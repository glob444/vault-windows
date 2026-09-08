import SwiftUI
import WebKit
import VaultCore

struct ConfirmationDetailView: View {
    @EnvironmentObject var model: VaultModel
    let accountID: UUID
    let confirmation: Confirmation
    let busy: Bool
    let back: () -> Void
    let action: (Bool) -> Void
    @State private var details: ConfirmationDetails?
    @State private var error: String?
    @State private var retry = 0
    @State private var pageReady = false

    var body: some View {
        VStack(spacing: 0) {
            HStack(spacing: 10) {
                Button(action: back) {
                    Image(systemName: "chevron.left").font(.system(size: 12, weight: .semibold))
                        .frame(width: 28, height: 28).background(.primary.opacity(0.06), in: RoundedRectangle(cornerRadius: 8))
                }.buttonStyle(.plain).help("Back to confirmations")
                VStack(alignment: .leading, spacing: 3) {
                    Text(confirmation.headline).font(.ui(14, .semibold)).lineLimit(1)
                    Text("Details from Steam · This account’s confirmation")
                        .font(.ui(11)).foregroundStyle(.secondary)
                }
                Spacer()
                if busy { ProgressView().controlSize(.small) }
            }.padding(.horizontal, 20).padding(.vertical, 12)
            if let details {
                SteamConfirmationPage(html: details.readOnlyHTML, onReady: { pageReady = true }, onFailure: {
                    self.details = nil
                    self.error = "The details viewer could not load. Try again."
                })
                    .clipShape(RoundedRectangle(cornerRadius: 12))
                    .padding(.horizontal, 20)
                    .accessibilityLabel("Steam confirmation details")
            } else if let error {
                VStack(spacing: 10) {
                    Image(systemName: "exclamationmark.bubble").font(.system(size: 22)).foregroundStyle(.orange)
                    Text("Couldn’t load details").font(.ui(16, .semibold))
                    Text(error).font(.ui(12)).foregroundStyle(.secondary).multilineTextAlignment(.center)
                    Button("Try again") { retry += 1 }.buttonStyle(.bordered)
                }.padding(20).frame(maxWidth: .infinity, maxHeight: .infinity)
            } else {
                VStack(spacing: 12) {
                    ProgressView().controlSize(.small)
                    Text("Loading details from Steam…").font(.ui(12)).foregroundStyle(.secondary)
                }.frame(maxWidth: .infinity, maxHeight: .infinity)
            }
            ConfirmationActionBar(confirmation: confirmation, action: action)
                .disabled(busy || !pageReady)
                .padding(.horizontal, 20).padding(.vertical, 14)
        }
        .task(id: retry) {
            details = nil; error = nil; pageReady = false
            do { details = try await model.confirmationDetails(confirmation, accountID: accountID) }
            catch is CancellationError { }
            catch { self.error = error.localizedDescription }
        }
    }
}

/// An ephemeral, passive rendering of the authenticated response. Authentication
/// stays in the routed transport: this web view never receives cookies, tokens or signed URLs.
struct SteamConfirmationPage: NSViewRepresentable {
    let html: String
    var onReady: () -> Void = {}
    var onFailure: () -> Void = {}
    func makeCoordinator() -> Coordinator { Coordinator() }
    func makeNSView(context: Context) -> WKWebView {
        Self.makeWebView(delegate: context.coordinator)
    }
    static func makeWebView(delegate: WKNavigationDelegate) -> WKWebView {
        let configuration = WKWebViewConfiguration()
        configuration.websiteDataStore = .nonPersistent()
        configuration.defaultWebpagePreferences.allowsContentJavaScript = false
        configuration.preferences.javaScriptCanOpenWindowsAutomatically = false
        let view = WKWebView(frame: .zero, configuration: configuration)
        view.navigationDelegate = delegate
        view.setValue(false, forKey: "drawsBackground")
        return view
    }
    func updateNSView(_ view: WKWebView, context: Context) {
        context.coordinator.onReady = onReady
        context.coordinator.onFailure = onFailure
        guard context.coordinator.loadedHTML != html else { return }
        context.coordinator.loadedHTML = html
        view.stopLoading()
        let coordinator = context.coordinator
        // Block resources at WebKit's loader as well as with the document CSP.
        // Do not load any supplied markup if the blocker cannot be installed.
        WKContentRuleListStore.default().compileContentRuleList(forIdentifier: "VaultOfflineConfirmation",
            encodedContentRuleList: #"[{"trigger":{"url-filter":"^[a-zA-Z]+://"},"action":{"type":"block"}}]"#) { rules, _ in
            guard coordinator.loadedHTML == html else { return }
            guard let rules else { coordinator.onFailure(); return }
            view.configuration.userContentController.removeAllContentRuleLists()
            view.configuration.userContentController.add(rules)
            coordinator.awaitingInitialLoad = true
            view.loadHTMLString(html, baseURL: nil)
        }
    }
    static func dismantleNSView(_ view: WKWebView, coordinator: Coordinator) {
        view.stopLoading()
        coordinator.loadedHTML = nil
        view.navigationDelegate = nil
        view.loadHTMLString("", baseURL: nil)
    }
    final class Coordinator: NSObject, WKNavigationDelegate {
        var loadedHTML: String?
        var awaitingInitialLoad = true
        var onReady: () -> Void = {}
        var onFailure: () -> Void = {}
        func webView(_ webView: WKWebView, didFinish navigation: WKNavigation!) { onReady() }
        func webView(_ webView: WKWebView, didFail navigation: WKNavigation!, withError error: Error) { onFailure() }
        func webView(_ webView: WKWebView, didFailProvisionalNavigation navigation: WKNavigation!, withError error: Error) { onFailure() }
        func webViewWebContentProcessDidTerminate(_ webView: WKWebView) { onFailure() }
        func webView(_ webView: WKWebView, decidePolicyFor navigationAction: WKNavigationAction,
                     decisionHandler: @escaping (WKNavigationActionPolicy) -> Void) {
            // Permit only the initial in-memory page, then block navigation.
            let url = navigationAction.request.url?.absoluteString
            let initial = awaitingInitialLoad && navigationAction.navigationType == .other
                && navigationAction.targetFrame?.isMainFrame == true
                && url == "about:blank"
            if initial { awaitingInitialLoad = false }
            decisionHandler(initial ? .allow : .cancel)
        }
    }
}

struct ConfirmationActionBar: View {
    let confirmation: Confirmation
    let action: (Bool) -> Void
    var body: some View {
        HStack(spacing: 10) {
            Button { action(false) } label: {
                Label(cancelTitle, systemImage: "xmark").frame(maxWidth: .infinity)
            }.buttonStyle(ConfirmationButtonStyle(primary: false))
            Button { action(true) } label: {
                Label(acceptTitle, systemImage: "checkmark").frame(maxWidth: .infinity)
            }.buttonStyle(ConfirmationButtonStyle(primary: true))
        }
    }
    private var acceptTitle: String {
        confirmation.kind == .trade ? "Confirm trade" : confirmation.kind == .marketListing ? "Confirm listing" : confirmation.acceptLabel
    }
    private var cancelTitle: String {
        confirmation.kind == .trade ? "Revoke offer" : confirmation.kind == .marketListing ? "Cancel listing" : confirmation.cancelLabel
    }
}

struct ConfirmationButtonStyle: ButtonStyle {
    let primary: Bool
    @Environment(\.isEnabled) private var enabled
    func makeBody(configuration: Configuration) -> some View {
        configuration.label
            .font(.ui(12, .semibold))
            .lineLimit(1)
            .padding(.horizontal, 10).frame(height: 34)
            .foregroundStyle(primary ? Color.white : Color(red: 0.95, green: 0.48, blue: 0.47))
            .background(primary ? Color.accentColor : Color.red.opacity(0.08), in: RoundedRectangle(cornerRadius: 9))
            .overlay(RoundedRectangle(cornerRadius: 9).strokeBorder(primary ? Color.white.opacity(0.12) : Color.red.opacity(0.16), lineWidth: 1))
            .opacity(enabled ? (configuration.isPressed ? 0.72 : 1) : 0.4)
    }
}
