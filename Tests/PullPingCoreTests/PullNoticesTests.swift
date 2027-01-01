import Darwin
import XCTest
@testable import PullPingCore

final class PullNoticesTests: XCTestCase {
    private func item() -> TrackedPR {
        var pr = TrackedPR(id: "PR_12", accountID: UUID(), firstTrackedAt: t0)
        pr.repo = "octo-org/widgets"
        pr.number = 12
        pr.title = "Add widget cache"
        return pr
    }

    private func event(_ id: String, kind: EventKind = .comment, own: Bool = false) -> PREvent {
        PREvent(id: id, prID: "PR_12", kind: kind, actor: "alice", at: t0, summary: "", url: nil, isOwn: own)
    }

    private func key(_ event: PREvent) -> String {
        PullNotices.eventKey(prID: event.prID, eventID: event.id)
    }

    func testHeldBackUsesQuietReasonsAndOnlyCountsNewsThatWouldShow() {
        let comment = event("comment")
        let label = event("label", kind: .labeled)
        let own = event("own", own: true)
        var bot = own
        bot.bot = true
        let later = t0.addingTimeInterval(60)
        func styleOff(_: inout TrackedPR, _ settings: inout AppSettings) {
            settings.needStyles[.newComments] = .off
        }
        let cases: [(String, [PREvent], Set<String>, String?, (inout TrackedPR, inout AppSettings) -> Void)] = [
            ("empty", [], [], nil, { _, _ in }),
            ("shown", [comment], [], nil, { _, _ in }),
            ("own", [own], [], nil, { _, _ in }),
            ("bot", [bot], [], nil, { _, _ in }),
            ("activity only", [label], [], nil, { _, _ in }),
            ("style Off", [comment], [], nil, styleOff),
            ("offer overrides style Off", [comment], [comment.id], nil, styleOff),
            ("snoozed", [comment], [], "snoozed", { pr, _ in pr.snoozedUntil = later }),
            ("dismissed", [comment], [], "dismissed", { pr, _ in pr.hidden = true }),
            ("muted", [comment], [], "muted", { pr, _ in pr.muted = true }),
            ("paused", [label, comment], [], "paused", { _, settings in settings.pausedUntil = later }),
            ("notifications off", [comment], [], "off", { _, settings in settings.notificationsEnabled = false }),
            ("style Off while muted", [comment], [], nil, { pr, settings in
                pr.muted = true
                settings.needStyles[.newComments] = .off
            }),
            ("style Off while paused", [comment], [], nil, { _, settings in
                settings.pausedUntil = later
                settings.needStyles[.newComments] = .off
            }),
            ("quiet while paused", [own, bot, label], [], nil, { _, settings in settings.pausedUntil = later }),
            ("offer held while paused", [label], [label.id], "paused", { _, settings in settings.pausedUntil = later }),
            ("another event shows the group", [comment, event("mention", kind: .mentioned)], [], nil, styleOff)
        ]
        for (name, events, offered, expected, configure) in cases {
            var pr = item()
            pr.roles = [.author]
            var settings = AppSettings()
            configure(&pr, &settings)
            XCTAssertEqual(PullNotices.heldBack(events, pr: pr, settings: settings, offered: offered, now: t0), expected, name)
        }
    }

    func testNewerNewsUsesArrivalOrderAfterTheLastAnchor() {
        var pr = item()
        let old = event("old")
        let last = event("last")
        let own = event("own", own: true)
        var otherAccount = event("other-account")
        otherAccount.mine = true
        var seeded = event("seeded")
        seeded.seeded = true
        let known = Set([key(old)])
        pr.events = [old, last, own, otherAccount, seeded]
        XCTAssertFalse(PullNotices.newerNews(than: known, last: key(last), on: pr))
        XCTAssertTrue(PullNotices.newerNews(than: known, last: nil, on: pr))

        var late = event("late")
        late.at = t0.addingTimeInterval(-3600)
        pr.events.append(late)
        XCTAssertTrue(PullNotices.newerNews(than: known, last: key(last), on: pr))
        XCTAssertFalse(PullNotices.newerNews(than: known.union([key(late)]), last: key(last), on: pr))
        XCTAssertFalse(PullNotices.newerNews(than: [key(late)], last: key(event("fell-out")), on: pr))

        pr.events = (0..<50).map { event("own-\($0)", own: true) }
        XCTAssertTrue(PullNotices.newerNews(than: known, last: key(last), on: pr), "The stored anchor fell out of the last 50")

        let reminder = event("reminder", kind: .reminder)
        XCTAssertFalse(PullNotices.newerNews(than: [key(reminder)], last: nil, on: pr), "Reminder-only entry")
        pr.events.append(event("foreign"))
        XCTAssertTrue(PullNotices.newerNews(than: [key(reminder)], last: nil, on: pr))
        pr.events = []
        XCTAssertFalse(PullNotices.newerNews(than: [], last: nil, on: pr))
        XCTAssertTrue(PullNotices.newerNews(than: [], last: key(last), on: pr))
    }

    func testEntryStoresOnlyItsTitlePlaceAndIdentifiers() throws {
        let marker = "PRIVATE_MARKER"
        let url = URL(string: "https://example.invalid/\(marker)")!
        var pr = item()
        let noticeID = UUID()
        pr.title = " Add\nwidget \u{200B}cache "
        pr.url = url
        pr.authorLogin = marker
        pr.category = marker
        pr.stateReason = marker
        pr.reviewDecision = marker
        pr.mergeState = marker
        pr.checks = [CheckSummary(name: marker, state: .pending, url: url)]
        pr.reviewers = [ReviewSummary(login: marker, state: marker, submittedAt: t0, requested: false, commitOID: marker)]
        pr.headOID = marker
        pr.headRef = marker
        pr.baseRef = marker
        pr.defaultBranch = marker
        pr.requestedTeams = [marker]
        pr.assignees = [marker]
        pr.seenEventIDs = [marker]
        pr.lastWord = LastWord(login: marker, at: t0, waits: true, seen: t0)
        var request = event("rr:\(marker):today", kind: .reviewRequested)
        request.actor = marker
        request.summary = marker
        request.excerpt = marker
        request.path = marker
        request.url = url
        var label = event("label:\(marker)", kind: .labeled)
        label.summary = "Labels: \(marker)"
        let late = event("late:\(marker)")
        pr.events = [request, late]
        pr.snoozedPopup = SnoozedPopup(at: t0, events: [label])

        let entry = PullNotices.entry(id: noticeID, pr: pr, events: [label, request]) { reason in
            XCTAssertEqual(reason, .toReview)
            return "Review requested"
        }
        XCTAssertEqual(entry.id, noticeID)
        XCTAssertEqual(entry.kind, "pull")
        XCTAssertEqual(entry.title, "Add widget cache")
        XCTAssertEqual(entry.place, "octo-org/widgets #12 · Review requested")
        XCTAssertEqual(entry.refs, ["item": pr.id, "account": pr.accountID.uuidString, "ref": "octo-org/widgets#12",
                                    "events": "\(key(label)),\(key(request))", "last": key(late)])
        XCTAssertEqual(key(request), NoticeHistory.id(from: "\(pr.id)|\(request.id)").uuidString)
        let data = try JSONEncoder().encode(entry)
        XCTAssertFalse(String(decoding: data, as: UTF8.self).contains(marker))
        let fields = try XCTUnwrap(JSONSerialization.jsonObject(with: data) as? [String: Any])
        XCTAssertEqual(Set(fields.keys), ["id", "kind", "title", "place", "refs", "steps"])
        XCTAssertTrue(entry.steps.isEmpty)
    }

    func testEntryKindsFallbackTitleAndNote() {
        var pr = item()
        let closed = event("closed", kind: .closed)
        let id = UUID()
        func entry(_ events: [PREvent]) -> NoticeEntry {
            PullNotices.entry(id: id, pr: pr, events: events) { _ in
                XCTFail("The popup uses the kind title")
                return ""
            }
        }

        XCTAssertEqual(entry([closed]).place, "octo-org/widgets #12 · Closed without merging")
        pr.isIssue = true
        XCTAssertEqual(entry([closed]).kind, "issue")
        XCTAssertEqual(entry([closed]).place, "octo-org/widgets #12 · Closed")
        pr.isIssue = false
        pr.isDiscussion = true
        let noEvents = entry([])
        XCTAssertEqual(noEvents.kind, "discussion")
        XCTAssertEqual(noEvents.place, "octo-org/widgets #12 · Update")
        XCTAssertEqual(noEvents.refs["events"], "")
        XCTAssertNil(noEvents.refs["last"])
        XCTAssertEqual(PullNotices.note(id: id, kind: "update", title: "Update ready", refs: ["version": "1.2"]),
                       NoticeEntry(id: id, kind: "update", title: "Update ready", refs: ["version": "1.2"]))
        let activity = URL(fileURLWithPath: "/example/pullping/custom.jsonl")
        XCTAssertEqual(PullNotices.url(["PULLPING_ACTIVITY": activity.path]),
                       activity.deletingLastPathComponent().appendingPathComponent("notices.jsonl"))
    }

    func testWords() {
        let cases: [(NoticeStep.What, NoticeStep.Who, String, String)] = [
            (.acted, .you, "openApp", "You opened PullPing"),
            (.acted, .you, "muted", "You muted it"),
            (.acted, .you, "mutedRepo", "You muted its repository"),
            (.acted, .you, "reminder", "You set a reminder"),
            (.acted, .you, "untracked", "You stopped tracking it"),
            (.acted, .you, "cancelled", "You cancelled the run"),
            (.acted, .you, "button", "You chose “Example”"),
            (.acted, .elsewhere, "muted", "Muted from the command line"),
            (.acted, .elsewhere, "mutedRepo", "Muted its repository from the command line"),
            (.acted, .elsewhere, "opened", "Opened from the command line"),
            (.dismissed, .you, "untilChange", "You hid it until something changes"),
            (.resolved, .elsewhere, "merged", "Merged on GitHub"),
            (.resolved, .elsewhere, "closed", "Closed on GitHub"),
            (.resolved, .elsewhere, "settled", "It asked nothing of you any more"),
            (.resolved, .app, "untracked", "PullPing stopped tracking it"),
            (.resolved, .app, "cleared", "No longer needed"),
            (.acted, .you, "snoozedItem", "You snoozed the item"),
            (.notShown, .app, "dismissed", "Not shown: you had dismissed it"),
            (.notShown, .app, "settled", "Not shown again: nothing left to do on it"),
            (.notShown, .app, "screen", "Not shown: no screen"),
            (.runStarted, .rule, "resume", "Your rule “Example” resumed the session"),
            (.runStarted, .rule, "new", "Your rule “Example” started a session"),
            (.runStarted, .rule, "sent", "Your rule “Example” told the open session"),
            (.runStarted, .rule, "background", "Your rule “Example” started a background run"),
            (.runStarted, .you, "sent", "You sent it to its open session"),
            (.runStarted, .you, "background", "You started a background run"),
            (.runStarted, .you, "ran", "You ran “Example”"),
            (.runFailed, .app, "refused", "The run was refused"),
            (.shown, .app, "updateShown", "Shown: the update was ready"),
            (.acted, .you, "updateOpened", "You opened What’s New"),
            (.closed, .you, "updateClosed", "You closed the update notice"),
            (.snoozed, .you, "updateLater", "You chose Later")
        ]
        for (what, who, code, expected) in cases {
            XCTAssertEqual(PullNotices.words(NoticeStep(at: t0, what: what, who: who, code: code, name: "Example")), expected, code)
        }
        let until = t0.addingTimeInterval(3600)
        let later = NoticeStep(at: t0, what: .snoozed, who: .you, code: "updateLater", until: until)
        XCTAssertTrue(PullNotices.words(later)?.hasPrefix("You chose Later, until ") == true)
        for what in [NoticeStep.What.dismissed, .closed, .snoozed] {
            var step = NoticeStep(at: t0, what: what, who: .app, until: until)
            let expected = NoticeWords.sentence(step) + " from the command line"
            step.who = .elsewhere
            XCTAssertEqual(PullNotices.words(step), expected)
        }
        let paused = NoticeStep(at: t0, what: .notShown, who: .app, code: "paused")
        XCTAssertNil(PullNotices.words(paused))
        XCTAssertEqual(NoticeWords.sentence(paused, words: PullNotices.words), "Not shown: alerts were paused")
        XCTAssertEqual(NoticeWords.pill(.missed, step: paused, words: PullNotices.words), "Missed: alerts were paused")
        XCTAssertNil(PullNotices.words(NoticeStep(at: t0, what: .shown, who: .app)))
    }

    func testActivityDaysDecoding() throws {
        let decoder = JSONDecoder()
        XCTAssertEqual(AppSettings().activityDays, 30)
        XCTAssertEqual(try decoder.decode(AppSettings.self, from: Data("{}".utf8)).activityDays, 30)
        for (stored, expected) in [(-1, 1), (0, 1), (1, 1), (7, 7), (30, 30), (45, 45), (90, 90), (365, 365), (366, 365)] {
            let data = Data("{\"activityDays\":\(stored)}".utf8)
            XCTAssertEqual(try decoder.decode(AppSettings.self, from: data).activityDays, expected)
        }
    }

    func testActivityAndSnoozeLinksRoundTripAndAreOptional() throws {
        let notice = UUID()
        let event = event("comment")
        var activity = ActivityEntry(event: event, pr: item(), account: "dana", panel: .banner, quiet: nil, phone: false,
                                     updates: .everything, at: t0)
        XCTAssertEqual(activity.eventID, event.id)
        XCTAssertEqual(activity.what, "Comment added · alice")
        let unlinked = ActivityEntry(at: t0, kind: .action, pr: item(), account: "dana")
        let data = try ActivityLog.encoder.encode(unlinked)
        let decoded = try XCTUnwrap(JSONSerialization.jsonObject(with: data) as? [String: Any])
        XCTAssertNil(decoded["notice"])
        XCTAssertNil(decoded["eventID"])

        activity.notice = notice
        XCTAssertEqual(try ActivityLog.decoder.decode(ActivityEntry.self, from: ActivityLog.encoder.encode(activity)), activity)
        let malformed = Data(#"{"at":"2027-01-15T08:00:00Z","kind":"event","notice":"not a UUID","eventID":42}"#.utf8)
        let old = try ActivityLog.decoder.decode(ActivityEntry.self, from: malformed)
        XCTAssertNil(old.notice)
        XCTAssertNil(old.eventID)

        let encoder = JSONEncoder()
        let decoder = JSONDecoder()
        var snooze = SnoozedPopup(at: t0, events: [event])
        let oldSnooze = try encoder.encode(snooze)
        XCTAssertNil((try JSONSerialization.jsonObject(with: oldSnooze) as? [String: Any])?["notice"])
        XCTAssertEqual(try decoder.decode(SnoozedPopup.self, from: oldSnooze), snooze)
        snooze.notice = notice
        XCTAssertEqual(try decoder.decode(SnoozedPopup.self, from: encoder.encode(snooze)), snooze)
    }

    func testConcurrentCompactionKeepsEveryNewAppend() throws {
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: directory) }
        let url = directory.appendingPathComponent("activity.jsonl")
        let old = ActivityEntry(setting: "Fixture", what: "Old", by: "", at: t0.addingTimeInterval(-2 * 86_400))
        let fresh = (0..<150).map { ActivityEntry(setting: "Fixture", what: "New \($0)", by: "", at: t0) }
        let compacting = ActivityLog(url: url)
        ActivityLog.write(Array(repeating: old, count: 2200), appendingTo: url)

        DispatchQueue.concurrentPerform(iterations: 3) { worker in
            let writer = ActivityLog(url: url)
            for index in fresh.indices where index % 3 == worker {
                if worker == 0 { compacting.compact(days: 1, now: t0) }
                if worker == 1 {
                    ActivityLog.write([fresh[index]], appendingTo: url)
                } else {
                    writer.append([fresh[index]])
                }
            }
            writer.flush()
        }
        compacting.flush()
        let stored = ActivityLog.read(url)
        XCTAssertEqual(stored.count, fresh.count)
        XCTAssertEqual(Set(stored.map(\.what)), Set(fresh.map(\.what)))
        let attributes = try FileManager.default.attributesOfItem(atPath: url.path + ".lock")
        XCTAssertEqual(attributes[.posixPermissions] as? Int, 0o600)
    }

    func testLockTimeoutAllowsAppendAndSkipsRewrite() throws {
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: directory) }
        let url = directory.appendingPathComponent("activity.jsonl")
        let old = ActivityEntry(setting: "Fixture", what: "Old", by: "", at: t0.addingTimeInterval(-2 * 86_400))
        let fresh = ActivityEntry(setting: "Fixture", what: "New", by: "", at: t0)
        ActivityLog.write([old], appendingTo: url)

        let fd = open(url.path + ".lock", O_RDWR | O_CLOEXEC)
        _ = try XCTUnwrap(fd >= 0 ? fd : nil, "Could not open the fixture's lock")
        defer { close(fd) }
        XCTAssertEqual(flock(fd, LOCK_EX | LOCK_NB), 0)
        let compactor = ActivityLog(url: url)
        let writer = ActivityLog(url: url)
        compactor.compact(days: 1, now: t0)
        writer.append([fresh])
        compactor.flush()
        writer.flush()
        XCTAssertEqual(ActivityLog.read(url), [old, fresh])
    }
}
