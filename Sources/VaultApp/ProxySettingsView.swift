import SwiftUI
import VaultCore

/// The same editor serves global settings and an account's Network tab.
struct ProxySettingsPane: View {
    @EnvironmentObject var model: VaultModel
    var accountID: UUID? = nil
    @State private var draft = ProxySettings()
    @State private var baseline = ProxySettings()
    @State private var feedback: String?
    @State private var failed = false
    @State private var testing = false
    private let accent = Color.accentColor

    private var rule: AccountProxyRule { accountID.map { draft.rule(for: $0) } ?? AccountProxyRule() }
    private var active: Bool { accountID.map { draft.requiresProxy(for: $0) } ?? draft.enabled }
    private var savedActive: Bool { accountID.map { model.proxySettings.requiresProxy(for: $0) } ?? model.proxySettings.enabled }
    private var dirty: Bool { draft != baseline }
    private var custom: Bool { accountID == nil || rule.mode == .custom }
    private var endpoint: Binding<ProxyEndpoint> {
        Binding(get: { accountID == nil ? draft.endpoint : rule.endpoint }, set: { value in
            if let accountID { var r = rule; r.endpoint = value; draft.accounts[accountID.uuidString] = r }
            else { draft.endpoint = value }
        })
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 18) {
            if model.unlocked {
                hero
                routing
                if custom { server }
                coverage
                if let feedback {
                    Label { Text(feedback).fixedSize(horizontal: false, vertical: true) } icon: {
                        Image(systemName: failed ? "exclamationmark.circle" : "checkmark.circle")
                    }.font(.ui(11)).foregroundStyle(failed ? Color.orange : Color.secondary)
                }
                HStack(spacing: 10) {
                    if testing { ProgressView().controlSize(.small) }
                    Button(testing ? "Testing…" : "Test saved proxy") { test() }
                        .disabled(testing || dirty || !savedActive)
                        .help("Contacts Steam’s clock through the saved proxy. Never tests a direct route.")
                    Spacer(minLength: 4)
                    if dirty { Button("Revert") { reload() }.buttonStyle(.plain).foregroundStyle(.secondary) }
                    Button("Apply changes") { apply() }.buttonStyle(.borderedProminent).tint(accent)
                        .disabled(!dirty || testing)
                }.controlSize(.regular).font(.ui(11, .medium))
                Label("Credentials are encrypted inside your vault", systemImage: "lock.fill")
                    .font(.ui(10)).foregroundStyle(.tertiary)
            } else {
                VStack(spacing: 14) {
                    Image(systemName: "network.badge.shield.half.filled").font(.system(size: 34)).foregroundStyle(accent)
                    Text("Your network settings are locked").font(.ui(16, .semibold))
                    Text("Unlock Vault to configure proxies. Vault makes no Steam requests before your encrypted settings are loaded.")
                        .font(.ui(12)).foregroundStyle(.secondary).multilineTextAlignment(.center)
                    Button("Unlock Vault") { model.unlock() }.buttonStyle(.borderedProminent).tint(accent)
                }.padding(30).frame(maxWidth: .infinity).background(card)
            }
        }
        .onAppear { reload() }
        .onChange(of: accountID) { _, _ in reload() }
        .onChange(of: model.unlocked) { _, _ in reload() }
        .onChange(of: model.proxySettings) { _, _ in
            if !dirty { reload() }
            else { feedback = "Network settings changed in another window. Revert to load the latest settings."; failed = true }
        }
    }

    private var hero: some View {
        VStack(alignment: .leading, spacing: 16) {
            HStack(alignment: .top, spacing: 12) {
                Image(systemName: "network.badge.shield.half.filled")
                    .font(.system(size: 25, weight: .medium)).foregroundStyle(accent)
                    .frame(width: 48, height: 48).background(accent.opacity(0.13), in: RoundedRectangle(cornerRadius: 14))
                VStack(alignment: .leading, spacing: 5) {
                    Text("\(accountID == nil ? "Global" : "Account") connection").font(.ui(18, .bold))
                    Text("Choose the route Steam sees.").font(.ui(12)).foregroundStyle(.secondary)
                }
                Spacer(minLength: 0)
            }
            HStack(spacing: 6) {
                Circle().fill(dirty ? Color.orange : savedActive ? accent : Color.secondary).frame(width: 6, height: 6)
                Text(dirty ? "Unsaved changes" : savedActive ? "Proxy required" : "Direct connection")
                    .font(.ui(10, .semibold))
                Spacer()
                if savedActive { Label("No direct fallback", systemImage: "lock.shield").font(.ui(10, .medium)).foregroundStyle(accent) }
            }
            HStack(spacing: 8) {
                routeNode("This Mac", icon: "desktopcomputer")
                Image(systemName: "arrow.right").foregroundStyle(.tertiary)
                routeNode(active ? "Proxy" : "Direct", icon: active ? "server.rack" : "network")
                Image(systemName: "arrow.right").foregroundStyle(.tertiary)
                routeNode("Steam", icon: "cloud")
            }.font(.ui(10))
        }
        .padding(18)
        .background(LinearGradient(colors: [accent.opacity(0.09), accent.opacity(0.025)], startPoint: .topLeading, endPoint: .bottomTrailing), in: RoundedRectangle(cornerRadius: 16))
        .overlay(RoundedRectangle(cornerRadius: 16).strokeBorder(accent.opacity(0.17)))
    }
    private func routeNode(_ title: String, icon: String) -> some View {
        Label(title, systemImage: icon).frame(maxWidth: .infinity).padding(.vertical, 9)
            .background(Color(nsColor: .controlBackgroundColor).opacity(0.8), in: RoundedRectangle(cornerRadius: 8))
    }
    private var routing: some View {
        VStack(alignment: .leading, spacing: 12) {
            if let accountID {
                Text("ROUTING").font(.ui(9, .semibold)).tracking(1.2).foregroundStyle(.secondary)
                Picker("Account route", selection: Binding(get: { rule.mode }, set: { mode in
                    var r = rule; r.mode = mode; draft.accounts[accountID.uuidString] = r
                })) {
                    Text("Use global").tag(AccountProxyRule.Mode.inherit)
                    Text("Direct / off").tag(AccountProxyRule.Mode.direct)
                    Text("Custom proxy").tag(AccountProxyRule.Mode.custom)
                }.pickerStyle(.segmented).labelsHidden()
                Text(rule.mode == .inherit ? "Follows the global default, currently \(draft.enabled ? "proxy enabled" : "direct")." : rule.mode == .direct ? "Proxy is disabled for this account. Steam will see your direct connection’s IP, even if the global proxy is on." : "A dedicated proxy for this account. It stays enabled even when the global proxy is off.")
                    .font(.ui(11)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
            } else {
                HStack {
                    VStack(alignment: .leading, spacing: 4) {
                        Text("Enable global proxy").font(.ui(13, .semibold))
                        Text("Default for accounts set to Use global.").font(.ui(11)).foregroundStyle(.secondary)
                    }
                    Spacer()
                    Toggle("Enable global proxy", isOn: $draft.enabled).labelsHidden()
                        .toggleStyle(.switch).controlSize(.small).tint(accent)
                }
                Text("Account overrides stay in effect. Turning this off keeps your saved proxy details.")
                    .font(.ui(11)).foregroundStyle(.secondary)
                if draft.accounts.values.contains(where: { $0.mode != .inherit }) {
                    let direct = draft.accounts.values.filter { $0.mode == .direct }.count
                    let custom = draft.accounts.values.filter { $0.mode == .custom }.count
                    Label("\(custom) custom · \(direct) explicitly direct", systemImage: "person.2")
                        .font(.ui(10, .medium)).foregroundStyle(accent)
                }
            }
        }.padding(16).frame(maxWidth: .infinity, alignment: .leading).background(card)
    }
    private var server: some View {
        VStack(alignment: .leading, spacing: 13) {
            HStack {
                Text("PROXY SERVER").font(.ui(9, .semibold)).tracking(1.2).foregroundStyle(.secondary)
                Spacer()
                Picker("Proxy protocol", selection: endpoint.kind) {
                    ForEach(ProxyEndpoint.Kind.allCases, id: \.self) { Text($0.title).tag($0) }
                }.labelsHidden().frame(width: 105).controlSize(.small)
            }
            HStack(spacing: 10) {
                field("Host", text: endpoint.host, placeholder: "proxy.example.com")
                field("Port", text: endpoint.port, placeholder: "8080").frame(width: 76)
            }
            Divider()
            HStack(alignment: .top, spacing: 10) {
                field("Username · optional", text: endpoint.username, placeholder: "Username")
                VStack(alignment: .leading, spacing: 6) {
                    Text("Password").font(.ui(10, .medium)).foregroundStyle(.secondary)
                    SecureField("Password", text: endpoint.password).textFieldStyle(.plain)
                        .padding(9).background(inputBackground)
                }
            }
            Label("Destination DNS is resolved by the proxy", systemImage: "arrow.triangle.branch")
                .font(.ui(10)).foregroundStyle(.secondary)
        }.padding(16).background(card).font(.ui(12))
    }
    private func field(_ title: String, text: Binding<String>, placeholder: String) -> some View {
        VStack(alignment: .leading, spacing: 6) {
            Text(title).font(.ui(10, .medium)).foregroundStyle(.secondary)
            TextField(placeholder, text: text).textFieldStyle(.plain).disableAutocorrection(true)
                .padding(9).background(inputBackground)
        }
    }
    private var coverage: some View {
        VStack(alignment: .leading, spacing: 10) {
            Text("WHEN PROXY IS ENABLED").font(.ui(9, .semibold)).tracking(1.2).foregroundStyle(.secondary)
            coverageRow("Sign-in & confirmations", detail: "Use the proxy or stop", icon: "checkmark.shield", color: accent)
            coverageRow("Account Chrome browser", detail: "Uses the saved proxy; keep Vault unlocked", icon: "globe", color: accent)
            coverageRow("TF2 utilities", detail: "Blocked to prevent direct traffic", icon: "hand.raised", color: .secondary)
            coverageRow("Confirmation previews", detail: "Remote images and page resources disabled", icon: "photo", color: .secondary)
            Text("Applies to Vault. The separate Steam app, games, and browsers opened outside Vault are not routed by these settings.")
                .font(.ui(10)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
        }.padding(.horizontal, 2)
    }
    private func coverageRow(_ title: String, detail: String, icon: String, color: Color) -> some View {
        HStack(spacing: 9) {
            Image(systemName: icon).foregroundStyle(color).frame(width: 17)
            VStack(alignment: .leading, spacing: 2) {
                Text(title).font(.ui(11, .medium))
                Text(detail).font(.ui(10)).foregroundStyle(.secondary)
            }
        }
    }
    private var card: some View {
        RoundedRectangle(cornerRadius: 13).fill(Color(nsColor: .windowBackgroundColor))
            .overlay(RoundedRectangle(cornerRadius: 13).strokeBorder(.primary.opacity(0.06)))
    }
    private var inputBackground: some View {
        RoundedRectangle(cornerRadius: 7).fill(Color(nsColor: .controlBackgroundColor))
            .overlay(RoundedRectangle(cornerRadius: 7).strokeBorder(.primary.opacity(0.09)))
    }
    private func reload() {
        draft = model.proxySettings; baseline = draft; feedback = nil; failed = false
    }
    private func apply() {
        guard model.proxySettings == baseline else { feedback = "Settings changed in another window. Revert before editing again."; failed = true; return }
        do { try model.saveProxySettings(draft); baseline = draft; feedback = "Saved. New Steam requests use this route."; failed = false }
        catch { feedback = error.localizedDescription; failed = true }
    }
    private func test() {
        guard savedActive, !dirty else { return }
        testing = true; feedback = nil
        let connection = model.steamNetwork.connection(for: accountID)
        Task {
            defer { testing = false }
            do {
                var request = URLRequest(url: URL(string: "https://api.steampowered.com/ITwoFactorService/QueryTime/v1/")!)
                request.httpMethod = "POST"; request.httpBody = Data("steamid=0".utf8)
                request.setValue("application/x-www-form-urlencoded", forHTTPHeaderField: "Content-Type")
                let (data, response) = try await connection.send(request)
                let json = try JSONSerialization.jsonObject(with: data) as? [String: Any]
                guard response.statusCode == 200, let body = json?["response"] as? [String: Any], body["server_time"] != nil else { throw SteamWebError.badResponse }
                feedback = "Steam replied through the saved proxy. No direct route was used."; failed = false
            } catch { feedback = error.localizedDescription; failed = true }
        }
    }
}
