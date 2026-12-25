import XCTest
@testable import PullPingCore

final class SettingsTests: XCTestCase {
    func testDefaultsAndStyles() throws {
        let settings = AppSettings()
        XCTAssertEqual([settings.pollIntervalMinutes, settings.retentionDays, settings.reminderMinutes, settings.autoHideSeconds], [3, 3, 60, 8])
        XCTAssertEqual(settings.style(for: .ciFailed, mine: true), .alert)
        XCTAssertEqual(settings.style(for: .comment, mine: true), .banner)
        XCTAssertEqual(settings.style(for: .mentioned, mine: false), .alert)
        XCTAssertEqual(settings.style(for: .reviewApproved, mine: false), .banner)
        XCTAssertEqual(settings.style(for: .ciPassed, mine: false), .off)
        XCTAssertEqual(settings.style(for: .reviewReminder, mine: false), .alert)  // follows reviewRequested

        var changed = settings
        changed.otherStyles[.reviewRequested] = .banner
        let data = try JSONEncoder().encode(changed)
        XCTAssertTrue(String(decoding: data, as: UTF8.self).contains(#""reviewRequested":"banner""#))  // keyed object, not a pair array
        let decoded = try JSONDecoder().decode(AppSettings.self, from: data)
        XCTAssertEqual(decoded, changed)
        XCTAssertEqual(decoded.style(for: .reviewReminder, mine: false), .banner)
    }

    /// Every field survives a round trip: catches a key missing from the hand-written `init(from:)`.
    func testEveryFieldRoundTrips() throws {
        var settings = AppSettings()
        settings.pollIntervalMinutes = 10
        settings.retentionDays = 7
        settings.reminderMinutes = 15
        settings.autoHideSeconds = 20
        settings.playSound = false
        settings.notificationsEnabled = false
        settings.showMenuBarIcon = false
        settings.styles[.comment] = .off
        settings.otherStyles[.merged] = .alert
        settings.inboxLayout = .perAccount
        settings.badgeMode = .off
        settings.pausedUntil = t0
        settings.ntfyServer = "https://ntfy.example.com"
        settings.ntfyTopic = "team-prs"
        settings.phoneMine = [.ciFailed, .merged]
        settings.phoneOthers = [.reviewRequested]
        settings.needStyles[.teamToReview] = .off
        settings.badgeReasons = [.toReview, .reminder]
        settings.markReadSeconds = -1
        settings.singleKeyShortcuts = false
        settings.menuBarDot = false
        settings.alertStyles[.note] = .capsule
        settings.groupRows = .alwaysExpanded
        settings.ignoreBots = true
        XCTAssertEqual(try JSONDecoder().decode(AppSettings.self, from: JSONEncoder().encode(settings)), settings)
    }

    func testIgnoreBotsDefaultsOff() throws {
        XCTAssertFalse(try JSONDecoder().decode(AppSettings.self, from: Data("{}".utf8)).ignoreBots)
    }

    /// Nobody chose: the Island for every case.
    func testAlertStyleLadder() {
        let settings = AppSettings()
        XCTAssertTrue(settings.alertStyles.isEmpty)
        for c in PopupCase.allCases { XCTAssertEqual(settings.alertStyle(for: c), .island, c.rawValue) }
    }

    /// Unknown cases and styles drop to the default; a wrong type never throws (that would reset every setting).
    func testAlertStylesLenientDecode() throws {
        func decode(_ json: String) throws -> AppSettings { try JSONDecoder().decode(AppSettings.self, from: Data(json.utf8)) }
        let s = try decode(#"{"alertStyles":{"review":"island","fix":"classic","bogus":"capsule","ready":"digest"}}"#)
        XCTAssertEqual(s.alertStyle(for: .review), .island)
        XCTAssertEqual(s.alertStyle(for: .fix), .island)
        XCTAssertEqual(s.alertStyle(for: .ready), .island, "Digest is never a per-case style")
        XCTAssertEqual(s.alertStyles.count, 1)
        XCTAssertEqual(s.groupRows, .clickToExpand, "saved before the group block: Click to expand")
        for json in [#"{"alertStyles":"island","pollIntervalMinutes":10}"#, #"{"alertStyles":{"review":3},"pollIntervalMinutes":10}"#] {
            let t = try decode(json)
            XCTAssertEqual(t.alertStyle(for: .review), .island, json)
            XCTAssertEqual(t.pollIntervalMinutes, 10, json)
        }
    }

    /// 0.10.0: the Group bursts switch is gone (two or more is always a group) and the "N more" summary's style with it; both
    /// are dropped silently, and a bad Updates-in-a-group value keeps the default.
    func testGroupBurstsMigrates() throws {
        let old = try JSONDecoder().decode(AppSettings.self, from: Data(#"{"groupBursts":false,"alertStyles":{"more":"capsule","fix":"island"},"pollIntervalMinutes":10}"#.utf8))
        XCTAssertEqual(old.groupRows, .clickToExpand)
        XCTAssertEqual(old.alertStyles, [.fix: .island])
        XCTAssertEqual(old.pollIntervalMinutes, 10)
        let saved = String(decoding: try JSONEncoder().encode(old), as: UTF8.self)
        XCTAssertFalse(saved.contains("groupBursts"), saved)
        XCTAssertTrue(saved.contains(#""groupRows":"clickToExpand""#), saved)
        let bad = try JSONDecoder().decode(AppSettings.self, from: Data(#"{"groupRows":"sideways","pollIntervalMinutes":10}"#.utf8))
        XCTAssertEqual(bad.groupRows, .clickToExpand)
        XCTAssertEqual(bad.pollIntervalMinutes, 10)
    }

    func testAlertStylesEncodeAsObject() throws {
        var settings = AppSettings()
        settings.alertStyles = [.comments: .hairline]
        let json = String(decoding: try JSONEncoder().encode(settings), as: UTF8.self)
        XCTAssertTrue(json.contains(#""alertStyles":{"comments":"hairline"}"#), json)
        XCTAssertEqual(try JSONDecoder().decode(AppSettings.self, from: Data(json.utf8)), settings)
    }

    func testPopupCaseOfReason() {
        let expected: [NeedReason: PopupCase] = [
            .toReview: .review, .reReview: .review, .teamToReview: .review, .changesRequested: .fix, .ciFailed: .fix, .conflicts: .fix,
            .mentioned: .direct, .assigned: .direct, .toTriage: .direct, .reminder: .direct, .readyToMerge: .ready, .newComments: .comments,
            .waitingReply: .update, .update: .update,
        ]
        for reason in NeedReason.allCases { XCTAssertEqual(PopupCase.of(reason), expected[reason], reason.rawValue) }
        XCTAssertEqual(PopupCase.of(nil), .update)
    }

    func testNeedStyles() throws {
        let settings = AppSettings()
        XCTAssertEqual(NeedReason.allCases.map(settings.needStyle),
                       [.alert, .alert, .alert, .alert, .banner, .alert, .alert, .alert, .alert, .banner, .banner, .banner, .off, .banner])  // NeedReason order; waitingReply never alerts
        XCTAssertEqual(AppSettings.needStyles(mine: AppSettings.defaultStyles, others: AppSettings.defaultOtherStyles),
                       AppSettings.defaultNeedStyles, "an untouched 0.6 setup gets exactly the new defaults")
        let data = try JSONEncoder().encode(settings)
        XCTAssertTrue(String(decoding: data, as: UTF8.self).contains(#""to re-review":"alert""#))  // keyed object
    }

    /// Before 0.7.0 panels were styled per kind: each reason takes the stronger style of its kinds, Off stays Off.
    func testNeedStylesMigrateFromKindStyles() throws {
        let json = #"""
        { "styles": { "reviewChangesRequested": "banner", "ciFailed": "off", "comment": "alert", "reviewApproved": "off", "ciPassed": "off" },
          "otherStyles": { "reviewRequested": "off", "mentioned": "banner", "assigned": "off" },
          "badgeReasons": ["to review", "CI failed"], "trackIssues": true }
        """#
        let s = try JSONDecoder().decode(AppSettings.self, from: Data(json.utf8))
        XCTAssertEqual(s.needStyles, [.toReview: .off, .reReview: .off, .teamToReview: .off, .changesRequested: .banner, .ciFailed: .off,
                                      .conflicts: .banner, .mentioned: .banner, .assigned: .banner, .newComments: .alert, .readyToMerge: .off,
                                      .reminder: .alert, .toTriage: .alert, .update: .banner])
        XCTAssertEqual(s.badgeReasons, [.toReview, .ciFailed, .reReview, .conflicts, .reminder, .toTriage, .waitingReply])  // new reasons start counted
        // New comments fire on my pull requests only: others' comment style doesn't turn it back on.
        XCTAssertEqual(AppSettings.needStyles(mine: [.comment: .off, .reviewCommented: .off], others: [.comment: .alert])[.newComments], .off)
        XCTAssertEqual(AppSettings.needStyles(mine: [.comment: .off, .reviewCommented: .alert], others: [:])[.newComments], .alert)
        var later = s
        later.badgeReasons.remove(.reReview)
        later.needStyles[.toReview] = .alert
        let again = try JSONDecoder().decode(AppSettings.self, from: JSONEncoder().encode(later))
        XCTAssertEqual(again.badgeReasons, [.toReview, .ciFailed, .conflicts, .reminder, .toTriage, .waitingReply], "migrates once")
        XCTAssertEqual(again.needStyle(.toReview), .alert)
        XCTAssertEqual(again.needStyle(.reReview), .off)
    }

    /// Issues in my repositories: on by default, no other repositories; files saved before it (0.6.1, 0.7.0 dev) take the
    /// defaults and start counting `toTriage`, which alerts; an unticked `toTriage` stays unticked.
    func testWatchedIssuesDefaults() throws {
        XCTAssertTrue(AppSettings().watchOwnedIssues)
        XCTAssertEqual(AppSettings().watchedIssueRepos, [])
        XCTAssertEqual(AppSettings().needStyle(.toTriage), .alert)
        let blobs = [fixture("v061-settings"), Data(#"{ "needStyles": { "to review": "banner" }, "badgeReasons": ["to review"], "trackIssues": true }"#.utf8)]
        for old in try blobs.map({ try JSONDecoder().decode(AppSettings.self, from: $0) }) {
            XCTAssertTrue(old.watchOwnedIssues)
            XCTAssertEqual(old.watchedIssueRepos, [])
            XCTAssertTrue(old.badgeReasons.contains(.toTriage))
            XCTAssertEqual(old.needStyle(.toTriage), .alert)
        }
        var mine = AppSettings()
        mine.badgeReasons.remove(.toTriage)
        (mine.watchOwnedIssues, mine.watchedIssueRepos) = (false, ["octo-org/*"])
        let again = try JSONDecoder().decode(AppSettings.self, from: JSONEncoder().encode(mine))
        XCTAssertEqual(again, mine)
        XCTAssertFalse(again.badgeReasons.contains(.toTriage))
    }

    /// Saved before the menu-bar dot: it starts on.
    func testMenuBarDotDefaultsOn() throws {
        XCTAssertTrue(AppSettings().menuBarDot)
        XCTAssertTrue(try JSONDecoder().decode(AppSettings.self, from: Data(#"{ "badgeMode": "needsMe" }"#.utf8)).menuBarDot)
    }

    /// Mark as read when selected and single-key shortcuts: defaults, and files saved before them take the defaults; a
    /// reminder I set always counts and always alerts.
    func testTriageDefaults() throws {
        let fresh = AppSettings()
        XCTAssertEqual(fresh.markReadSeconds, 0)
        XCTAssertTrue(fresh.singleKeyShortcuts)
        XCTAssertEqual(AppSettings.markReadOptions, [0, 1, 2, 5, -1])
        let old = try JSONDecoder().decode(AppSettings.self, from: fixture("v061-settings"))
        XCTAssertEqual(old.markReadSeconds, 0)
        XCTAssertTrue(old.singleKeyShortcuts)
        XCTAssertTrue(old.badgeReasons.contains(.reminder))
        XCTAssertEqual(old.needStyle(.reminder), .alert)
        // A 0.7.0 dev build's file: needStyles without the key, badgeReasons without the reason.
        let dev = try JSONDecoder().decode(AppSettings.self, from: Data(#"{ "needStyles": { "to review": "banner" }, "badgeReasons": ["to review"], "trackIssues": true }"#.utf8))
        XCTAssertEqual(dev.badgeReasons, [.toReview, .reminder, .toTriage, .waitingReply])
        XCTAssertEqual(dev.needStyle(.reminder), .alert)
        var never = fresh
        never.markReadSeconds = -1
        XCTAssertEqual(try JSONDecoder().decode(AppSettings.self, from: JSONEncoder().encode(never)).markReadSeconds, -1)
    }
}
