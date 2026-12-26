import AppKit
import PullPingCore
import SwiftUI
import XCTest
@testable import PullPing

/// Dev-only: the open pop-up in every state (full, long, scrolled, empty, first load, errors) and each notification style, light
/// and dark, made-up data. Skipped unless RENDER_LOOK=<dir>.
///   RENDER_LOOK=$PWD/build/look swift test --filter ScreenshotRenderTests/test_renderLook
extension ScreenshotRenderTests {
    // One test per kind and appearance, so they can run side by side.
    func test_renderLookPopupLight() throws { try renderLookPopup(dark: false) }
    func test_renderLookPopupDark() throws { try renderLookPopup(dark: true) }
    func test_renderLookNoticesLight() throws { try renderLookNotices(dark: false) }
    func test_renderLookNoticesDark() throws { try renderLookNotices(dark: true) }

    private func lookFile(_ name: String, _ dark: Bool) throws -> URL {
        guard let dir = ProcessInfo.processInfo.environment["RENDER_LOOK"] else { throw XCTSkip("set RENDER_LOOK=<dir> to render") }
        try FileManager.default.createDirectory(atPath: dir, withIntermediateDirectories: true)
        return URL(fileURLWithPath: dir).appendingPathComponent("\(name)-\(dark ? "dark" : "light").png")
    }

    private func renderLookPopup(dark: Bool) throws {
        func panel(_ name: String, _ store: Store, filter: Filter = .needsMe, expanded: [String] = [], scrolled: Bool = false) throws {
            let suite = "PullPing.LookRenderTests-\(dark)", defaults = try XCTUnwrap(UserDefaults(suiteName: suite))
            defer { defaults.removePersistentDomain(forName: suite) }
            defaults.set(filter.rawValue, forKey: DefaultsKey.panelFilter)
            try render(StatusPanelView(store: store, expanded: expanded).defaultAppStorage(defaults), size: Self.panelSize, dark: dark, scrollToEnd: scrolled, to: lookFile(name, dark))
        }
        try panel("popup", Fixtures.sampleStore())
        try panel("popup-mine", Fixtures.sampleStore(), filter: .myPRs)
        try panel("popup-details", Fixtures.sampleStore(), filter: .myPRs, expanded: ["PR_2"])
        try panel("popup-details-discussion", Fixtures.sampleStore(), filter: .discussions, expanded: ["D_1"])
        let clicked = Fixtures.agentStore(), t = Date()  // every item, so the first card and the closed ones show it
        for (i, phase) in [ClickedRun.Phase.starting, .running, .waits(since: t), .finished(at: t)].enumerated() {
            for id in clicked.tracked.prs.keys {
                clicked.clickedRuns[id] = ClickedRun(name: "Handle with Agent", place: clicked.automationFile.defaultTarget, agent: .claude, session: "s", at: t)
                clicked.clickedRuns[id]?.phase = phase
            }
            try panel("popup-clicked-\(i)", clicked)
        }
        try panel("popup-clicked-closed", clicked, filter: .myPRs)
        try panel("popup-clicked-open", clicked, filter: .myPRs, expanded: ["PR_2"])
        let long = Fixtures.longStore()
        try panel("popup-long", long)
        try panel("popup-long-scrolled", long, scrolled: true)
        try panel("popup-long-mine", long, filter: .myPRs)
        let quiet = Fixtures.sampleStore()
        quiet.setTracked { state in state.prs = state.prs.filter { ["PR_10", "PR_11", "PR_12", "PR_8", "PR_4"].contains($0.key) } }
        try panel("popup-empty", quiet)
        let first = Fixtures.sampleStore()
        first.setTracked { $0 = TrackedState() }
        first.syncing = true
        try panel("popup-first-load", first)
        let failed = Fixtures.sampleStore()
        failed.statuses[Fixtures.work.id] = .badToken
        failed.offline = true
        try panel("popup-error", failed)
        try panel("popup-no-accounts", Store(state: StateStore(url: nil), accounts: [], settings: AppSettings(), persist: false))
    }

    private func renderLookNotices(dark: Bool) throws {
        func notice(_ name: String, _ model: PanelModel, open: Bool, height: CGFloat) throws {
            let view = NotificationContent(model: model, onOpen: {}, onSnooze: { _ in }, onMute: {}, onDismiss: {}, onHover: { _ in }, forceExpanded: open)
            try render(view.frame(height: height, alignment: .top).padding(.top, 20).background(Self.backdrop(dark)),
                       size: NSSize(width: Theme.panelWidth + 48, height: height + 20), dark: dark, to: lookFile(name, dark))
        }
        for style in AlertStyle.perCase {
            for c in PopupCase.allCases {
                let model = PanelModel.sample(c)
                model.style = style
                try notice("notice-\(style.rawValue)-\(c.rawValue)", model, open: true, height: 290)
            }
        }
        let capsule = PanelModel.sample(.direct)
        capsule.style = .capsule
        try notice("notice-capsule-closed", capsule, open: false, height: 130)
        let run = PanelModel.sample(.fix)
        run.run = RunLine(phase: .running, text: "Agent running · Fix failing CI in Terminal")
        try notice("notice-run", run, open: true, height: 290)
        let failure = PanelModel.sample(.fix)
        failure.run = RunLine(phase: .failed, text: "Couldn't start Fix failing CI · the folder ~/Code/api is gone")
        try notice("notice-run-failed", failure, open: true, height: 290)
        let waits = PanelModel.sample(.review)
        waits.starts = (RunLine(phase: .waiting, text: "Starts at 14:30 · Review for me"),
                        [PanelAction(id: UUID(), title: "Run Now", run: {}, symbol: "play.fill"), PanelAction(id: UUID(), title: "Cancel", run: {})])
        try notice("notice-run-waits", waits, open: true, height: 290)
        let news = Fixtures.sampleStore().tracked.prs["D_2"]!
        try notice("notice-discussion", PanelModel(pr: news, events: news.events, alert: false, account: "@dana"), open: true, height: 290)
        var over = Fixtures.sampleStore().tracked.prs["PR_7"]!
        over.events = [PREvent(id: "M1", prID: over.id, kind: .merged, actor: "alice", at: Date().addingTimeInterval(-180), summary: "", url: nil, isOwn: false)]
        try notice("notice-merged", PanelModel(pr: over, events: over.events, alert: false, account: "@dana"), open: true, height: 290)
        let digest = PanelModel.sampleDigest(6)
        digest.style = .digest
        digest.block.room = digest.block.height(NotificationContent(model: digest, onOpen: {}, onSnooze: { _ in }, onMute: {}, onDismiss: {}, onHover: { _ in }).content.rows)
        try notice("notice-group", digest, open: true, height: digest.block.room + 24)
    }

    static let panelSize = NSSize(width: StatusPanelView.size.width, height: StatusPanelView.size.height)
}
