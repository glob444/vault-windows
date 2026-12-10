import AppKit
import SwiftUI
import VaultCore

/// The customer ledger: people you deal with, what you know about them, and screenshots.
/// Stored in customers.bin and customer-files/, sealed with the vault key, apart from accounts.
extension VaultModel {
    // MARK: Load and save

    /// Called at unlock. A missing file is an empty ledger; a file that does not open
    /// leaves the ledger nil, so no edit can save over it.
    func loadCustomerLedger() {
        guard let key else { customerLedger = nil; return }
        do {
            customerLedger = try store.loadCustomers(key: key)
            customerLedgerError = nil
        } catch {
            customerLedger = nil
            customerLedgerError = "Could not open the customer ledger (\(error.localizedDescription)). Nothing will be saved over it."
        }
        if let id = selectedCustomerID, customerLedger?.customers.contains(where: { $0.id == id }) != true {
            selectedCustomerID = nil
        }
        if customersFilter, selectedCustomerID == nil { selectedCustomerID = filteredCustomers.first?.id }
    }

    /// Called at lock: nothing about customers stays in memory.
    func clearCustomerLedger() {
        customerLedger = nil
        customerLedgerError = nil
        selectedCustomerID = nil
        customerSearchText = ""
    }

    /// `removal` takes a backup first, whatever the time since the last one.
    @discardableResult
    func persistCustomers(_ proposed: CustomerLedger, removal: Bool = false) -> Bool {
        guard let key, let current = customerLedger else { return false }
        guard proposed != current else { return true }
        do {
            try store.saveCustomers(proposed, key: key, forceBackup: removal)
            customerLedger = proposed
            return true
        } catch {
            errorMessage = "Could not save the customer ledger: \(error.localizedDescription)"
            return false
        }
    }

    // MARK: Lists

    /// Sorted by name, like a contact list.
    var customers: [Customer] {
        (customerLedger?.customers ?? []).sorted {
            $0.displayName.localizedStandardCompare($1.displayName) == .orderedAscending
        }
    }

    var filteredCustomers: [Customer] { customers.filter { $0.matches(customerSearchText) } }
    var customerCount: Int { customerLedger?.customers.count ?? 0 }
    var selectedCustomer: Customer? { customer(selectedCustomerID) }

    func customer(_ id: UUID?) -> Customer? {
        guard let id else { return nil }
        return customerLedger?.customers.first { $0.id == id }
    }

    // MARK: Edits

    func addCustomer() {
        guard unlocked, var ledger = customerLedger else { return }
        let customer = Customer(name: "")
        ledger.customers.append(customer)
        guard persistCustomers(ledger) else { return }
        customerSearchText = ""
        selectedCustomerID = customer.id
    }

    /// Applies one change to a customer and saves it right away, like account edits.
    func editCustomer(_ id: UUID, _ change: (inout Customer) -> Void) {
        guard var ledger = customerLedger, let i = ledger.customers.firstIndex(where: { $0.id == id }) else { return }
        var customer = ledger.customers[i]
        change(&customer)
        guard customer != ledger.customers[i] else { return }
        let removesDetail = customer.fields.count < ledger.customers[i].fields.count
            || customer.alts.count < ledger.customers[i].alts.count
        customer.updatedAt = Date()
        ledger.customers[i] = customer
        persistCustomers(ledger, removal: removesDetail)
    }

    /// A two-way binding to one field of a stored customer, for the editor's text fields.
    func customerBinding<Value>(_ id: UUID, _ path: WritableKeyPath<Customer, Value>, default fallback: Value) -> Binding<Value> {
        Binding(get: { [weak self] in self?.customer(id)?[keyPath: path] ?? fallback },
                set: { [weak self] value in self?.editCustomer(id) { $0[keyPath: path] = value } })
    }

    // MARK: Alt accounts and links

    /// Adds an empty alt row and returns its id, so the editor can put the cursor in it.
    @discardableResult
    func addCustomerAlt(to id: UUID) -> UUID? {
        guard customer(id) != nil else { return nil }
        let alt = AltAccount()
        editCustomer(id) { $0.alts.append(alt) }
        return customer(id)?.alts.contains { $0.id == alt.id } == true ? alt.id : nil
    }

    func removeCustomerAlt(_ altID: UUID, from id: UUID) {
        editCustomer(id) { $0.alts.removeAll { $0.id == altID } }
    }

    /// Lists another customer's main Steam account as an alt of this one, named after them.
    /// The link then shows on both customers.
    func linkCustomer(_ otherID: UUID, to id: UUID) {
        guard otherID != id, let other = customer(otherID) else { return }
        let steam = other.steam.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !SteamIdentity.keys(in: steam, bareAccountNumber: true).isEmpty else { return }
        editCustomer(id) { $0.alts.append(AltAccount(note: other.displayName, steam: steam)) }
    }

    /// Customers sharing a Steam account with this one, by name.
    func linkedCustomers(of id: UUID) -> [Customer] {
        (customerLedger?.linkedCustomers(to: id) ?? []).sorted {
            $0.displayName.localizedStandardCompare($1.displayName) == .orderedAscending
        }
    }

    /// Customers that can still be linked: they have a Steam ID and are not linked yet.
    func linkableCustomers(for id: UUID) -> [Customer] {
        let linked = Set(linkedCustomers(of: id).map(\.id))
        return customers.filter {
            $0.id != id && !linked.contains($0.id)
                && !SteamIdentity.keys(in: $0.steam, bareAccountNumber: true).isEmpty
        }
    }

    /// Jumps to a linked customer. The search is cleared only if it hides them.
    func openCustomer(_ id: UUID) {
        guard customer(id) != nil else { return }
        if !filteredCustomers.contains(where: { $0.id == id }) { customerSearchText = "" }
        selectedCustomerID = id
    }

    /// Deletes the customer and their screenshots for good.
    func deleteCustomer(_ id: UUID) {
        guard var ledger = customerLedger, let i = ledger.customers.firstIndex(where: { $0.id == id }) else { return }
        let removed = ledger.customers.remove(at: i)
        guard persistCustomers(ledger, removal: true) else { return }
        for attachment in removed.attachments { try? store.deleteCustomerFile(id: attachment.id) }
        if selectedCustomerID == id { selectedCustomerID = filteredCustomers.first?.id }
        statusMessage = "Deleted \(removed.displayName)"
    }

    // MARK: Screenshots and files

    func addCustomerFiles(to id: UUID) {
        let panel = NSOpenPanel()
        panel.title = "Add screenshots or files"
        panel.canChooseFiles = true
        panel.canChooseDirectories = false
        panel.allowsMultipleSelection = true
        NSApp.activate(ignoringOtherApps: true)
        guard panel.runModal() == .OK else { return }
        let items = panel.urls.compactMap { url -> PastedAttachment? in
            do { return PastedAttachment(filename: url.lastPathComponent, data: try Data(contentsOf: url)) } catch {
                errorMessage = "Could not attach \(url.lastPathComponent): \(error.localizedDescription)"
                return nil
            }
        }
        attachCustomerFiles(items, to: id)
    }

    /// ⌘V on a customer: images and copied files become screenshots. Text is left to the focused field.
    @discardableResult
    func pasteCustomerFiles(from pasteboard: NSPasteboard = .general, to id: UUID) -> Bool {
        guard unlocked, customerLedger != nil else { return false }
        let items = PastedAttachment.read(from: pasteboard)
        guard !items.isEmpty else { return false }
        attachCustomerFiles(items, to: id)
        return true
    }

    /// Writes each file as its own sealed blob, then saves the ledger that names them.
    /// If the ledger save fails, the new blobs are removed again.
    @discardableResult
    func attachCustomerFiles(_ items: [PastedAttachment], to id: UUID) -> Int {
        guard let key, var ledger = customerLedger, let i = ledger.customers.firstIndex(where: { $0.id == id }) else { return 0 }
        var written: [Attachment] = []
        for item in items {
            let attachment = Attachment(filename: item.filename, label: (item.filename as NSString).deletingPathExtension,
                                        byteCount: item.data.count)
            do {
                try store.saveCustomerFile(item.data, id: attachment.id, key: key)
                written.append(attachment)
            } catch {
                errorMessage = "Could not attach \(item.filename): \(error.localizedDescription)"
            }
        }
        guard !written.isEmpty else { return 0 }
        ledger.customers[i].attachments += written
        ledger.customers[i].updatedAt = Date()
        guard persistCustomers(ledger) else {
            for attachment in written { try? store.deleteCustomerFile(id: attachment.id) }
            return 0
        }
        statusMessage = written.count == 1 ? "Attached \(written[0].filename)" : "Attached \(written.count) files"
        return written.count
    }

    func customerFileData(_ attachment: Attachment) -> Data? {
        guard let key else { return nil }
        return try? store.loadCustomerFile(id: attachment.id, key: key)
    }

    func saveCustomerFileAs(_ attachment: Attachment) {
        guard let data = customerFileData(attachment) else {
            errorMessage = "Could not read \(attachment.filename)"
            return
        }
        let panel = NSSavePanel()
        panel.nameFieldStringValue = attachment.filename
        NSApp.activate(ignoringOtherApps: true)
        guard panel.runModal() == .OK, let url = panel.url else { return }
        do { try data.write(to: url, options: [.atomic]) } catch { errorMessage = error.localizedDescription }
    }

    func removeCustomerFile(_ attachment: Attachment, from id: UUID) {
        guard var ledger = customerLedger, let i = ledger.customers.firstIndex(where: { $0.id == id }) else { return }
        ledger.customers[i].attachments.removeAll { $0.id == attachment.id }
        ledger.customers[i].updatedAt = Date()
        guard persistCustomers(ledger, removal: true) else { return }
        try? store.deleteCustomerFile(id: attachment.id)
    }
}
