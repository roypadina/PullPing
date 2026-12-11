import XCTest
@testable import PullPingCore

final class UsageReportTests: XCTestCase {
    func popup(_ usage: ActivityEntry.UsageAction, _ need: NeedReason?, _ event: EventKind, seconds: Double, at: Date = t0) -> ActivityEntry {
        ActivityEntry(usage: usage, style: .hairline, need: need, event: event, seconds: seconds, at: at)
    }

    func testAggregatesPopupsAndRuns() {
        var pr = TrackedPR(id: "PR_1", accountID: UUID(), firstTrackedAt: t0)
        pr.repo = "octo-org/widgets"
        let rule = Automation(name: "Fix CI", kinds: [.ciFailed], workingDirectory: "/tmp", createdAt: t0)
        var asked = ActivityEntry(run: rule, pr: pr, account: me, event: .ciFailed, error: nil, at: t0)
        asked.ok = nil
        let entries = [
            popup(.open, .toReview, .reviewRequested, seconds: 10),
            popup(.open, .toReview, .reviewRequested, seconds: 30),
            popup(.snooze, .toReview, .reviewRequested, seconds: 2),
            popup(.autoHidden, .toReview, .reviewRequested, seconds: 8),
            popup(.resolved, .toReview, .newCommits, seconds: 60),
            popup(.dismissed, nil, .merged, seconds: 1),
            popup(.open, .ciFailed, .ciFailed, seconds: 5, at: t0.addingTimeInterval(-86_400 * 40)),  // before --since
            ActivityEntry(usage: .windowOpened, at: t0),
            ActivityEntry(run: rule, pr: pr, account: me, event: .ciFailed, error: nil, at: t0),
            ActivityEntry(run: rule, pr: pr, account: me, event: .ciFailed, error: "no folder", at: t0),
            asked,
            ActivityEntry(background: "Review in Background", stage: .started, pr: pr, account: me, runID: "R1", at: t0),
            ActivityEntry(background: "Review in Background", stage: .ready, pr: pr, account: me, runID: "R1", at: t0),
            ActivityEntry(setting: "Background Runs", what: "Turned on", by: "", at: t0),  // not a run
        ]
        let report = UsageReport.make(entries, since: t0.addingTimeInterval(-86_400 * 30))
        let review = report.byReason.first { $0.name == NeedReason.toReview.rawValue }
        XCTAssertEqual(review, UsageReport.Row(name: "to review", shown: 5, acted: 3, ignored: 1, resolved: 1, topActions: ["open", "snooze"],
                                               medianSecondsToAct: 10))
        XCTAssertEqual(report.byReason.map(\.name), ["to review", "update"])
        XCTAssertEqual(report.byKind.map(\.name), ["reviewRequested", "merged", "newCommits"])
        XCTAssertEqual(report.byKind.first?.medianSecondsToAct, 10)
        XCTAssertEqual(report.windowOpened, 1)
        XCTAssertEqual(report.automations, [UsageReport.RuleRow(name: "Fix CI", runs: 3, ok: 1, failed: 1, notStarted: 1),
                                            UsageReport.RuleRow(name: "Review in Background", runs: 1, ok: 1)])
        XCTAssertTrue(report.text.contains("to review"))
        XCTAssertEqual(UsageReport.make(entries, since: nil).byReason.first { $0.name == "CI failed" }?.shown, 1, "no --since: everything kept")
    }

    /// Usage lines stay out of `pullping activity` and never carry what others wrote.
    func testUsageLinesStayPrivateAndOutOfActivity() throws {
        let dir = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: dir) }
        let url = dir.appendingPathComponent("activity.jsonl")
        let entry = popup(.open, .mentioned, .mentioned, seconds: 3)
        ActivityLog.write([entry], appendingTo: url)
        XCTAssertEqual(ActivityLog.read(url), [entry])
        XCTAssertEqual([entry.title, entry.repo], ["", ""])
        XCTAssertNil(entry.summary)
        let env = ["PULLPING_ACTIVITY": url.path]
        XCTAssertEqual(AutomationCLI.run(["activity"], store: AutomationStore(url: nil), env: env, now: t0).output, "No activity.")
        let json = AutomationCLI.run(["analytics", "--json"], store: AutomationStore(url: nil), env: env, now: t0).output
        XCTAssertEqual(try StateStore.decoder.decode(UsageReport.self, from: Data(json.utf8)).byReason.first?.acted, 1)
    }
}
