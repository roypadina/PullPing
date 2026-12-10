import Foundation
import PullPingCore

/// Generic sample data for `PULLPING_DEMO=1` and the README screenshots. Memory only: never saved.
@MainActor
enum Fixtures {
    static let personal = Account(id: UUID(uuidString: "00000000-0000-0000-0000-000000000001")!, login: "dana", label: "Personal")
    static let work = Account(id: UUID(uuidString: "00000000-0000-0000-0000-000000000002")!, login: "dana-work", label: "Work")

    static func sampleStore(now: Date = Date()) -> Store {
        var settings = AppSettings()
        settings.excludedIssueRepos = ["octo-org/legacy"]
        let store = Store(state: StateStore(url: nil), accounts: [personal, work], settings: settings, persist: false)
        store.setTracked { state in
            for pr in samplePRs(now: now) { state.prs[pr.id] = pr }
            state.mutedRepos = ["octo-org/playground"]  // for Settings → Repositories; PR_6 is its only item, so the lists stay full
            state.lastPollAt = [personal.id: now.addingTimeInterval(-120), work.id: now.addingTimeInterval(-120)]
            state.baselinedAccounts = [personal.id, work.id]
        }
        store.statuses = [personal.id: .ok, work.id: .ok]
        store.record(sampleActivity(store, now: now))
        store.activitySeenAt = now.addingTimeInterval(-20 * 60)  // the last few entries are New
        return store
    }

    /// Main window › Activity: notified events, phone, activity-only and muted ones, a run, a launch, one pull request no longer tracked.
    private static func sampleActivity(_ store: Store, now: Date) -> [ActivityEntry] {
        func ago(_ minutes: Double) -> Date { now.addingTimeInterval(-minutes * 60) }
        func login(_ pr: TrackedPR) -> String { store.account(pr.accountID)?.login ?? "" }
        func shown(_ minutes: Double, _ prID: String, _ eventID: String, _ panel: ActivityEntry.Panel, quiet: ActivityEntry.Quiet? = nil,
                   phone: Bool = false) -> ActivityEntry? {
            guard let pr = store.tracked.prs[prID], let event = pr.events.first(where: { $0.id == eventID }) else { return nil }
            return ActivityEntry(event: event, pr: pr, account: login(pr), panel: panel, quiet: quiet, phone: phone, at: ago(minutes))
        }
        func ran(_ minutes: Double, _ prID: String, _ automation: Automation, event: EventKind) -> ActivityEntry? {
            store.tracked.prs[prID].map { ActivityEntry(run: automation, pr: $0, account: login($0), event: event, error: nil, at: ago(minutes)) }
        }
        var gone = TrackedPR(id: "PR_GONE", accountID: personal.id, firstTrackedAt: now)
        gone.repo = "octo-org/widgets"
        gone.number = 101
        gone.title = "Drop the old config format"
        gone.url = URL(string: "https://github.com/octo-org/widgets/pull/101")!
        let merged = PREvent(id: "E0", prID: gone.id, kind: .merged, actor: "alice", at: ago(1560), summary: "", url: nil, isOwn: false)
        let fixCI = Automation(name: "Fix failing CI", kinds: [.ciFailed], workingDirectory: "{worktree_dir}")
        let entries = [ActivityEntry(event: merged, pr: gone, account: personal.login, panel: .notShown, quiet: .activityOnly, phone: true, at: ago(1560)),
                       shown(1500, "PR_7", "E10", .notShown, quiet: .own), shown(240, "PR_1", "E1", .notShown, quiet: .own),
                       shown(180, "PR_5", "E8", .notShown, quiet: .activityOnly), ran(170, "PR_5", Automation.defaultHandler(), event: .comment),
                       shown(90, "PR_1", "E2", .banner), shown(40, "PR_2", "E4", .alert, phone: true),
                       shown(30, "I_1", "E12", .notShown, quiet: .activityOnly), shown(25, "PR_9", "E19", .alert),
                       shown(12, "PR_6", "E9", .notShown, quiet: .muted), shown(8, "PR_15", "E25", .alert),
                       shown(5, "PR_1", "E3", .banner), shown(3, "I_1", "E13", .banner), shown(2, "PR_2", "E5", .alert, phone: true),
                       ran(1.5, "PR_2", fixCI, event: .ciFailed), shown(1, "PR_3", "E6", .alert, phone: true)]
        return entries.compactMap { $0 }
    }

    /// One banner (approved, mine), one alert (CI failed, mine), one review request (someone else's).
    static func demoEvents(_ store: Store) -> [PREvent] {
        ["PR_1", "PR_2", "PR_3"].compactMap { store.tracked.prs[$0]?.events.last }
    }

    private static func samplePRs(now: Date) -> [TrackedPR] {
        func ago(_ minutes: Double) -> Date { now.addingTimeInterval(-minutes * 60) }
        func pr(_ id: String, _ account: Account, _ repo: String, _ number: Int, _ title: String, author: String,
                roles: Set<Role>, edit: (inout TrackedPR) -> Void) -> TrackedPR {
            var pr = TrackedPR(id: id, accountID: account.id, firstTrackedAt: ago(3000))
            pr.repo = repo
            pr.number = number
            pr.title = title
            pr.url = URL(string: "https://github.com/\(repo)/pull/\(number)")!
            pr.authorLogin = author
            pr.roles = roles
            pr.mergeState = "CLEAN"
            pr.lastReadAt = ago(600)
            edit(&pr)
            pr.updatedAt = pr.events.last?.at ?? ago(900)
            return pr
        }
        func event(_ id: String, _ prID: String, _ kind: EventKind, _ actor: String, _ minutes: Double, _ summary: String, own: Bool = false) -> PREvent {
            PREvent(id: id, prID: prID, kind: kind, actor: actor, at: ago(minutes), summary: summary, url: nil, isOwn: own)
        }
        return [
            pr("PR_1", personal, "octo-org/widgets", 123, "Add retry with backoff to the sync worker", author: "dana", roles: [.author]) {
                $0.reviewDecision = "APPROVED"
                $0.ci = .success
                $0.checks = [CheckSummary(name: "build", state: .success, url: nil), CheckSummary(name: "test (macos-14)", state: .success, url: nil)]
                $0.reviewers = [ReviewSummary(login: "alice", state: "APPROVED", submittedAt: ago(5), requested: false),
                                ReviewSummary(login: "bob", state: "COMMENTED", submittedAt: ago(90), requested: false)]
                $0.events = [event("E1", "PR_1", .newCommits, "dana", 240, "", own: true),
                             event("E2", "PR_1", .reviewCommented, "bob", 90, "left 2 comments"),
                             event("E3", "PR_1", .reviewApproved, "alice", 5, "Looks good, thanks for the tests.")]
            },
            pr("PR_2", personal, "octo-org/widgets", 128, "Fix flaky date parsing test on time zone change", author: "dana", roles: [.author]) {
                $0.reviewDecision = "CHANGES_REQUESTED"
                $0.ci = .failure
                $0.mergeState = "BLOCKED"
                $0.checks = [CheckSummary(name: "build", state: .success, url: nil), CheckSummary(name: "test (macos-14)", state: .failure, url: nil)]
                $0.reviewers = [ReviewSummary(login: "carol", state: "CHANGES_REQUESTED", submittedAt: ago(40), requested: false)]
                $0.events = [event("E4", "PR_2", .reviewChangesRequested, "carol", 40, "Please cover the DST edge case too."),
                             event("E5", "PR_2", .ciFailed, "CI", 2, "test (macos-14) failed")]
            },
            pr("PR_3", work, "octo-org/gadgets", 57, "Bump build tools to 2.4", author: "carol", roles: [.reviewRequested]) {
                $0.reviewDecision = "REVIEW_REQUIRED"
                $0.ci = .pending
                $0.mergeState = "BLOCKED"
                $0.checks = [CheckSummary(name: "build", state: .pending, url: nil)]
                $0.reviewers = [ReviewSummary(login: "dana-work", state: "", submittedAt: nil, requested: true)]
                $0.requestedTeams = ["platform"]
                $0.events = [event("E6", "PR_3", .reviewRequested, "carol", 1, "")]
            },
            pr("PR_4", personal, "octo-org/widgets", 131, "New settings layout", author: "dana", roles: [.author]) {
                $0.isDraft = true
                $0.ci = .pending
                $0.mergeState = "DRAFT"
                $0.events = [event("E7", "PR_4", .convertedToDraft, "dana", 300, "", own: true)]
            },
            pr("PR_5", work, "octo-org/docs", 12, "Clarify the install steps", author: "bob", roles: [.commenter]) {
                $0.reviewDecision = "REVIEW_REQUIRED"
                $0.ci = .success
                $0.events = [event("E8", "PR_5", .comment, "bob", 180, "Moved the Homebrew section up.")]
            },
            pr("PR_6", work, "octo-org/playground", 49, "Cache parsed manifests between runs", author: "alice", roles: [.commenter]) {
                $0.muted = true
                $0.mutedByRepo = true
                $0.ci = .success
                $0.events = [event("E9", "PR_6", .comment, "alice", 700, "Rebased on main.")]
            },
            pr("PR_7", personal, "octo-org/widgets", 119, "Remove the legacy cache", author: "dana", roles: [.author]) {
                $0.state = .merged
                $0.closedAt = ago(1500)
                $0.reviewDecision = "APPROVED"
                $0.ci = .success
                $0.events = [event("E10", "PR_7", .merged, "dana", 1500, "", own: true)]
            },
            pr("PR_8", work, "octo-org/docs", 15, "Fix typos in the FAQ", author: "erin", roles: [.reviewer]) {  // reviewed, nothing unread
                $0.reviewDecision = "APPROVED"
                $0.ci = .success
                $0.headOID = "f00d001"
                $0.myReview = MyReview(state: "APPROVED", commitOID: "f00d001", submittedAt: ago(400))
                $0.reviewers = [ReviewSummary(login: "dana-work", state: "APPROVED", submittedAt: ago(400), requested: false, commitOID: "f00d001")]
                $0.events = [event("E11", "PR_8", .reviewApproved, "dana-work", 400, "", own: true)]
            },
            // One per remaining bucket: re-review after pushes, waiting on reviewers, on CI, on auto-merge, a team request, changes
            // I requested, an unread mention, an issue assigned to me, a hidden one.
            pr("PR_9", personal, "octo-org/widgets", 125, "Stream large uploads in chunks", author: "alice", roles: [.reviewer]) {
                $0.reviewDecision = "CHANGES_REQUESTED"
                $0.ci = .success
                $0.headOID = "c0ffee2"
                $0.myReview = MyReview(state: "CHANGES_REQUESTED", commitOID: "c0ffee1", submittedAt: ago(1400))
                $0.reviewers = [ReviewSummary(login: "dana", state: "CHANGES_REQUESTED", submittedAt: ago(1400), requested: false, commitOID: "c0ffee1")]
                $0.events = [event("E17", "PR_9", .reviewChangesRequested, "dana", 1400, "The retry loop never gives up.", own: true),
                             event("E18", "PR_9", .newCommits, "alice", 300, "pushed c0ffee0"),
                             event("E19", "PR_9", .newCommits, "alice", 25, "pushed c0ffee2")]
            },
            pr("PR_10", personal, "octo-org/widgets", 130, "Show sync progress in the menu", author: "dana", roles: [.author]) {
                $0.reviewDecision = "REVIEW_REQUIRED"
                $0.ci = .success
                $0.mergeState = "BLOCKED"
                $0.reviewers = [ReviewSummary(login: "alice", state: "", submittedAt: nil, requested: true),
                                ReviewSummary(login: "bob", state: "", submittedAt: nil, requested: true)]
                $0.events = [event("E20", "PR_10", .newCommits, "dana", 2800, "", own: true)]
            },
            pr("PR_11", work, "octo-org/gadgets", 63, "Retry flaky uploads once", author: "dana-work", roles: [.author]) {
                $0.reviewDecision = "APPROVED"
                $0.ci = .pending
                $0.mergeState = "BLOCKED"
                $0.reviewers = [ReviewSummary(login: "carol", state: "APPROVED", submittedAt: ago(120), requested: false)]
                $0.events = [event("E21", "PR_11", .reviewApproved, "carol", 120, "")]
                $0.lastReadAt = ago(60)
            },
            pr("PR_12", personal, "octo-org/widgets", 127, "Bump dependencies", author: "dana", roles: [.author]) {
                $0.reviewDecision = "APPROVED"
                $0.ci = .pending
                $0.autoMerge = true
                $0.events = [event("E22", "PR_12", .reviewApproved, "bob", 1000, "")]
            },
            pr("PR_13", work, "octo-org/docs", 18, "Rewrite the billing page copy", author: "erin", roles: [.teamReviewRequested]) {
                $0.reviewDecision = "REVIEW_REQUIRED"
                $0.ci = .success
                $0.requestedTeams = ["docs-team"]
                $0.events = [event("E23", "PR_13", .reviewRequested, "erin", 700, "via team docs-team")]
            },
            pr("PR_14", personal, "octo-org/widgets", 121, "Add search filters", author: "bob", roles: [.reviewer]) {
                $0.reviewDecision = "CHANGES_REQUESTED"
                $0.ci = .success
                $0.headOID = "beef001"
                $0.myReview = MyReview(state: "CHANGES_REQUESTED", commitOID: "beef001", submittedAt: ago(2000))
                $0.reviewers = [ReviewSummary(login: "dana", state: "CHANGES_REQUESTED", submittedAt: ago(2000), requested: false, commitOID: "beef001")]
                $0.events = [event("E24", "PR_14", .reviewChangesRequested, "dana", 2000, "", own: true)]
            },
            pr("PR_15", work, "octo-org/gadgets", 52, "Plan the 3.0 release", author: "carol", roles: [.commenter, .mentioned]) {
                $0.ci = .success
                $0.events = [event("E25", "PR_15", .mentioned, "carol", 8, "@dana-work can you check the migration notes?")]
            },
            pr("PR_16", personal, "octo-org/widgets", 110, "Experiment: new icon set", author: "erin", roles: [.commenter]) {
                $0.hidden = true
                $0.events = [event("E26", "PR_16", .comment, "erin", 2500, "Parking this for now.")]
            },
            // Issues: mine with an unread comment (needs me), one assigned and completed, one closed as not planned.
            pr("I_1", personal, "octo-org/widgets", 134, "Crash when the sync folder is renamed", author: "dana", roles: [.author]) {
                $0.isIssue = true
                $0.url = URL(string: "https://github.com/octo-org/widgets/issues/134")!
                $0.mergeState = ""
                $0.events = [event("E12", "I_1", .labeled, "alice", 30, "added bug"),
                             event("E13", "I_1", .comment, "erin", 3, "Same here on macOS 14.6, logs attached.")]
            },
            pr("I_2", work, "octo-org/gadgets", 61, "Upload stalls on slow networks", author: "carol", roles: [.assigned]) {
                $0.isIssue = true
                $0.url = URL(string: "https://github.com/octo-org/gadgets/issues/61")!
                $0.mergeState = ""
                $0.state = .closed
                $0.stateReason = "COMPLETED"
                $0.closedAt = ago(240)
                $0.events = [event("E14", "I_2", .assigned, "carol", 2000, ""),
                             event("E15", "I_2", .closed, "carol", 240, "as completed")]
            },
            pr("I_4", work, "octo-org/gadgets", 66, "Document the retry settings", author: "carol", roles: [.assigned]) {
                $0.isIssue = true
                $0.url = URL(string: "https://github.com/octo-org/gadgets/issues/66")!
                $0.mergeState = ""
                $0.events = [event("E27", "I_4", .assigned, "carol", 1200, "")]
            },
            // Issues in a watched repository: a new one to triage, one already read.
            pr("I_5", personal, "octo-org/widgets", 140, "Crash when the list is empty", author: "dave", roles: []) {
                $0.isIssue = true
                $0.watched = true
                $0.url = URL(string: "https://github.com/octo-org/widgets/issues/140")!
                $0.mergeState = ""
                $0.events = [event("E28", "I_5", .issueOpened, "dave", 6, "The app crashes on launch when the widget list is empty.")]
            },
            pr("I_6", personal, "octo-org/widgets", 128, "Support custom date formats", author: "dave", roles: []) {
                $0.isIssue = true
                $0.watched = true
                $0.url = URL(string: "https://github.com/octo-org/widgets/issues/128")!
                $0.mergeState = ""
                $0.events = [event("E29", "I_6", .issueOpened, "dave", 2600, "Dates always use the system format.")]
            },
            pr("I_3", work, "octo-org/docs", 20, "Add a dark mode screenshot to the README", author: "erin", roles: [.commenter]) {
                $0.isIssue = true
                $0.url = URL(string: "https://github.com/octo-org/docs/issues/20")!
                $0.mergeState = ""
                $0.state = .closed
                $0.stateReason = "NOT_PLANNED"
                $0.closedAt = ago(900)
                $0.events = [event("E16", "I_3", .closed, "bob", 900, "as not planned")]
            },
        ]
    }
}

extension PanelModel {
    /// A made-up burst for the group block's Preview, the Guide's pictures and the review renders: `count` items (≤ 6), newest first.
    static func sampleDigest(_ count: Int = 6, now: Date = Date()) -> PanelModel {
        let items: [(PopupCase, String, Int, String, Double)] = [
            (.review, "acme/api", 214, "Add rate limits to the export endpoint", 0),
            (.fix, "acme/web", 88, "Cache the avatar images", 1),
            (.direct, "acme/cli", 131, "Retry uploads on timeout", 4),
            (.ready, "acme/docs", 57, "Explain the new rate limits", 9),
            (.update, "acme/web", 92, "Lock the session on sleep", 15),
            (.comments, "acme/api", 40, "Log slow queries", 22)]
        let digest = PanelModel(pr: TrackedPR(id: NotificationPanels.digestID, accountID: Fixtures.personal.id, firstTrackedAt: now),
                                events: [], alert: true, account: nil)
        digest.style = .digest
        digest.rows = items.prefix(count).map { c, repo, number, title, minutes in
            let row = sample(c, id: "SAMPLE-\(number)")
            (row.pr.repo, row.pr.number, row.pr.title) = (repo, number, title)
            row.events = row.events.map { var event = $0; event.at = now.addingTimeInterval(-minutes * 60); return event }
            return row
        }
        return digest
    }

    /// A made-up notification of each case for Settings › Pop-ups' Preview, the Guide's pictures and the review renders. Fixed,
    /// public-clean data; never saved, its buttons do nothing.
    static func sample(_ c: PopupCase, id: String = "SAMPLE") -> PanelModel {
        let now = Date(timeIntervalSince1970: 1_796_000_000)
        var pr = TrackedPR(id: id, accountID: Fixtures.personal.id, firstTrackedAt: now)
        pr.repo = "acme/api"
        pr.number = 214
        pr.title = "Add rate limits to the export endpoint"
        pr.url = URL(string: "https://example.com/acme/api/pull/214")!
        pr.authorLogin = "dana"
        pr.roles = [.author]
        pr.mergeState = "CLEAN"
        func event(_ kind: EventKind, _ actor: String, _ summary: String = "") -> [PREvent] {
            [PREvent(id: "SAMPLE-\(c.rawValue)", prID: pr.id, kind: kind, actor: actor, at: now, summary: summary, url: nil, isOwn: false)]
        }
        var events: [PREvent] = []
        var actions: [PanelAction] = []
        switch c {
        case .review:
            (pr.authorLogin, pr.roles) = ("riley", [.reviewRequested])
            events = event(.reviewRequested, "riley")
        case .fix:
            pr.reviewDecision = "CHANGES_REQUESTED"
            events = event(.reviewChangesRequested, "sam", "Handle the expired session case too.")
        case .direct:
            (pr.authorLogin, pr.roles) = ("riley", [.commenter])
            events = event(.mentioned, "jordan", "Can you check the retry limit here?")
        case .ready:
            (pr.reviewDecision, pr.ci) = ("APPROVED", .success)
            events = event(.reviewApproved, "jordan", "Looks good.")
        case .comments:
            events = event(.comment, "sam", "One nit on the error message.")
        case .update:
            pr.ci = .success
            events = event(.ciPassed, "CI")
            actions = [PanelAction(id: UUID(), title: "Run Deploy Preview") {}]
        case .note:
            break
        }
        let model = PanelModel(pr: pr, events: events, alert: true, account: "@dana", actions: actions)
        if c == .note {
            model.note = ("Example message", "PullPing's own messages look like this, for example when an automation changed.")
            model.actions = [PanelAction(id: UUID(), title: "Notification Settings") {}]
        }
        return model
    }
}
