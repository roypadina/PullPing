import PullPingCore
import XCTest
@testable import PullPing

final class PopupSnoozeTests: XCTestCase {
    func testOnlyStillFailingItemsReturnAfterSnooze() {
        let now = Date(timeIntervalSince1970: 10_000)
        func pr(_ id: String, ci: CIState) -> TrackedPR {
            var pr = TrackedPR(id: id, accountID: UUID(), firstTrackedAt: now)
            pr.roles = [.author]
            pr.ci = ci
            return pr
        }
        var snoozes = PopupReminders()
        for id in ["failing", "recovered", "removed"] {
            let event = PREvent(id: id, prID: id, kind: .ciFailed, actor: "Build", at: now, summary: "Checks failed", url: URL(string: "https://example.invalid/pull/1")!, isOwn: false)
            snoozes.snooze(id, .minutes15, events: [event], now: now)
        }
        let prs = ["failing": pr("failing", ci: .failure), "recovered": pr("recovered", ci: .success)]
        XCTAssertTrue(snoozes.isSnoozed("failing", now: now))
        XCTAssertTrue(snoozes.takeDue(now: now.addingTimeInterval(899), prs: prs).isEmpty)
        XCTAssertEqual(snoozes.takeDue(now: now.addingTimeInterval(900), prs: prs).flatMap(\.events).map(\.id), ["failing"])
        XCTAssertTrue(snoozes.takeDue(now: now.addingTimeInterval(901), prs: prs).isEmpty)
    }
}
