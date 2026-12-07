import SwiftUI
import VaultCore

// MARK: - Details pane (editable)

struct DetailsPane: View {
    @EnvironmentObject var model: VaultModel
    var body: some View {
        if !model.unlocked {
            placeholder("Unlock to see details")
        } else if let entry = model.selectedDeletedEntry {
            DeletedAccountDetails(entry: entry)
        } else if let account = model.selected {
            if account.archived { ArchivedAccountDetails(account: account) } else { AccountDetailsView(account: account) }
        } else {
            placeholder("Select an account")
        }
    }
    private func placeholder(_ text: String) -> some View {
        Text(text).foregroundStyle(.secondary).frame(maxWidth: .infinity, maxHeight: .infinity)
    }
}

/// Archived accounts are out of use: no codes, sign-in or tools, only Restore or Delete.
struct ArchivedAccountDetails: View {
    @EnvironmentObject var model: VaultModel
    let account: Account
    @State private var confirmDelete = false
    @State private var authenticating = false

    var body: some View {
        VStack(spacing: 0) {
            DetailsHeader(account: account, groupID: nil, showsToolbar: false) {
                Text(account.displayName)
            }
            ScrollView {
                VStack(alignment: .leading, spacing: 18) {
                    VStack(alignment: .leading, spacing: 0) {
                        DetailRow(label: "Login") {
                            Text(account.login.isEmpty ? "—" : account.login).font(.ui(13)).textSelection(.enabled)
                        }
                        Hairline()
                        DetailRow(label: "Saved") {
                            Text("\(account.fields.count) detail\(account.fields.count == 1 ? "" : "s") · \(account.attachments.count) attachment\(account.attachments.count == 1 ? "" : "s") · \(account.hasGuard ? "Steam Guard saved" : "No Steam Guard")")
                                .font(.ui(13))
                        }
                    }
                    .background(RoundedRectangle(cornerRadius: 10).fill(Palette.card))
                    Text("Archived accounts are read-only. Restore to use codes, sign-in and tools again.")
                        .font(.ui(11)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
                    HStack(spacing: 12) {
                        Button("Restore") { model.setArchived(account.id, false) }
                            .buttonStyle(QuietButtonStyle(prominent: true))
                        Button("Delete…", role: .destructive) {
                            authenticating = true
                            Task {
                                if await model.authorize(.delete(account.id)) { confirmDelete = true }
                                authenticating = false
                            }
                        }
                        .buttonStyle(.plain).font(.ui(12)).foregroundStyle(.red)
                        if authenticating { ProgressView().controlSize(.mini) }
                    }
                    .disabled(authenticating || !model.unlocked)
                }
                .padding(.horizontal, 20).padding(.top, 12).padding(.bottom, 20)
                .frame(maxWidth: .infinity, alignment: .leading)
            }
        }
        .confirmationDialog("Delete \(account.displayName)?", isPresented: $confirmDelete) {
            Button("Delete", role: .destructive) { model.delete(account) }
            Button("Cancel", role: .cancel) { model.cancelAuthorization(.delete(account.id)) }
        } message: { Text("The account moves to Deleted and can be restored any time.") }
        .onChange(of: model.unlocked) { _, unlocked in if !unlocked { confirmDelete = false } }
    }
}

struct AccountEditor: View {
    @EnvironmentObject var model: VaultModel
    @State var account: Account
    /// The details tab bar, drawn under this editor's header so the order matches the other tabs.
    var tabs: AnyView = AnyView(EmptyView())
    @State private var showPassword = false
    @State private var showRevocation = false
    @State private var revealedFields: Set<UUID> = []
    @State private var confirmDelete = false

    var body: some View {
        VStack(spacing: 0) {
            // Same header as the other tabs, but the name is edited here so this editor stays the only writer.
            DetailsHeader(account: account, groupID: $account.groupID) {
                TextField("Name", text: $account.displayName).textFieldStyle(.plain)
            }
            tabs
            ScrollView {
                VStack(alignment: .leading, spacing: 18) {
                    CargoAccountStatus(service: model.cargo, account: account)
                    if account.hasGuard {
                        guardSection
                    } else {
                        VStack(alignment: .leading, spacing: 10) {
                            Text("No Steam Guard on this account.").font(.ui(12)).foregroundStyle(.secondary)
                            if account.steamRegistration?.pending != true {
                                SteamGuardSetupButton(account: account).buttonStyle(.borderedProminent)
                                Text("Uses your saved login and password. You can also import an existing maFile.")
                                    .font(.ui(11)).foregroundStyle(.secondary)
                            }
                        }.padding(14).frame(maxWidth: .infinity, alignment: .leading).background(card)
                    }

                    SteamRegistrationCard(accountID: account.id)

                    VStack(alignment: .leading, spacing: 8) {
                        sectionTitle("Account information")
                        informationCard
                        Menu {
                            ForEach(Field.presetLabels, id: \.self) { label in
                                Button(label) { account.fields.append(Field(label: label, value: "", kind: Field.presetKind(for: label))) }
                            }
                        } label: { Label("Add detail", systemImage: "plus").font(.ui(12)) }
                        .menuStyle(.borderlessButton).menuIndicator(.hidden).fixedSize()
                        .foregroundStyle(Color.accentColor)
                    }

                    VStack(alignment: .leading, spacing: 8) {
                        sectionTitle("Notes")
                        TextEditor(text: $account.notes)
                            .font(.ui(13)).scrollContentBackground(.hidden)
                            .frame(minHeight: 70).padding(8).background(card)
                    }

                    VStack(alignment: .leading, spacing: 8) {
                        sectionTitle("Attachments")
                        attachmentsList
                    }

                    VStack(alignment: .leading, spacing: 6) {
                        HStack(spacing: 16) {
                            Button("Archive") { model.setArchived(account.id, true) }
                                .buttonStyle(.plain).foregroundStyle(.secondary)
                                .help("Out of use or banned. Archived accounts are read-only until restored.")
                            Button("Delete account…", role: .destructive) {
                                Task { if await model.authorize(.delete(account.id)) { confirmDelete = true } }
                            }
                            .buttonStyle(.plain).foregroundStyle(.red)
                            Spacer()
                        }
                        .font(.ui(12))
                        let edited = (model.accounts.first { $0.id == account.id } ?? account).updatedAt
                        Text("Last edited \(edited.formatted(.relative(presentation: .named)))")
                            .font(.ui(10)).foregroundStyle(.tertiary)
                        if let p = model.keyProtection {
                            Text(p == .userPresence ? "Key guarded by Touch ID in the Keychain" : "Key stored in the login keychain, Touch ID gate in app")
                                .font(.ui(10)).foregroundStyle(.tertiary)
                        }
                    }
                    .padding(.top, 4)
                }
                .padding(.horizontal, 20).padding(.top, 14).padding(.bottom, 20)
                .frame(maxWidth: .infinity, alignment: .leading)
            }
        }
        // A text view drops pasted images, so ⌘V with an image or file on the
        // clipboard attaches it to this account wherever focus is.
        .background(PasteAttachmentCatcher { pasteboard in
            guard model.pasteAttachments(from: pasteboard, to: account) else { return false }
            if let fresh = model.accounts.first(where: { $0.id == account.id }) { account.attachments = fresh.attachments }
            return true
        })
        .onChange(of: account) { _, new in
            guard model.loginConflict(new.login, excluding: new.id) == nil else { return }
            model.update(new)
        }
        .onChange(of: model.accountsChangedTick) { _, _ in
            if let fresh = model.selected, fresh.id == account.id { account = fresh }
        }
        .confirmationDialog("Delete \(account.displayName)?", isPresented: $confirmDelete) {
            Button("Delete", role: .destructive) { model.delete(account) }
            Button("Cancel", role: .cancel) { model.cancelAuthorization(.delete(account.id)) }
        } message: { Text("The account moves to Deleted and can be restored any time.") }
        .onChange(of: model.unlocked) { _, unlocked in if !unlocked { confirmDelete = false } }
    }

    // MARK: Steam Guard

    @ViewBuilder private var guardSection: some View {
        VStack(alignment: .leading, spacing: 10) {
            if let start = model.tradeHoldStarts[account.id] {
                TradeHoldBadge(clock: model.guardClock, start: start, detailed: true)
            }
            // The whole code card copies on click, same as the Copy code button.
            CalmGuardPanel(clock: model.guardClock, account: account, copied: model.copiedID == account.id)
                .padding(.horizontal, 14).padding(.vertical, 12)
                .background(card)
                .contentShape(RoundedRectangle(cornerRadius: 10))
                .onTapGesture { model.copy(account) }
                .help("Click to copy the code")
            HStack(spacing: 8) {
                Button { model.copy(account) } label: {
                    Label(model.copiedID == account.id ? "Copied" : "Copy code",
                          systemImage: model.copiedID == account.id ? "checkmark" : "doc.on.doc")
                }
                .buttonStyle(QuietButtonStyle(prominent: true))
                if model.selected?.webSession == nil {
                    Button { model.signIn(account) } label: {
                        HStack(spacing: 6) {
                            if model.signingIn.contains(account.id) { ProgressView().controlSize(.mini) }
                            Text(model.signingIn.contains(account.id) ? "Signing in…" : "Sign in to Steam")
                        }
                    }
                    .buttonStyle(QuietButtonStyle())
                    .disabled(model.signingIn.contains(account.id) || account.password.isEmpty)
                }
                Spacer(minLength: 0)
            }
            if let session = model.selected?.webSession {
                HStack(spacing: 6) {
                    Image(systemName: "checkmark.circle.fill").foregroundStyle(.green).font(.system(size: 10))
                    Text("Signed in to Steam" + (session.refreshTokenExpiry.map { " · valid until \($0.formatted(date: .abbreviated, time: .omitted))" } ?? ""))
                        .foregroundStyle(.secondary)
                    Spacer()
                    Button("Sign out") { model.signOut(account) }.buttonStyle(.plain).foregroundStyle(Color.accentColor)
                }
                .font(.ui(11))
            } else if let err = model.confirmationErrors[account.id] {
                Text(err).font(.ui(11)).foregroundStyle(.red).fixedSize(horizontal: false, vertical: true)
            } else if account.password.isEmpty {
                Text("Add the password below to enable one-click Steam sign-in for confirmations.")
                    .font(.ui(11)).foregroundStyle(.secondary)
            }
        }
    }

    // MARK: Account information

    private var informationCard: some View {
        VStack(alignment: .leading, spacing: 0) {
            DetailRow(label: "Login") {
                TextField("", text: $account.login).textFieldStyle(.plain).font(.ui(13))
            }
            if let conflict = model.loginConflict(account.login, excluding: account.id) {
                Text("Login already belongs to \(conflict.displayName). Changes are not saved until the login is unique.")
                    .font(.ui(11)).foregroundStyle(.red).fixedSize(horizontal: false, vertical: true)
                    .padding(.horizontal, 12).padding(.bottom, 8)
            }
            Hairline()
            DetailRow(label: "Password") {
                if showPassword || account.password.isEmpty { TextField("", text: $account.password).textFieldStyle(.plain).font(mono) }
                else { Text("••••••••").font(mono).frame(maxWidth: .infinity, alignment: .leading) }
                if !account.password.isEmpty {
                    textButton(showPassword ? "Hide" : "Show") { showPassword.toggle() }
                }
                textButton("Copy") { model.copyText(account.password) }.disabled(account.password.isEmpty)
            }
            Hairline()
            DetailRow(label: "SteamID64") {
                TextField("", text: Binding($account.steamID, replacingNilWith: "")).textFieldStyle(.plain).font(mono)
            }
            if let r = account.guardSecrets?.revocationCode, !r.isEmpty {
                Hairline()
                DetailRow(label: "Revocation code") {
                    Text(showRevocation ? r : "•••••••").font(mono).textSelection(.enabled)
                        .frame(maxWidth: .infinity, alignment: .leading)
                    textButton(showRevocation ? "Hide" : "Show") { showRevocation.toggle() }
                    textButton("Copy") { model.copyText(r) }
                }
            }
            ForEach($account.fields) { $field in
                Hairline()
                DetailRow(label: field.label) {
                    let hidden = field.kind == .secret && !field.value.isEmpty && !revealedFields.contains(field.id)
                    if hidden { Text("••••••••").font(mono).frame(maxWidth: .infinity, alignment: .leading) }
                    else { TextField("", text: $field.value).textFieldStyle(.plain).font(field.kind == .secret ? mono : .ui(13)) }
                    if field.kind == .secret && !field.value.isEmpty {
                        textButton(hidden ? "Show" : "Hide") {
                            if hidden { revealedFields.insert(field.id) } else { revealedFields.remove(field.id) }
                        }
                    }
                    textButton("Copy") { model.copyText(field.value) }
                    Button { account.fields.removeAll { $0.id == field.id } } label: {
                        Image(systemName: "minus.circle").font(.system(size: 12))
                    }
                    .buttonStyle(.plain).foregroundStyle(.tertiary)
                    .help("Remove \(field.label)")
                }
            }
        }
        .background(card)
    }

    // MARK: Attachments

    private var attachmentsList: some View {
        VStack(alignment: .leading, spacing: 6) {
            ForEach($account.attachments) { $att in
                VStack(alignment: .leading, spacing: 8) {
                    HStack(spacing: 8) {
                        Image(systemName: iconName(att.filename)).font(.system(size: 13)).foregroundStyle(.secondary).frame(width: 18)
                        VStack(alignment: .leading, spacing: 1) {
                            TextField("Label", text: $att.label).textFieldStyle(.plain).font(.ui(12.5, .medium))
                            HStack(spacing: 6) {
                                Text(att.filename).lineLimit(1).truncationMode(.middle)
                                Text(ByteCountFormatter.string(fromByteCount: Int64(att.byteCount), countStyle: .file))
                                    .foregroundStyle(.tertiary).fixedSize()
                            }
                            .font(.ui(10.5)).foregroundStyle(.secondary)
                        }
                        textButton("Save…") { model.saveAttachmentAs(att) }
                        Button { model.removeAttachment(att, from: account); account.attachments.removeAll { $0.id == att.id } } label: {
                            Image(systemName: "minus.circle").font(.system(size: 12))
                        }
                        .buttonStyle(.plain).foregroundStyle(.tertiary)
                        .help("Remove attachment")
                    }
                    if isImage(att.filename), let data = model.attachmentData(att), let img = NSImage(data: data) {
                        Image(nsImage: img).resizable().scaledToFit().frame(maxHeight: 140)
                            .clipShape(RoundedRectangle(cornerRadius: 6))
                    }
                }
                .padding(.horizontal, 12).padding(.vertical, 8)
                .background(RoundedRectangle(cornerRadius: 8).fill(Palette.card))
            }
            HStack(spacing: 8) {
                Button { model.addAttachments(to: account); if let fresh = model.selected { account.attachments = fresh.attachments } } label: {
                    Label("Add file", systemImage: "paperclip")
                }
                .buttonStyle(.plain).foregroundStyle(Color.accentColor).font(.ui(12))
                Text("or paste a screenshot or file with ⌘V").font(.ui(11)).foregroundStyle(.tertiary)
                Spacer(minLength: 0)
            }
            .padding(.top, 2)
        }
    }

    // MARK: Helpers

    private var mono: Font { .custom("Menlo", size: 12.5) }
    private func isImage(_ name: String) -> Bool { ["png", "jpg", "jpeg", "gif", "heic", "webp"].contains(name.split(separator: ".").last?.lowercased() ?? "") }
    private func iconName(_ name: String) -> String { isImage(name) ? "photo" : (name.lowercased().hasSuffix(".pdf") ? "doc.richtext" : "doc") }
    private var card: some View { RoundedRectangle(cornerRadius: 10).fill(Palette.card) }
    private func sectionTitle(_ t: String) -> some View { Text(t).font(.ui(12, .medium)).foregroundStyle(.secondary) }
    private func textButton(_ title: String, action: @escaping () -> Void) -> some View {
        Button(title, action: action).buttonStyle(.plain).font(.ui(11.5, .medium)).foregroundStyle(Color.accentColor)
    }
}

/// One compact row of a details card: grey label on the left, value and actions on the same line.
private struct DetailRow<Content: View>: View {
    let label: String
    @ViewBuilder var content: () -> Content
    var body: some View {
        HStack(spacing: 10) {
            Text(label).font(.ui(12)).foregroundStyle(.secondary).lineLimit(1)
                .truncationMode(.tail)
                .frame(width: 104, alignment: .leading)
            content()
        }
        .frame(minHeight: 18)
        .padding(.horizontal, 12).padding(.vertical, 8)
        .frame(maxWidth: .infinity, alignment: .leading)
    }
}

/// Faint full-width divider between card rows.
private struct Hairline: View {
    var body: some View { Rectangle().fill(Palette.hairline).frame(height: 1) }
}

/// Calm Steam Guard code: normal-size code with a small ring. Observes only the clock,
/// so the second hand never re-renders the whole editor (see SteamGuardClock).
private struct CalmGuardPanel: View {
    @ObservedObject var clock: SteamGuardClock
    let account: Account
    var copied = false
    var body: some View {
        HStack(spacing: 12) {
            VStack(alignment: .leading, spacing: 3) {
                Text(copied ? "Copied" : "Steam Guard code").font(.ui(11))
                    .foregroundStyle(copied ? Color.green : Color.secondary)
                Text(clock.code(for: account) ?? "—")
                    .font(.custom("Menlo", size: 22).weight(.semibold)).tracking(2)
            }
            Spacer()
            ZStack {
                CountdownRing(seconds: clock.secondsRemaining, size: 30)
                Text("\(clock.secondsRemaining)").font(.ui(10.5, .medium)).foregroundStyle(.secondary).monospacedDigit()
            }
            .accessibilityLabel("\(clock.secondsRemaining) seconds left")
        }
    }
}

extension Binding where Value == String {
    init(_ source: Binding<String?>, replacingNilWith fallback: String) {
        self.init(get: { source.wrappedValue ?? fallback },
                  set: { source.wrappedValue = $0.isEmpty ? nil : $0 })
    }
}
