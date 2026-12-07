import SwiftUI
import VaultCore

/// Only Guard displays observe the second hand. Publishing it on VaultModel
/// rebuilds open context menus and repeatedly resets native submenu tracking.
@MainActor
final class SteamGuardClock: ObservableObject {
    @Published private(set) var now: Int64
    init(now: Int64 = Int64(Date().timeIntervalSince1970)) { self.now = now }
    var secondsRemaining: Int { SteamGuard.secondsRemaining(at: now) }
    func update(_ time: Int64) {
        guard now != time else { return }
        now = time
    }
    func code(for account: Account) -> String? {
        guard let secret = account.guardSecrets?.sharedSecretData else { return nil }
        return SteamGuard.code(sharedSecret: secret, time: now)
    }
}

struct AccountRowGuard: View {
    @ObservedObject var clock: SteamGuardClock
    let account: Account
    let copied: Bool
    let hideCode: Bool

    var body: some View {
        HStack(spacing: 10) {
            // The code keeps its slot while "Copied" shows on top of it, so nothing
            // next to it (like the Confirmations button) moves when you click.
            codeText
                .opacity(copied ? 0 : 1)
                .overlay(alignment: .trailing) {
                    if copied {
                        Label("Copied", systemImage: "checkmark")
                            .font(.ui(13, .semibold)).foregroundStyle(.green)
                            .fixedSize()
                    }
                }
            if account.hasGuard { CountdownRing(seconds: clock.secondsRemaining) }
        }
    }

    @ViewBuilder private var codeText: some View {
        if hideCode && account.hasGuard {
            Text("•••••").font(.custom("Menlo", size: 17)).foregroundStyle(.secondary)
        } else if let code = clock.code(for: account) {
            Text(code).font(.custom("Menlo", size: 17).weight(.bold)).tracking(1)
        } else {
            Text("no guard").font(.ui(11)).foregroundStyle(.tertiary)
        }
    }
}

struct AccountGuardPanel: View {
    @ObservedObject var clock: SteamGuardClock
    let account: Account

    var body: some View {
        HStack(spacing: 16) {
            VStack(alignment: .leading, spacing: 2) {
                Text("LOGIN CODE").font(.ui(10, .semibold)).foregroundStyle(.secondary)
                Text(clock.code(for: account) ?? "—").font(.custom("Menlo", size: 32).weight(.bold)).tracking(2)
            }
            Spacer()
            ZStack {
                CountdownRing(seconds: clock.secondsRemaining, size: 52)
                Text("\(clock.secondsRemaining)").font(.ui(14, .semibold))
            }
        }
    }
}

/// Yellow countdown for Steam's trade hold after a new authenticator.
/// Hidden once the hold ends; the end date is in the tooltip.
struct TradeHoldBadge: View {
    @ObservedObject var clock: SteamGuardClock
    let start: Date
    var detailed = false

    var body: some View {
        let end = start.addingTimeInterval(TradeHold.duration)
        if let left = TradeHold.remaining(from: start, now: Date(timeIntervalSince1970: TimeInterval(clock.now))) {
            let short = TradeHold.shortLabel(left)
            let ends = end.formatted(date: .abbreviated, time: .shortened)
            HStack(spacing: 3) {
                Image(systemName: "hourglass")
                Text(detailed ? "Trade hold · \(short) left · ends \(ends)" : short)
            }
            .font(.ui(detailed ? 11 : 10, .bold)).foregroundStyle(Color.black.opacity(0.8))
            .lineLimit(1)
            .padding(.horizontal, detailed ? 8 : 5).frame(minHeight: detailed ? 20 : 16)
            .background(Capsule().fill(Color.yellow))
            // In a tight list row the name truncates; the pill never wraps to "14 / d".
            .fixedSize(horizontal: !detailed, vertical: false)
            .help("Trade hold ends \(ends)")
            .accessibilityLabel("Trade hold, \(short) left, ends \(ends)")
        }
    }
}
