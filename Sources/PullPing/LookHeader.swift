import AppKit
import PullPingCore
import SwiftUI

/// How far the list is scrolled. Its own object, so a scroll redraws the header only, not the list.
@MainActor @Observable final class LookScroll {
    var offset: CGFloat = 0
}

extension Scope {
    func covers(_ account: Account) -> Bool { self == .all || self == .account(account.id) }
}

/// What the header says, for one account or all.
struct LookSummary {
    /// Open items by state, in the ring's order; only the ones that exist.
    let counts: [(state: LookState, count: Int)]
    let headline: String
    /// "2 to review · 1 ready to merge": the reasons in full.
    let breakdown: String
    let new: Int

    @MainActor init(store: Store, scope: Scope) {
        let counting = store.settings.badgeReasons
        let open = store.prs.filter { scope.matches($0) && $0.state == .open && !$0.muted && !$0.hidden }
        let states = Dictionary(grouping: open) { LookState($0, counting: counting) }
        counts = LookState.allCases.compactMap { state in states[state].map { (state, $0.count) } }
        headline = LookText.headline(needs: counts.filter(\.state.needsMe).reduce(0) { $0 + $1.count }, open: open.count, accounts: !store.accounts.isEmpty,
                                     firstSync: store.firstSync.contains(where: scope.covers), failed: store.offline || store.errorAccounts.contains(where: scope.covers))
        breakdown = Attention.breakdown(store.prs(scope, .needsMe), counting: counting)
        new = store.signals(scope).values.reduce(0) { $0 + $1.new }
    }

    /// "10 to fix or answer" in words, for VoiceOver.
    var spoken: String { counts.map { "\($0.count) \($0.state.words)" }.joined(separator: ", ") }
}

/// The gradient header: the ring, one sentence, what the ring's colours mean, how fresh it is. It shrinks to one line as the list
/// scrolls: its height follows the scroll, so nothing jumps and there is no animation to reduce.
struct LookHeader<Accounts: View, More: View>: View {
    let store: Store
    let summary: LookSummary
    let scroll: LookScroll
    @ViewBuilder let accounts: () -> Accounts
    @ViewBuilder let more: () -> More
    @Environment(\.popupTheme) private var theme

    static var full: CGFloat { 118 }
    static var compact: CGFloat { 48 }

    var body: some View {
        let shrink = min(max(scroll.offset, 0), Self.full - Self.compact), small = shrink > (Self.full - Self.compact) * 0.6
        ZStack(alignment: .top) {
            if small { smallRow } else { fullRow.opacity(1 - shrink / (Self.full - Self.compact) * 1.4) }
        }
        .frame(maxWidth: .infinity).frame(height: Self.full - shrink, alignment: .top)
        .clipped()
        .background(Look.hero)
        .overlay(alignment: .topTrailing) { more().padding(.top, 12).padding(.trailing, 14) }
    }

    private var fullRow: some View {
        HStack(alignment: .center, spacing: 16) {
            LookRing(counts: summary.counts, size: 90).tip(ringTip)
            VStack(alignment: .leading, spacing: 5) {
                accounts().padding(.trailing, 28)
                Text(verbatim: summary.headline).font(Look.font(21, .heavy)).foregroundStyle(theme.ink).lineLimit(2).minimumScaleFactor(0.85)
                    .accessibilityAddTraits(.isHeader)
                if !summary.counts.isEmpty { legend }
                if !store.accounts.isEmpty { refresh }
            }
            .frame(maxWidth: .infinity, alignment: .leading)
        }
        .padding(.leading, 16).padding(.trailing, 14)
        .frame(height: Self.full)
    }

    /// How old the data is, and the button that renews it: quiet, since the app refreshes by itself.
    private var refresh: some View {
        Button { if !store.syncing { store.refresh() } } label: {  // not disabled: the dimmed words would be unreadable
            HStack(spacing: 5) {
                refreshIcon(11)
                Text(verbatim: status).font(Look.font(12, store.offline ? .bold : .medium)).foregroundStyle(store.offline ? theme.hue(.bad) : theme.secondaryInk).lineLimit(1)
            }
            .frame(height: 20).contentShape(Rectangle())
        }
        .buttonStyle(.plain).tip("Refresh now (⌘R)")
        .accessibilityLabel("Refresh").accessibilityValue(status)
    }

    private func refreshIcon(_ size: CGFloat) -> some View {
        Image(systemName: store.offline ? "wifi.slash" : "arrow.clockwise").font(.system(size: size, weight: .bold))
            .foregroundStyle(store.offline ? theme.hue(.bad) : theme.primary)
    }

    private var smallRow: some View {
        HStack(spacing: 10) {
            LookRing(counts: summary.counts, size: 32).tip(ringTip)
            Text(verbatim: summary.headline).font(Look.font(15, .heavy)).foregroundStyle(theme.ink).lineLimit(1).accessibilityAddTraits(.isHeader)
            Spacer(minLength: 4)
            Button { if !store.syncing { store.refresh() } } label: { refreshIcon(13).frame(width: 22, height: 22).contentShape(Rectangle()) }
                .buttonStyle(.plain).tip("\(status). Refresh now (⌘R)")
                .accessibilityLabel("Refresh").accessibilityValue(status).padding(.trailing, 26)
        }
        .padding(.horizontal, 14).frame(height: Self.compact)
    }

    /// What the ring means: "2 to review · 1 ready to merge", or that nothing needs me.
    private var ringTip: String { summary.breakdown.isEmpty ? "How your open items stand" : "What needs you: \(summary.breakdown)" }

    /// The ring's colours in words: "1 to fix · 8 your turn · 1 ready".
    private var legend: some View {
        legend(LookRing.colored(summary.counts))
        .tip(summary.breakdown)
        .accessibilityElement(children: .ignore)
        .accessibilityLabel(summary.spoken + (summary.breakdown.isEmpty ? "" : ". " + summary.breakdown))
    }

    private func legend(_ counts: [(state: LookState, count: Int)]) -> some View {
        HStack(spacing: 9) {
            ForEach(counts, id: \.state) { item in
                HStack(spacing: 4) {
                    Circle().fill(theme.pastel(item.state.level)).overlay(Circle().strokeBorder(theme.ink.opacity(0.35), lineWidth: 0.5)).frame(width: 8, height: 8)
                    Text(verbatim: "\(item.count) \(item.state.words)").font(Look.font(12)).foregroundStyle(theme.ink).fixedSize()
                }
            }
        }
    }

    /// "2 min ago · 11 new", "Offline · from 2 min ago".
    private var status: String {
        if store.syncing { return "Refreshing…" }
        if store.offline { return store.lastPollAt.map { "Offline · from \(relativeAge($0, now: store.now))" } ?? "Offline" }
        let age = store.lastPollAt.map { relativeAge($0, now: store.now) } ?? "Not updated yet"
        return summary.new > 0 ? "\(age) · \(summary.new) new" : age
    }
}

/// A filter chip: count first, a blue outline when chosen, a dot when it is not and something in it is new. An empty list is dimmed.
struct LookChip: View {
    let count: Int?
    let title: String
    let chosen: Bool
    let new: Bool
    var chevron = false
    @Environment(\.popupTheme) private var theme

    var body: some View {
        HStack(spacing: 4) {
            Text(verbatim: [count.map(String.init), title].compactMap { $0 }.joined(separator: " ")).font(Look.font(12, chosen ? .bold : .medium)).foregroundStyle(count == 0 && !chosen ? theme.secondaryInk : theme.ink).fixedSize()
            if chevron { Image(systemName: "chevron.down").font(.system(size: 9, weight: .bold)).foregroundStyle(theme.secondaryInk) }
        }
        .padding(.horizontal, 9).frame(height: 27)
        .background(RoundedRectangle(cornerRadius: 9, style: .continuous).fill(theme.soft))
        .overlay(RoundedRectangle(cornerRadius: 9, style: .continuous).strokeBorder(chosen ? theme.primary : .clear, lineWidth: 2))
        .overlay(alignment: .topTrailing) {
            if new && !chosen { Circle().fill(theme.primary).frame(width: 7, height: 7).padding(1.5).background(Circle().fill(theme.window)).offset(x: 3, y: -3) }
        }
        .contentShape(Rectangle())
    }
}

/// A problem, in words, with its way out: a pale strip over the list.
struct LookBanner<Action: View>: View {
    let symbol: String
    let text: String
    let level: PopupLevel
    @ViewBuilder var action: () -> Action
    @Environment(\.popupTheme) private var theme

    var body: some View {
        HStack(spacing: 8) {
            Image(systemName: symbol).font(.system(size: 12, weight: .bold)).accessibilityHidden(true)
            Text(verbatim: text).font(Look.font(12.5, .bold)).lineLimit(2).fixedSize(horizontal: false, vertical: true)
            Spacer(minLength: 4)
            action()
        }
        .foregroundStyle(theme.hue(level))
        .padding(.leading, 12).padding(.trailing, 7).padding(.vertical, 6).frame(minHeight: 34)
        .background(RoundedRectangle(cornerRadius: 12, style: .continuous).fill(theme.pill(level)))
    }
}
