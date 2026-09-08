import SwiftUI
import ServiceManagement
import VaultCore

struct VaultSettingsView: View {
    @EnvironmentObject var model: VaultModel
    @State private var page: Page = .security
    @State private var loginStatus = SMAppService.mainApp.status
    @State private var loginBusy = false
    @State private var loginError: String?
    @State private var confirmClearHistory = false
    enum Page: String, CaseIterable, Identifiable {
        case security = "Security", general = "General", browser = "Browser", network = "Network", cargo = "Cargo"
        var id: String { rawValue }
        var icon: String {
            switch self { case .security: "lock.shield"; case .general: "slider.horizontal.3"; case .browser: "globe"; case .network: "network.badge.shield.half.filled"; case .cargo: "shippingbox" }
        }
        var subtitle: String {
            switch self {
            case .security: "Locking and copied values"
            case .general: "Appearance and everyday behavior"
            case .browser: "Browser availability and account profiles"
            case .network: "Proxy routing and IP protection"
            case .cargo: "Pairing and granted account access"
            }
        }
    }

    var body: some View {
        HStack(spacing: 0) {
            VStack(alignment: .leading, spacing: 6) {
                Text("Vault").font(.ui(20, .bold)).padding(.horizontal, 10).padding(.top, 10).padding(.bottom, 18)
                ForEach(Page.allCases) { item in
                    Button { page = item } label: {
                        Label(item.rawValue, systemImage: item.icon)
                            .font(.ui(12, page == item ? .semibold : .regular))
                            .foregroundStyle(page == item ? Color.primary : Color.secondary)
                            .frame(maxWidth: .infinity, alignment: .leading).padding(10)
                            .background(page == item ? Color.accentColor.opacity(0.12) : .clear, in: RoundedRectangle(cornerRadius: 9))
                    }.buttonStyle(.plain)
                }
                Spacer()
                Text("Version \(Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String ?? "0.1.0")")
                    .font(.ui(10)).foregroundStyle(.tertiary).padding(10)
            }.padding(12).frame(width: 144)
                .background(Color(nsColor: .windowBackgroundColor))
            Divider()
            ScrollView {
                VStack(alignment: .leading, spacing: 20) {
                    VStack(alignment: .leading, spacing: 5) {
                        Text(page.rawValue).font(.ui(23, .bold))
                        Text(page.subtitle).font(.ui(12)).foregroundStyle(.secondary)
                    }.padding(.bottom, 2)
                    switch page {
                    case .security: security
                    case .general: general
                    case .browser: browser
                    case .network: ProxySettingsPane()
                    case .cargo: CargoSettingsPane(service: model.cargo)
                    }
                }.padding(24).frame(maxWidth: .infinity, alignment: .leading)
            }.background(Color(nsColor: .controlBackgroundColor))
        }
        .frame(width: 690, height: page == .network ? 740 : 540)
        .font(.ui(12))
        .onAppear { model.windowDidAppear("settings"); refreshLoginStatus() }
        .onDisappear { model.windowDidDisappear("settings") }
        .onReceive(NotificationCenter.default.publisher(for: NSApplication.didBecomeActiveNotification)) { _ in refreshLoginStatus() }
        .confirmationDialog("Clear change history?", isPresented: $confirmClearHistory) {
            Button("Clear change history", role: .destructive) { model.clearHistory() }
            Button("Cancel", role: .cancel) { model.cancelAuthorization(.clearHistory) }
        } message: {
            Text("This removes saved edit versions and unused attachments. Deleted accounts and their restore snapshots are kept.")
        }
        .onChange(of: model.unlocked) { _, unlocked in if !unlocked { confirmClearHistory = false } }
    }

    private var security: some View {
        VStack(alignment: .leading, spacing: 18) {
            section("Auto-lock") {
                setting("Lock after inactivity", detail: "Time since your last interaction with Vault.") {
                    Picker("Lock after inactivity", selection: $model.preferences.autoLockSeconds) {
                        ForEach(VaultPreferences.autoLockOptions, id: \.self) { seconds in Text(duration(seconds)).tag(seconds) }
                    }.labelsHidden().frame(width: 125)
                }
                Divider().padding(.leading, 14)
                setting("Lock on sleep", detail: "Also locks when the display sleeps or you switch Mac users.") {
                    Toggle("Lock on sleep", isOn: $model.preferences.lockOnSleep).labelsHidden().toggleStyle(.switch).controlSize(.small)
                }
            }
            section("Clipboard") {
                setting("Clear copied values after", detail: "Only clears the clipboard if it still contains a Vault copy.") {
                    Picker("Clear copied values after", selection: $model.preferences.clearClipboardSeconds) {
                        ForEach(VaultPreferences.clipboardOptions, id: \.self) { seconds in Text(duration(seconds)).tag(seconds) }
                    }.labelsHidden().frame(width: 125)
                }
                Divider().padding(.leading, 14)
                setting("Clear when Vault locks") {
                    Toggle("Clear when Vault locks", isOn: $model.preferences.clearClipboardOnLock).labelsHidden().toggleStyle(.switch).controlSize(.small)
                }
            }
            section("History & deleted accounts") {
                setting("Automatically delete forever after", detail: "Deleted accounts only. Applied when Vault unlocks.") {
                    Picker("Automatically delete forever after", selection: $model.preferences.deletedRetentionDays) {
                        ForEach(VaultPreferences.deletedRetentionOptions, id: \.self) { days in
                            Text(days == 0 ? "Never" : "\(days) days").tag(days)
                        }
                    }.labelsHidden().frame(width: 125)
                }
                Divider().padding(.leading, 14)
                VStack(alignment: .leading, spacing: 10) {
                    if model.unlocked {
                        Text(String(format: "History: %d entries, %d deleted accounts, %.2f MB",
                                    model.history?.entries.count ?? 0, model.deletedEntries.count, Double(model.historyByteCount) / 1_000_000))
                            .font(.ui(11)).foregroundStyle(.secondary)
                    } else {
                        Text("Unlock Vault to manage history.").font(.ui(11)).foregroundStyle(.secondary)
                    }
                    Button("Clear history…") {
                        Task { if await model.authorize(.clearHistory) { confirmClearHistory = true } }
                    }.disabled(!model.unlocked || model.history?.entries.contains(where: { $0.kind == .changed }) != true)
                }.padding(14).frame(maxWidth: .infinity, alignment: .leading)
            }
            Label(model.unlocked ? "Vault is unlocked" : "Vault is locked", systemImage: model.unlocked ? "lock.open" : "lock.fill")
                .font(.ui(11)).foregroundStyle(.secondary)
        }
    }

    private var general: some View {
        VStack(alignment: .leading, spacing: 18) {
            section("Startup & appearance") {
                setting("Launch at login", detail: loginDescription) {
                    Toggle("Launch at login", isOn: Binding(get: { loginStatus == .enabled || loginStatus == .requiresApproval }, set: setLaunchAtLogin))
                        .labelsHidden().toggleStyle(.switch).controlSize(.small).disabled(loginBusy)
                }
                if loginStatus == .requiresApproval {
                    Button("Login Items…") { SMAppService.openSystemSettingsLoginItems() }.padding(.horizontal, 14).padding(.bottom, 12)
                }
                if let loginError { Text(loginError).font(.ui(11)).foregroundStyle(.secondary).padding(.horizontal, 14).padding(.bottom, 12) }
                Divider().padding(.leading, 14)
                setting("Appearance") {
                    Picker("Appearance", selection: $model.preferences.appearance) {
                        Text("System").tag(VaultPreferences.Appearance.system)
                        Text("Light").tag(VaultPreferences.Appearance.light)
                        Text("Dark").tag(VaultPreferences.Appearance.dark)
                    }.labelsHidden().frame(width: 125)
                }
                Divider().padding(.leading, 14)
                setting("Keep Vault in the Dock", detail: "The menu-bar icon is always available.") {
                    Toggle("Keep Vault in the Dock", isOn: $model.preferences.keepInDock).labelsHidden().toggleStyle(.switch).controlSize(.small)
                }
            }
            section("Account list") {
                setting("Hide login codes", detail: "Codes remain visible in the selected account’s details.") {
                    Toggle("Hide login codes", isOn: $model.preferences.hideListCodes).labelsHidden().toggleStyle(.switch).controlSize(.small)
                }
                Divider().padding(.leading, 14)
                setting("Copy code when clicking an account", detail: "When off, clicking only selects the account.") {
                    Toggle("Copy code when clicking an account", isOn: $model.preferences.copyCodeOnClick).labelsHidden().toggleStyle(.switch).controlSize(.small)
                }
            }
        }
    }

    private var browser: some View {
        VStack(alignment: .leading, spacing: 18) {
            section("Account browser") {
                VStack(alignment: .leading, spacing: 14) {
                    HStack(spacing: 12) {
                        Image(systemName: "globe").font(.system(size: 24)).foregroundStyle(.blue)
                            .frame(width: 46, height: 46).background(Color.blue.opacity(0.1), in: RoundedRectangle(cornerRadius: 12))
                        VStack(alignment: .leading, spacing: 5) {
                            Text(model.browser.chromeExecutable?.lastPathComponent ?? "No browser detected").font(.ui(14, .semibold))
                            Text(model.browser.availabilityText).font(.ui(11)).foregroundStyle(.secondary)
                        }
                    }
                    Divider()
                    HStack {
                        Button("Choose browser…") { model.browser.chooseChrome() }
                        Spacer()
                        Button("Detect automatically") {
                            UserDefaults.standard.removeObject(forKey: "VaultBrowserExecutable")
                            model.statusMessage = model.browser.availabilityText
                        }.buttonStyle(.link)
                    }
                }.padding(14)
            }
            VStack(alignment: .leading, spacing: 10) {
                Label("Each account has its own saved browser session.", systemImage: "person.crop.square")
                Label("Opening a Steam page from Vault fills this account’s login automatically. Use the extension to refill or enter a Guard code.", systemImage: "key")
                Label("Autosave reads Steam details. Save notices appear in Vault.", systemImage: "eye")
                Label("Confirmations and backpack tools work without Chrome.", systemImage: "checkmark.circle")
            }.font(.ui(11)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
        }
    }

    private var loginDescription: String {
        if loginBusy { return "Updating…" }
        switch loginStatus {
        case .enabled: return "Enabled for this Mac user."
        case .requiresApproval: return "Waiting for approval in macOS Login Items."
        case .notFound: return "Launch service unavailable for this app."
        case .notRegistered: return "Off"
        @unknown default: return "Status unavailable"
        }
    }
    private func refreshLoginStatus() { loginStatus = SMAppService.mainApp.status }
    private func setLaunchAtLogin(_ enabled: Bool) {
        guard !loginBusy else { return }
        loginBusy = true; loginError = nil
        Task {
            do {
                if enabled { try SMAppService.mainApp.register() }
                else { try await SMAppService.mainApp.unregister() }
            } catch { loginError = error.localizedDescription }
            refreshLoginStatus(); loginBusy = false
        }
    }
    private func duration(_ seconds: Int) -> String {
        if seconds == 0 { return "Never" }
        if seconds < 60 { return "\(seconds) seconds" }
        return seconds == 60 ? "1 minute" : "\(seconds / 60) minutes"
    }
    private func section<Content: View>(_ title: String, @ViewBuilder content: () -> Content) -> some View {
        VStack(alignment: .leading, spacing: 9) {
            Text(title).font(.ui(12, .semibold)).foregroundStyle(.secondary)
            VStack(spacing: 0) { content() }
                .background(Color(nsColor: .windowBackgroundColor), in: RoundedRectangle(cornerRadius: 13))
                .overlay(RoundedRectangle(cornerRadius: 13).strokeBorder(Color.primary.opacity(0.06), lineWidth: 1))
        }
    }
    private func setting<Control: View>(_ title: String, detail: String? = nil, @ViewBuilder control: () -> Control) -> some View {
        HStack(spacing: 16) {
            VStack(alignment: .leading, spacing: 4) {
                Text(title).font(.ui(12, .medium)).fixedSize(horizontal: false, vertical: true)
                if let detail { Text(detail).font(.ui(10)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true) }
            }.frame(maxWidth: .infinity, alignment: .leading)
            control()
        }.padding(14)
    }
}
