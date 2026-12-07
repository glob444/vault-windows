import SwiftUI
import VaultCore

struct AccountHistoryView: View {
    @EnvironmentObject var model: VaultModel
    let account: Account

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 16) {
                Text("Restore an earlier version of \(account.displayName). Passwords and Steam Guard secrets stay hidden here.")
                    .font(.ui(12)).foregroundStyle(.secondary)
                let entries = model.history(for: account.id)
                if entries.isEmpty {
                    Text("No changes recorded yet.").font(.ui(13)).foregroundStyle(.secondary).padding(.vertical, 20)
                }
                LazyVStack(spacing: 12) {
                    ForEach(entries) { entry in
                        HStack(alignment: .top, spacing: 10) {
                            Image(systemName: entry.kind.historyIcon).foregroundStyle(.secondary).frame(width: 20)
                            VStack(alignment: .leading, spacing: 7) {
                                Text(entry.summary).font(.ui(12, .medium)).fixedSize(horizontal: false, vertical: true)
                                Text(entry.at.formatted(.relative(presentation: .named))).font(.ui(10)).foregroundStyle(.secondary)
                                    .help(entry.at.formatted(date: .complete, time: .standard))
                                if entry.before != nil {
                                    Button("Restore this version") { model.restoreVersion(entry: entry) }
                                        .buttonStyle(.link).font(.ui(11))
                                }
                            }
                            Spacer(minLength: 0)
                        }
                        .padding(12).frame(maxWidth: .infinity, alignment: .leading)
                        .background(Color(nsColor: .windowBackgroundColor), in: RoundedRectangle(cornerRadius: 10))
                    }
                }
            }.padding(20)
        }
        .onAppear { model.flushHistory(for: account.id) }
    }
}

struct DeletedAccountRow: View {
    @EnvironmentObject var model: VaultModel
    let entry: HistoryEntry

    var body: some View {
        if let account = entry.before {
            VStack(alignment: .leading, spacing: 7) {
                HStack(spacing: 10) {
                    Avatar(account: account, size: 30)
                    VStack(alignment: .leading, spacing: 2) {
                        Text(account.displayName).font(.ui(13, .semibold)).lineLimit(1)
                        Text(account.login).font(.ui(11)).foregroundStyle(.secondary).lineLimit(1)
                    }
                    Spacer(minLength: 0)
                }
                Text("\(entry.at.formatted(date: .abbreviated, time: .omitted)) · \(entry.summary)")
                    .font(.ui(10)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
                DeletedAccountActions(entry: entry)
            }
            .padding(10).frame(maxWidth: .infinity, alignment: .leading)
            .background(RowHighlight(fill: model.selectedID == account.id ? Color.accentColor.opacity(0.18) : .clear))
            .padding(.horizontal, 6).padding(.vertical, 2)
            .contentShape(Rectangle())
            .onTapGesture { model.selectedID = account.id }
        }
    }
}

struct DeletedAccountDetails: View {
    let entry: HistoryEntry

    var body: some View {
        if let account = entry.before {
            ScrollView {
                VStack(alignment: .leading, spacing: 18) {
                    Label("Deleted account", systemImage: "trash").font(.ui(12)).foregroundStyle(.secondary)
                    Text(account.displayName).font(.ui(23, .bold))
                    Text(account.login).font(.ui(13)).foregroundStyle(.secondary)
                    Text(entry.summary).font(.ui(13, .medium))
                    Text(entry.at.formatted(date: .long, time: .shortened)).font(.ui(12)).foregroundStyle(.secondary)
                    Divider()
                    Text("\(account.fields.count) detail\(account.fields.count == 1 ? "" : "s") · \(account.attachments.count) attachment\(account.attachments.count == 1 ? "" : "s") · \(account.hasGuard ? "Steam Guard saved" : "No Steam Guard")")
                        .font(.ui(12)).foregroundStyle(.secondary)
                    Text("Restore this account to view and edit its saved details.")
                        .font(.ui(12)).foregroundStyle(.secondary)
                    DeletedAccountActions(entry: entry)
                    Text("Delete forever removes this account’s history and any attachment files that are no longer referenced.")
                        .font(.ui(11)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
                }.padding(24).frame(maxWidth: .infinity, alignment: .leading)
            }
        }
    }
}

struct DeletedAccountActions: View {
    @EnvironmentObject var model: VaultModel
    let entry: HistoryEntry
    @State private var authenticating = false

    var body: some View {
        HStack(spacing: 16) {
            Button("Restore") { model.restore(entry: entry) }
            Button("Delete forever", role: .destructive) {
                authenticating = true
                Task {
                    if await model.authorize(.deleteForever(entry.id)) { model.deleteForever(entry: entry) }
                    authenticating = false
                }
            }
            if authenticating { ProgressView().controlSize(.mini) }
        }
        .buttonStyle(.link).font(.ui(11)).disabled(authenticating || !model.unlocked)
    }
}

private extension HistoryKind {
    var historyIcon: String {
        switch self {
        case .changed: "pencil"
        case .deleted: "trash"
        case .restored: "arrow.uturn.backward"
        case .created: "plus.circle"
        case .imported: "square.and.arrow.down"
        }
    }
}
