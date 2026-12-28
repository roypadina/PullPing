import AppKit
import PullPingCore
import SwiftUI
import XCTest
@testable import PullPing

/// Dev-only: where the panel shows what is new, made-up data, light and dark. Skipped unless RENDER_NEWS=<dir>.
///   RENDER_NEWS=$PWD/build/news swift test --filter ScreenshotRenderTests/test_renderNews
extension ScreenshotRenderTests {
    func test_renderNews() throws {
        guard let dir = ProcessInfo.processInfo.environment["RENDER_NEWS"] else { throw XCTSkip("set RENDER_NEWS=<dir> to render") }
        try FileManager.default.createDirectory(atPath: dir, withIntermediateDirectories: true)
        for dark in [false, true] {
            func save(_ name: String, _ view: some View, _ size: NSSize) throws {
                try render(view, size: size, dark: dark, to: URL(fileURLWithPath: dir).appendingPathComponent("\(name)-\(dark ? "dark" : "light").png"))
            }
            func panel(_ name: String, _ store: Store, filter: Filter = .myPRs, onlyNew: Bool = false) throws {
                let suite = "PullPing.NewsRenderTests", defaults = try XCTUnwrap(UserDefaults(suiteName: suite))
                defer { defaults.removePersistentDomain(forName: suite) }
                defaults.set(filter.rawValue, forKey: DefaultsKey.panelFilter)
                defaults.set(Fixtures.personal.id.uuidString, forKey: DefaultsKey.panelAccount)
                try save(name, StatusPanelView(store: store, onlyNew: onlyNew).defaultAppStorage(defaults), Self.panelSize)
            }
            let over = Self.newsStore(talk: false), news = Self.newsStore(talk: true)
            try panel("over", over)
            try panel("news", news)
            try panel("closed", news, filter: .closed)
            try panel("only-new", news, onlyNew: true)
            for (name, store) in [("menu-over", over), ("menu-news", news)] {
                let menu = FilterMenu.make(filters: Filter.allCases.filter { $0 != .discussions }, map: store.signals(.account(Fixtures.personal.id)), current: .myPRs, repos: [], repo: nil,
                                           select: { _ in }, selectRepo: { _ in })
                try save(name, MenuDrawing(menu: menu), NSSize(width: 260, height: 190))
            }
        }
    }

    /// Six closed pull requests nobody marked as read. `talk`: on three of them someone wrote after they closed.
    static func newsStore(talk: Bool) -> Store {
        let store = Fixtures.sampleStore(), t = Date()
        store.markRead(Set(store.tracked.prs.keys))
        let titles = ["Read-only sign-in", "Faster first sync", "Say why a check failed", "Keep the window size", "Shorter update notes", "Sort by last change",
                      "Drop the old cache", "New icon for drafts", "Fix a typo in Settings"]
        store.setTracked { state in
            for (i, title) in titles.enumerated() {
                func at(_ hours: Double) -> Date { t.addingTimeInterval(-3600 * (hours + Double(i) * 20)) }
                var pr = TrackedPR(id: "N\(i)", accountID: Fixtures.personal.id, firstTrackedAt: at(30))
                (pr.repo, pr.number, pr.title, pr.authorLogin, pr.roles) = ("octo-org/widgets", 60 + i, title, "erin", [.reviewer])
                (pr.state, pr.closedAt, pr.updatedAt) = (.merged, at(3), at(3))
                func event(_ id: String, _ kind: EventKind, _ actor: String, _ hours: Double, _ text: String = "", own: Bool = false) -> PREvent {
                    PREvent(id: id, prID: pr.id, kind: kind, actor: actor, at: at(hours), summary: text, url: nil, isOwn: own)
                }
                pr.events = [event("a\(i)", .reviewRequested, "erin", 20), event("b\(i)", .newCommits, "erin", 10, "pushed 4f2a91c"), event("c\(i)", .merged, "dana", 3, own: true)]
                if talk, i % 2 == 1, i < 6 { pr.events.append(event("d\(i)", .comment, "erin", 1, "One more case fails for me")) }
                if i > 5 { pr.lastReadAt = t }
                state.prs[pr.id] = pr
            }
        }
        return store
    }
}

/// The menu's own items, drawn as macOS 27 shows them: no icons. A real menu can't be opened without showing on the screen.
private struct MenuDrawing: View {
    let menu: NSMenu
    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            ForEach(Array(menu.items.enumerated()), id: \.offset) { _, item in
                HStack(spacing: 6) {
                    Image(systemName: "checkmark").font(.system(size: 11, weight: .bold)).opacity(item.state == .on ? 1 : 0)
                    Text(verbatim: item.title)
                    Spacer()
                    if let badge = item.badge { Text(verbatim: badge.stringValue ?? "\(badge.itemCount)").font(.system(size: 11)).padding(.horizontal, 6).background(Capsule().fill(.quaternary)) }
                }
                .font(.system(size: 13)).frame(height: 24).padding(.horizontal, 12)
            }
        }
        .frame(maxHeight: .infinity)
    }
}
