import AppKit
import SwiftUI
import VaultCore

// MARK: - List column

/// The middle column while "Customer ledger" is picked in the sidebar.
struct CustomerList: View {
    @EnvironmentObject var model: VaultModel

    var body: some View {
        VStack(spacing: 0) {
            HStack(spacing: 4) {
                searchField
                Button { model.addCustomer() } label: {
                    Image(systemName: "plus").foregroundStyle(.secondary)
                }
                .buttonStyle(.borderless)
                .disabled(model.customerLedger == nil)
                .accessibilityLabel("New customer")
                .help("New customer")
            }
            .padding(.horizontal, 12).padding(.top, 10).padding(.bottom, 6)
            HStack(spacing: 7) {
                Image(systemName: "person.text.rectangle").font(.system(size: 11)).foregroundStyle(Color.teal)
                    .frame(width: 16, height: 16)
                Text("Customer ledger").font(.ui(13, .semibold)).lineLimit(1)
                Text("\(model.filteredCustomers.count)").font(.ui(12)).monospacedDigit().foregroundStyle(.tertiary)
                Spacer(minLength: 0)
            }
            .padding(.horizontal, 16)
            .frame(height: 22)
            .padding(.bottom, 4)
            .accessibilityElement(children: .combine)
            content
        }
    }

    @ViewBuilder private var content: some View {
        if let error = model.customerLedgerError {
            VStack(spacing: 8) {
                Image(systemName: "exclamationmark.triangle").font(.system(size: 22, weight: .light)).foregroundStyle(.orange)
                Text(error).font(.ui(12)).foregroundStyle(.secondary).multilineTextAlignment(.center)
            }
            .padding(20)
            .frame(maxWidth: .infinity, maxHeight: .infinity)
        } else if model.filteredCustomers.isEmpty {
            let none = model.customerCount == 0
            VStack(spacing: 10) {
                Image(systemName: none ? "person.crop.rectangle.stack" : "magnifyingglass")
                    .font(.system(size: 24, weight: .light)).foregroundStyle(.tertiary)
                Text(none ? "No customers yet" : "Nothing matches").font(.ui(13, .medium)).foregroundStyle(.secondary)
                if none { Button("New customer") { model.addCustomer() } }
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity)
        } else {
            ScrollView {
                LazyVStack(spacing: 0) {
                    ForEach(model.filteredCustomers) { CustomerRow(customer: $0) }
                }
                .padding(.vertical, 2)
            }
            .scrollIndicators(.never)
        }
    }

    private var searchField: some View {
        HStack(spacing: 5) {
            Image(systemName: "magnifyingglass").font(.system(size: 11, weight: .medium)).foregroundStyle(.tertiary)
            TextField("Name, any Steam ID, tags…", text: $model.customerSearchText)
                .textFieldStyle(.plain).font(.ui(12)).foregroundStyle(.primary)
            if !model.customerSearchText.isEmpty {
                Button { model.customerSearchText = "" } label: {
                    Image(systemName: "xmark.circle.fill").font(.system(size: 11))
                }
                .buttonStyle(.plain).foregroundStyle(.tertiary)
                .accessibilityLabel("Clear search")
            }
        }
        .padding(.horizontal, 8)
        .frame(height: 26)
        .background(RoundedRectangle(cornerRadius: 7, style: .continuous).fill(Palette.card))
        .padding(.trailing, 2)
    }
}

private struct CustomerRow: View {
    @EnvironmentObject var model: VaultModel
    let customer: Customer
    @State private var hovering = false

    var body: some View {
        let selected = model.selectedCustomerID == customer.id
        HStack(spacing: 10) {
            CustomerInitial(customer: customer, size: 28)
            VStack(alignment: .leading, spacing: 2) {
                Text(customer.displayName).font(.ui(13, .semibold)).lineLimit(1)
                    .foregroundStyle(customer.name.trimmingCharacters(in: .whitespaces).isEmpty ? Color.secondary : Color.primary)
                Text(subtitle).font(.ui(11)).foregroundStyle(.secondary).lineLimit(1)
            }
            Spacer(minLength: 4)
            if !customer.attachments.isEmpty {
                HStack(spacing: 3) {
                    Image(systemName: "photo")
                    Text("\(customer.attachments.count)").monospacedDigit()
                }
                .font(.ui(10.5)).foregroundStyle(.tertiary)
                .help("\(customer.attachments.count) screenshot\(customer.attachments.count == 1 ? "" : "s") or files")
            }
        }
        .padding(.horizontal, 8).padding(.vertical, 7)
        .background(RowHighlight(fill: selected ? Palette.selection : hovering ? Palette.hover : Color.clear))
        .padding(.horizontal, 6).padding(.vertical, 2)
        .contentShape(Rectangle())
        .onHover { hovering = $0 }
        .onTapGesture { model.selectedCustomerID = customer.id }
        .accessibilityElement(children: .combine)
        .accessibilityAddTraits(selected ? [.isButton, .isSelected] : .isButton)
    }

    private var subtitle: String {
        let tags = customer.tagList
        if !tags.isEmpty { return tags.joined(separator: " · ") }
        for value in [customer.discord, customer.steam] {
            let trimmed = value.trimmingCharacters(in: .whitespaces)
            if !trimmed.isEmpty { return trimmed }
        }
        return "No details yet"
    }
}

/// First letter of the name on a teal circle.
private struct CustomerInitial: View {
    let customer: Customer
    var size: CGFloat
    var body: some View {
        let letter = customer.name.trimmingCharacters(in: .whitespaces).first.map { String($0).uppercased() } ?? "?"
        Text(letter)
            .font(.system(size: size * 0.45, weight: .semibold, design: .rounded))
            .foregroundStyle(Color.teal)
            .frame(width: size, height: size)
            .background(Circle().fill(Color.teal.opacity(0.16)))
            .accessibilityHidden(true)
    }
}

// MARK: - Details column

struct CustomerDetailsPane: View {
    @EnvironmentObject var model: VaultModel

    var body: some View {
        if let customer = model.selectedCustomer {
            CustomerEditor(id: customer.id).id(customer.id)
        } else {
            VStack(spacing: 10) {
                Image(systemName: "person.text.rectangle").font(.system(size: 28, weight: .light)).foregroundStyle(.tertiary)
                Text(model.customerCount == 0 ? "Add your first customer with +" : "Pick a customer")
                    .font(.ui(13)).foregroundStyle(.secondary)
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity)
        }
    }
}

private struct CustomerEditor: View {
    @EnvironmentObject var model: VaultModel
    let id: UUID
    @FocusState private var nameFocused: Bool
    @FocusState private var focusedAlt: UUID?
    @State private var confirmDelete = false
    @State private var removingFile: Attachment?

    var body: some View {
        if let customer = model.customer(id) {
            ScrollView {
                VStack(alignment: .leading, spacing: 16) {
                    header(customer)
                    VStack(alignment: .leading, spacing: 6) {
                        sectionTitle("Details")
                        details(customer)
                        addDetailMenu
                    }
                    VStack(alignment: .leading, spacing: 6) {
                        sectionTitle("Alt accounts")
                        alts(customer)
                    }
                    VStack(alignment: .leading, spacing: 6) {
                        sectionTitle("Context")
                        notes(customer)
                    }
                    VStack(alignment: .leading, spacing: 6) {
                        sectionTitle("Screenshots and files")
                        attachments(customer)
                    }
                    Divider().padding(.top, 4)
                    Button(role: .destructive) { confirmDelete = true } label: {
                        Label("Delete customer", systemImage: "trash")
                    }
                    .buttonStyle(.plain).foregroundStyle(.red).font(.ui(12))
                }
                .padding(20)
                .frame(maxWidth: .infinity, alignment: .leading)
            }
            .background(PasteAttachmentCatcher { model.pasteCustomerFiles(from: $0, to: id) })
            .onAppear { if customer.name.isEmpty { nameFocused = true } }
            .confirmationDialog("Delete \(customer.displayName)?", isPresented: $confirmDelete) {
                Button("Delete customer", role: .destructive) { model.deleteCustomer(id) }
                Button("Cancel", role: .cancel) {}
            } message: {
                Text("Their details, context and \(customer.attachments.count) screenshot\(customer.attachments.count == 1 ? "" : "s") or files are removed for good.")
            }
            .confirmationDialog("Remove \(removingFile?.label.isEmpty == false ? removingFile!.label : removingFile?.filename ?? "this file")?",
                                isPresented: Binding(get: { removingFile != nil }, set: { if !$0 { removingFile = nil } })) {
                Button("Remove", role: .destructive) {
                    if let file = removingFile { model.removeCustomerFile(file, from: id) }
                    removingFile = nil
                }
                Button("Cancel", role: .cancel) { removingFile = nil }
            } message: {
                Text("The file is deleted for good. Use Save… first to keep a copy.")
            }
        }
    }

    // MARK: Sections

    private func header(_ customer: Customer) -> some View {
        HStack(spacing: 12) {
            CustomerInitial(customer: customer, size: 40)
            VStack(alignment: .leading, spacing: 3) {
                TextField("Customer name", text: model.customerBinding(id, \.name, default: ""))
                    .textFieldStyle(.plain).font(.ui(19, .semibold))
                    .focused($nameFocused)
                Text("Added \(customer.createdAt.formatted(date: .abbreviated, time: .omitted)) · edited \(customer.updatedAt.formatted(.relative(presentation: .named)))")
                    .font(.ui(11)).foregroundStyle(.tertiary)
            }
        }
    }

    private func details(_ customer: Customer) -> some View {
        VStack(spacing: 0) {
            LedgerRow(label: "Steam") {
                TextField("SteamID, STEAM_0:… or profile link", text: model.customerBinding(id, \.steam, default: ""))
                    .textFieldStyle(.plain).font(mono)
                if let url = customer.steamProfileURL {
                    textButton("Open") { NSWorkspace.shared.open(url) }
                }
                if !customer.steam.isEmpty { textButton("Copy") { model.copyText(customer.steam) } }
            }
            steamFormats(customer.steam)
            LedgerHairline()
            LedgerRow(label: "Discord") {
                TextField("Username", text: model.customerBinding(id, \.discord, default: ""))
                    .textFieldStyle(.plain).font(.ui(13))
                if !customer.discord.isEmpty { textButton("Copy") { model.copyText(customer.discord) } }
            }
            LedgerHairline()
            LedgerRow(label: "Tags") {
                TextField("vip, repeat buyer, scammer…", text: model.customerBinding(id, \.tags, default: ""))
                    .textFieldStyle(.plain).font(.ui(13))
            }
            ForEach(customer.fields) { field in
                LedgerHairline()
                LedgerRow(label: field.label) {
                    TextField("", text: fieldBinding(field.id)).textFieldStyle(.plain).font(.ui(13))
                    if !field.value.isEmpty { textButton("Copy") { model.copyText(field.value) } }
                    Button { model.editCustomer(id) { $0.fields.removeAll { $0.id == field.id } } } label: {
                        Image(systemName: "minus.circle").font(.system(size: 12))
                    }
                    .buttonStyle(.plain).foregroundStyle(.tertiary)
                    .help("Remove \(field.label)")
                }
            }
        }
        .background(card)
    }

    /// The typed Steam ID in its other forms, each copied with a click. Also shows the ID was understood.
    @ViewBuilder private func steamFormats(_ typed: String) -> some View {
        if let id64 = SteamIdentity.id64(in: typed, bareAccountNumber: true), let formats = SteamIdentity.formats(id64) {
            let shown = [String(id64), formats.steam2, formats.steam3]
                .filter { $0.caseInsensitiveCompare(typed.trimmingCharacters(in: .whitespacesAndNewlines)) != .orderedSame }
            HStack(spacing: 10) {
                ForEach(shown, id: \.self) { text in
                    Button(text) { model.copyText(text) }
                        .buttonStyle(.plain).font(.custom("Menlo", size: 11)).foregroundStyle(.secondary)
                        .help("Copy \(text)")
                }
                Spacer(minLength: 0)
            }
            .lineLimit(1)
            .padding(.leading, 12 + 104 + 10).padding(.trailing, 12)
            .padding(.top, -4).padding(.bottom, 8)
        }
    }

    private func alts(_ customer: Customer) -> some View {
        let linked = model.linkedCustomers(of: id)
        let linkable = model.linkableCustomers(for: id)
        return VStack(alignment: .leading, spacing: 8) {
            if !customer.alts.isEmpty {
                VStack(spacing: 0) {
                    ForEach(Array(customer.alts.enumerated()), id: \.element.id) { index, alt in
                        if index > 0 { LedgerHairline() }
                        altRow(alt)
                    }
                }
                .background(card)
            }
            if !linked.isEmpty {
                VStack(alignment: .leading, spacing: 4) {
                    Text("Also in your ledger as").font(.ui(11.5)).foregroundStyle(.secondary)
                    ForEach(linked) { other in
                        Button { model.openCustomer(other.id) } label: {
                            HStack(spacing: 7) {
                                CustomerInitial(customer: other, size: 20)
                                Text(other.displayName).font(.ui(12.5, .medium)).lineLimit(1)
                                Image(systemName: "chevron.right").font(.system(size: 9, weight: .semibold)).foregroundStyle(.tertiary)
                            }
                            .padding(.horizontal, 8).padding(.vertical, 4)
                            .background(RoundedRectangle(cornerRadius: 7).fill(Color.teal.opacity(0.10)))
                            .contentShape(Rectangle())
                        }
                        .buttonStyle(.plain)
                        .help("Open \(other.displayName): you saved a Steam account they share")
                    }
                }
            }
            HStack(spacing: 14) {
                Button {
                    let new = model.addCustomerAlt(to: id)
                    DispatchQueue.main.async { focusedAlt = new }
                } label: { Label("Add alt", systemImage: "plus") }
                    .buttonStyle(.plain).foregroundStyle(Color.accentColor).font(.ui(12))
                if !linkable.isEmpty {
                    Menu {
                        ForEach(linkable) { other in
                            Button(other.displayName) { model.linkCustomer(other.id, to: id) }
                        }
                    } label: {
                        Label("Link a customer", systemImage: "link")
                    }
                    .menuStyle(.borderlessButton)
                    .menuIndicator(.hidden)
                    .fixedSize()
                    .font(.ui(12))
                    .foregroundStyle(Color.accentColor)
                    .help("Add another customer's Steam account as this one's alt")
                }
                Spacer(minLength: 0)
            }
            .padding(.top, 2)
        }
    }

    private func altRow(_ alt: AltAccount) -> some View {
        HStack(spacing: 10) {
            TextField("Alt", text: altBinding(alt.id, \.note))
                .textFieldStyle(.plain).font(.ui(12)).foregroundStyle(.secondary)
                .frame(width: 104, alignment: .leading)
            TextField("SteamID or profile link", text: altBinding(alt.id, \.steam))
                .textFieldStyle(.plain).font(mono)
                .focused($focusedAlt, equals: alt.id)
            if let url = SteamIdentity.profileURL(alt.steam) {
                textButton("Open") { NSWorkspace.shared.open(url) }
            }
            if !alt.steam.isEmpty { textButton("Copy") { model.copyText(alt.steam) } }
            Button { model.removeCustomerAlt(alt.id, from: id) } label: {
                Image(systemName: "minus.circle").font(.system(size: 12))
            }
            .buttonStyle(.plain).foregroundStyle(.tertiary)
            .help("Remove this alt")
        }
        .frame(minHeight: 18)
        .padding(.horizontal, 12).padding(.vertical, 8)
        .frame(maxWidth: .infinity, alignment: .leading)
    }

    private var addDetailMenu: some View {
        Menu {
            ForEach(Customer.detailPresets, id: \.self) { label in
                Button(label) { model.editCustomer(id) { $0.fields.append(Field(label: label, value: "")) } }
            }
        } label: {
            Label("Add detail", systemImage: "plus")
        }
        .menuStyle(.borderlessButton)
        .menuIndicator(.hidden)
        .fixedSize()
        .font(.ui(12))
        .foregroundStyle(Color.accentColor)
        .padding(.top, 2)
    }

    private func notes(_ customer: Customer) -> some View {
        ZStack(alignment: .topLeading) {
            TextEditor(text: model.customerBinding(id, \.notes, default: ""))
                .font(.ui(13))
                .scrollContentBackground(.hidden)
            if customer.notes.isEmpty {
                Text("What happened, what they asked for, how they pay, anything worth remembering")
                    .font(.ui(13)).foregroundStyle(.tertiary)
                    .padding(.leading, 5)
                    .allowsHitTesting(false)
            }
        }
        .frame(minHeight: 120)
        .padding(8)
        .background(card)
    }

    private func attachments(_ customer: Customer) -> some View {
        VStack(alignment: .leading, spacing: 6) {
            ForEach(customer.attachments) { attachment in
                VStack(alignment: .leading, spacing: 8) {
                    HStack(spacing: 8) {
                        Image(systemName: Self.isImage(attachment.filename) ? "photo" : "doc")
                            .font(.system(size: 13)).foregroundStyle(.secondary).frame(width: 18)
                        VStack(alignment: .leading, spacing: 1) {
                            TextField("Caption", text: captionBinding(attachment)).textFieldStyle(.plain).font(.ui(12.5, .medium))
                            HStack(spacing: 6) {
                                Text(attachment.addedAt.formatted(date: .abbreviated, time: .shortened))
                                Text(ByteCountFormatter.string(fromByteCount: Int64(attachment.byteCount), countStyle: .file))
                                    .foregroundStyle(.tertiary)
                            }
                            .font(.ui(10.5)).foregroundStyle(.secondary).lineLimit(1)
                        }
                        textButton("Save…") { model.saveCustomerFileAs(attachment) }
                        Button { removingFile = attachment } label: {
                            Image(systemName: "minus.circle").font(.system(size: 12))
                        }
                        .buttonStyle(.plain).foregroundStyle(.tertiary)
                        .help("Remove \(attachment.filename)")
                    }
                    if Self.isImage(attachment.filename) {
                        CustomerImagePreview(attachment: attachment)
                    }
                }
                .padding(.horizontal, 12).padding(.vertical, 8)
                .background(RoundedRectangle(cornerRadius: 8).fill(Palette.card))
            }
            HStack(spacing: 8) {
                Button { model.addCustomerFiles(to: id) } label: { Label("Add file", systemImage: "paperclip") }
                    .buttonStyle(.plain).foregroundStyle(Color.accentColor).font(.ui(12))
                Text("or paste a screenshot with ⌘V").font(.ui(11)).foregroundStyle(.tertiary)
                Spacer(minLength: 0)
            }
            .padding(.top, 2)
        }
    }

    // MARK: Bindings

    private func fieldBinding(_ fieldID: UUID) -> Binding<String> {
        Binding(get: { model.customer(id)?.fields.first { $0.id == fieldID }?.value ?? "" },
                set: { value in
                    model.editCustomer(id) { c in
                        if let i = c.fields.firstIndex(where: { $0.id == fieldID }) { c.fields[i].value = value }
                    }
                })
    }

    private func altBinding(_ altID: UUID, _ path: WritableKeyPath<AltAccount, String>) -> Binding<String> {
        Binding(get: { model.customer(id)?.alts.first { $0.id == altID }?[keyPath: path] ?? "" },
                set: { value in
                    model.editCustomer(id) { c in
                        if let i = c.alts.firstIndex(where: { $0.id == altID }) { c.alts[i][keyPath: path] = value }
                    }
                })
    }

    private func captionBinding(_ attachment: Attachment) -> Binding<String> {
        Binding(get: { model.customer(id)?.attachments.first { $0.id == attachment.id }?.label ?? "" },
                set: { value in
                    model.editCustomer(id) { c in
                        if let i = c.attachments.firstIndex(where: { $0.id == attachment.id }) { c.attachments[i].label = value }
                    }
                })
    }

    // MARK: Helpers

    static func isImage(_ name: String) -> Bool {
        ["png", "jpg", "jpeg", "gif", "heic", "webp", "tiff", "bmp"].contains((name as NSString).pathExtension.lowercased())
    }

    private var mono: Font { .custom("Menlo", size: 12.5) }
    private var card: some View { RoundedRectangle(cornerRadius: 10).fill(Palette.card) }
    private func sectionTitle(_ title: String) -> some View {
        Text(title).font(.ui(12, .medium)).foregroundStyle(.secondary)
    }
    private func textButton(_ title: String, action: @escaping () -> Void) -> some View {
        Button(title, action: action).buttonStyle(.plain).font(.ui(11.5, .medium)).foregroundStyle(Color.accentColor)
    }
}

/// Decrypts and decodes one screenshot once, not on every keystroke in the editor.
/// Click it to see it full size.
private struct CustomerImagePreview: View {
    @EnvironmentObject var model: VaultModel
    let attachment: Attachment
    @State private var image: NSImage?
    @State private var enlarged = false

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            if let image {
                Image(nsImage: image).resizable().scaledToFit()
                    .frame(maxHeight: 180)
                    .clipShape(RoundedRectangle(cornerRadius: 6))
                    .onTapGesture { enlarged = true }
                    .help("Click to see full size")
                    .sheet(isPresented: $enlarged) { EnlargedScreenshot(image: image, title: attachment.label) }
            } else {
                Color.clear.frame(height: 1)
            }
        }
        .task(id: attachment.id) {
            image = model.customerFileData(attachment).flatMap { NSImage(data: $0) }
        }
    }
}

private struct EnlargedScreenshot: View {
    let image: NSImage
    let title: String
    @Environment(\.dismiss) private var dismiss

    var body: some View {
        VStack(spacing: 10) {
            HStack {
                Text(title).font(.ui(13, .semibold)).lineLimit(1)
                Spacer()
                Button("Done") { dismiss() }.keyboardShortcut(.defaultAction)
            }
            Image(nsImage: image).resizable().scaledToFit()
                .frame(maxWidth: min(max(image.size.width, 320), 1100), maxHeight: min(max(image.size.height, 200), 760))
        }
        .padding(16)
    }
}

/// One compact row of a details card: grey label left, value and actions on the same line.
private struct LedgerRow<Content: View>: View {
    let label: String
    @ViewBuilder var content: () -> Content
    var body: some View {
        HStack(spacing: 10) {
            Text(label).font(.ui(12)).foregroundStyle(.secondary).lineLimit(1).truncationMode(.tail)
                .frame(width: 104, alignment: .leading)
            content()
        }
        .frame(minHeight: 18)
        .padding(.horizontal, 12).padding(.vertical, 8)
        .frame(maxWidth: .infinity, alignment: .leading)
    }
}

private struct LedgerHairline: View {
    var body: some View { Rectangle().fill(Palette.hairline).frame(height: 1) }
}
