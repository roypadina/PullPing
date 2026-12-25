import AppKit
import PullPingCore
import SwiftUI

/// How far the list is scrolled. Its own object, so a scroll redraws the header only, not the list.
@MainActor @Observable final class LookScroll {
    var offset: CGFloat = 0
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
                                     firstSync: !store.firstSync.isEmpty, failed: store.offline || store.hasError)
        breakdown = Attention.breakdown(store.prs(scope, .needsMe), counting: counting)
        new = store.signals(scope).values.reduce(0) { $0 + $1.new }
    }

    /// "10 to fix or answer" in words, for VoiceOver.
    var spoken: String { counts.map { "\($0.count) \($0.state.words)" }.joined(separator: ", ") }
}

/// The gradient header: the ring, one sentence, what the ring's colours mean, Refresh. It shrinks to one line as the list
/// scrolls: its height follows the scroll, so nothing jumps and there is no animation to reduce.
struct LookHeader<Accounts: View, More: View>: View {
    let store: Store
    let summary: LookSummary
    let scroll: LookScroll
    @ViewBuilder let accounts: () -> Accounts
    @ViewBuilder let more: () -> More
    @Environment(\.popupTheme) private var theme

    static var full: CGFloat { 138 }
    static var compact: CGFloat { 48 }

    var body: some View {
        let shrink = min(max(scroll.offset, 0), Self.full - Self.compact), small = shrink > (Self.full - Self.compact) * 0.6
        ZStack(alignment: .top) {
            if small { smallRow } else { fullRow.opacity(1 - shrink / (Self.full - Self.compact) * 1.4) }
        }
        .frame(maxWidth: .infinity).frame(height: Self.full - shrink, alignment: .top)
        .clipped()
        .background(Look.hero)
        .overlay(alignment: .topTrailing) { more().padding(.top, small ? 12 : 13).padding(.trailing, 14) }
    }

    private var fullRow: some View {
        HStack(alignment: .center, spacing: 16) {
            LookRing(counts: summary.counts, size: 98).help(summary.breakdown)
            VStack(alignment: .leading, spacing: 5) {
                accounts().padding(.trailing, 28)
                Text(verbatim: summary.headline).font(Look.font(21, .heavy)).foregroundStyle(theme.ink).lineLimit(2).minimumScaleFactor(0.85)
                    .accessibilityAddTraits(.isHeader)
                if !summary.counts.isEmpty { legend }
                if !store.accounts.isEmpty { HStack(spacing: 9) {
                    Button(store.syncing ? "Refreshing…" : "Refresh") { store.refresh() }
                        .buttonStyle(LookButtonStyle(primary: true)).disabled(store.syncing).help("Refresh now (⌘R)")
                    Text(verbatim: status).font(Look.font(12)).foregroundStyle(theme.secondaryInk).lineLimit(1)
                }.padding(.top, 2) }
            }
            .frame(maxWidth: .infinity, alignment: .leading)
        }
        .padding(.leading, 16).padding(.trailing, 14)
        .frame(height: Self.full)
    }

    private var smallRow: some View {
        HStack(spacing: 10) {
            LookRing(counts: summary.counts, size: 32)
            Text(verbatim: summary.headline).font(Look.font(15, .heavy)).foregroundStyle(theme.ink).lineLimit(1).accessibilityAddTraits(.isHeader)
            Spacer(minLength: 4)
            Button { store.refresh() } label: { Image(systemName: "arrow.clockwise").font(.system(size: 13, weight: .bold)).foregroundStyle(theme.primary) }
                .buttonStyle(.plain).disabled(store.syncing).help("Refresh now (⌘R)").accessibilityLabel("Refresh").padding(.trailing, 30)
        }
        .padding(.horizontal, 14).frame(height: Self.compact)
    }

    /// The ring's colours in words: "1 to fix · 8 your turn · 3 waiting"; the calm ones go first when the line is full.
    private var legend: some View {
        ViewThatFits(in: .horizontal) {
            legend(summary.counts)
            legend(summary.counts.filter { $0.state != .quiet })
            legend(summary.counts.filter(\.state.needsMe))
        }
        .help(summary.breakdown)
        .accessibilityElement(children: .ignore)
        .accessibilityLabel(summary.spoken + (summary.breakdown.isEmpty ? "" : ". " + summary.breakdown))
    }

    private func legend(_ counts: [(state: LookState, count: Int)]) -> some View {
        HStack(spacing: 9) {
            ForEach(counts, id: \.state) { item in
                HStack(spacing: 4) {
                    Circle().fill(theme.pastel(item.state.level)).overlay(Circle().strokeBorder(theme.ink.opacity(0.35), lineWidth: 0.5)).frame(width: 8, height: 8)
                    Text(verbatim: "\(item.count) \(item.state.words)").font(Look.font(12, .semibold)).foregroundStyle(theme.ink).fixedSize()
                }
            }
        }
    }

    /// "2 min ago · 11 new"; the offline line is the banner's.
    private var status: String {
        let age = store.lastPollAt.map { relativeAge($0, now: store.now) } ?? "Not updated yet"
        return summary.new > 0 ? "\(age) · \(summary.new) new" : age
    }
}

/// A filter chip: count first, a blue outline when chosen, a dot when something in it is new.
struct LookChip: View {
    let count: Int?
    let title: String
    let chosen: Bool
    let new: Bool
    var chevron = false
    @Environment(\.popupTheme) private var theme

    var body: some View {
        HStack(spacing: 4) {
            Text(verbatim: [count.map(String.init), title].compactMap { $0 }.joined(separator: " ")).font(Look.font(12, .bold)).foregroundStyle(theme.ink).fixedSize()
            if chevron { Image(systemName: "chevron.down").font(.system(size: 9, weight: .bold)).foregroundStyle(theme.secondaryInk) }
        }
        .padding(.horizontal, 9).frame(height: 27)
        .background(RoundedRectangle(cornerRadius: 9, style: .continuous).fill(theme.soft))
        .overlay(RoundedRectangle(cornerRadius: 9, style: .continuous).strokeBorder(chosen ? theme.primary : .clear, lineWidth: 2))
        .overlay(alignment: .topTrailing) {
            if new { Circle().fill(theme.primary).frame(width: 7, height: 7).padding(1.5).background(Circle().fill(theme.window)).offset(x: 3, y: -3) }
        }
        .contentShape(Rectangle())
    }
}

/// A problem, in words, with its way out: a pale strip over the list.
struct LookBanner<Action: View>: View {
    let symbol: String
    let text: String
    var level = PopupLevel.needsYou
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
