import AppKit
import PadinaDesignSystem
import PullPingCore
import SwiftUI

/// The app's side of the guide kit (GuideState.swift + GuideWindow.swift are vendored and identical everywhere): the
/// adapter, the pages and their pictures. A change users can see updates this file in the same change: a `news` page
/// stamped NEXT (or, for a feature that has one, an updated stamp of NEXT plus a changed line), every `tour` page
/// that describes it, and the CHANGELOG.
@MainActor
enum GuideApp {
    static let name = "PullPing"
    /// The shared look with the app's accent: the guide window's colours.
    static let theme = Theme.look
    /// The app's site page, else its GitHub releases.
    static let releaseNotes = URL(string: "https://apps.roypadina.synology.me/apps/pullping/")!
    /// Marketing version (CFBundleShortVersionString).
    static var version: String { AppVersion.current }
    /// Other windows the guide waits for: Welcome, the Ko-fi card, the menu-bar panel, a sheet (Remind Me, Add Account…).
    /// Notification panels don't count: an alert stays until you act on it and would hold the guide back.
    static var isBusy: Bool {
        WelcomeWindow.isShowing || SupportPrompt.shared.showing || SupportPrompt.shared.feedbackShowing || StatusItem.shared.popoverShown
            || NSApp.windows.contains { $0.attachedSheet != nil }
    }
    /// Like every other PullPing window: Dock icon while open, brought to the front.
    static func present(_ window: NSWindow) {
        AccessoryWindows.shared.show(window)
    }

    /// A release with Added/Changed entries that deliberately gets no What's New page: set to that version.
    static let reviewedFor = "0.19.1"
    /// A release whose fixes nobody saw, so the `fixes` page stays: set to that version.
    static let fixesReviewedFor = "0.17.0"

    static let tour: [GuidePage] = [
        GuidePage(tour: "menu-bar", introduced: "0.8.0",
                  title: "PullPing lives in the menu bar",
                  text: "Click its icon to see what needs you: reviews to do and your pull requests to fix or merge. The number counts them. Right-click the icon for its menu, where PullPing Guide opens this guide again.",
                  picture: "The menu bar icon with 3 waiting, and its panel with a review request and a pull request to fix.", art: .menuBar),
        GuidePage(tour: "accounts", introduced: "0.8.0", updated: "0.18.0", changed: "Sign in with GitHub can be read-only.",
                  title: "Add your GitHub accounts",
                  text: "In Settings › Accounts, click Add Account… and choose Sign in with GitHub or Personal Access Token. Read-Only lets PullPing read but not post. Add a work account too and label each one. Tokens stay in your login keychain.",
                  picture: "Settings, Accounts: a personal and a work account, both connected, and the Add Account button.", art: .accounts),
        GuidePage(tour: "needs-me", introduced: "0.8.0", updated: "0.16.0", changed: "New: Dismiss takes an item off the list until something new happens on it.",
                  title: "Needs Me shows whose turn it is",
                  text: "Needs Me lists what waits on you: reviews asked of you, your pull requests to fix or merge, mentions, assignments, and issues waiting for your reply. A dot marks what you haven't opened. Dismiss takes one off until something new happens.",
                  picture: "Needs Me: a review request, a pull request with changes requested and one ready to merge.", art: .needsMe),
        GuidePage(tour: "notifications", introduced: "0.8.0", updated: "0.15.0", changed: "Updates tell you when someone else merges, closes or reopens your pull request or issue.",
                  title: "A notification means it needs you",
                  text: "A panel appears at the top right when something needs you and says what happened and what to do. Updates, such as someone merging your pull request, are banners. Settings › Notifications sets Off, Banner or Alert for each.",
                  picture: "A notification panel: a review request.", art: .notifications),
        GuidePage(tour: "pop-up-style", introduced: "0.9.0", updated: "0.20.0", changed: "Drag a pop-up to move it, even as more items join it.",
                  title: "Choose how notifications look",
                  text: "Drag a pop-up to move it. Two or more notifications share one card. Choose Island, Hairline or Capsule per case in Settings › Pop-ups.",
                  picture: "The default styles, each with the cases it covers, next to Settings › Pop-ups with a style and a Preview button per case and Updates in a group set to Click to expand.", art: .popupLadder),
        GuidePage(tour: "window", introduced: "0.8.0", updated: "NEXT", changed: "Activity › Notifications (⌘Y) says what became of every pop-up.",
                  title: "Every list in one window",
                  text: "Open Window at the bottom of the panel shows every list, for all accounts and each one. Watching can hold whole repositories (Settings › Repositories). Activity lists all PullPing saw, and Notifications (⌘Y) what became of each pop-up.",
                  picture: "The Pull Requests window: the sidebar's lists and two pull requests in Needs Me.", art: .window),
        GuidePage(tour: "remind-me", introduced: "0.8.0",
                  title: "Put a pull request off until later",
                  text: "Right-click a row and choose Remind Me: at that time it is new and in Needs Me again, with a notification. Snooze Notifications and Mute keep it quiet instead.",
                  picture: "A pull request's menu with Remind Me open: In 1 Hour, In 3 Hours, Tomorrow at 9:00 and Next Week at 9:00.", art: .remindMe),
        GuidePage(tour: "open-without-showing", introduced: "0.14.0",
                  title: "Open without showing",
                  text: "Automatic runs open their session without bringing its app forward. The eye button on a pop-up and Open Without Showing in the menus do the same for a click. Settings › Automations › Automatic runs can show it instead.",
                  picture: "A notification with Handle with Agent and, next to it, the eye button that opens the session without showing it.", art: .openWithoutShowing),
        GuidePage(tour: "agents", introduced: "0.8.0",
                  title: "Hand a pull request to your agent",
                  text: "Turn on Handle with Agent in Settings › Automations, and it appears on the panel's cards, the notifications you pick and the pull request's menu. A click starts Claude Code or Codex in a terminal, with the pull request in the prompt.",
                  picture: "The Handle with Agent switch, and a notification with a Handle with Agent button.", art: .agents)
    ]

    /// What's New pages, one per feature worth showing after an update. The adoption release starts with the
    /// standard page that points existing users at the tour.
    static let news: [GuidePage] = [
        GuidePage(news: "notification-history", introduced: "NEXT",
                  title: "See what became of every pop-up",
                  text: "Activity has a Notifications list (⌘Y): what was shown, snoozed or missed, and what you or your rules did with it. Click one for its story. Its buttons still work, so you can resume a session from a pop-up you dismissed.",
                  picture: "Activity's Notifications: a review request that closed by itself, open with its story and the buttons Resume Session, Open and Snooze.", art: .notices, guide: "window"),
        GuidePage(news: "copy-for-agent", introduced: "NEXT",
                  title: "Copy for Agent",
                  text: "Hand a pull request, issue or discussion to an agent session you already have open: this copies a short prompt, you paste it there. It is on the notifications, beside Handle with Agent and in the right-click menu, also with automations off.",
                  picture: "A review request notification with the Copy for Agent button beside Snooze and Dismiss.", art: .copyForAgent, guide: "agents"),
        GuidePage(news: "new-items", introduced: "0.19.0",
                  title: "See exactly what is new",
                  text: "The panel's header says how many items are new. Click it for exactly those, from every list, with Mark All as Read. News that is over, such as a review request on a merged pull request, is no longer new.",
                  picture: "The panel after a click on 2 new: Only what is new, with Mark All as Read and Show All, over two items.", art: .newItems, guide: "menu-bar"),
        GuidePage(news: "limits", introduced: "0.18.0",
                  title: "Set how often an agent runs",
                  text: "Settings › Automations › Limits has them all: runs per pull request, time between runs, failed starts and more. Settings › Rules gives a rule numbers of its own. With No limit, every matching event starts an agent.",
                  picture: "Settings, Automations, Limits: at most 10 runs per pull request, 10 minutes between runs, 3 failed starts before a rule stops.", art: .limits, guide: "agents"),
        GuidePage(news: "new-look", introduced: "0.15.0", updated: "0.16.0", changed: "Pull requests, issues and discussions each have their own tile.",
                  title: "What it is, and why it needs you",
                  text: "Each item's tile and first word say what it is: pull request, issue or discussion. The first pill, filled in its colour, says why it needs you: red to fix, yellow for your turn, green for ready.",
                  picture: "The menu bar icon with 3 waiting, and its panel with a review request and a pull request to fix.", art: .menuBar, guide: "menu-bar"),
        GuidePage(news: "dismiss", introduced: "0.16.0",
                  title: "Dismiss what you are done with",
                  text: "Dismiss takes an item out of Needs Me and the menu bar number until someone else does something new on it. It is on items and their notifications, with Undo, and on the key D in a list. It replaces Hide.",
                  picture: "A notification panel: a review request, with Open, Snooze and Dismiss.", art: .notifications, guide: "needs-me"),
        GuidePage(news: "watch-repositories", introduced: "0.16.0",
                  title: "Follow whole repositories",
                  text: "Settings › Repositories › Track Pull Requests lists every open one there, not only yours. Set a repository to Everything to hear what others do on them too. They stay out of Needs Me, and your rules leave them alone until you say so.",
                  picture: "Settings, Repositories: My Repositories set to New Items, and a repository set to Everything.", art: .repositories, guide: "window"),
        GuidePage(news: "discussions", introduced: "0.15.0",
                  title: "Discussions have a list of their own",
                  text: "Turn on Track Discussions in Settings › Repositories to follow the discussions in the repositories you watch. New ones are a banner; replies notify where you take part. Your agent can draft a reply, and only you post it.",
                  picture: "A notification: a reply to a discussion, with Open, Snooze and Dismiss.", art: .discussion, guide: "notifications"),
        GuidePage(news: "updates", introduced: "0.15.0",
                  title: "Know when someone merges or closes it",
                  text: "Someone else merging, closing or reopening your pull request or issue now shows a banner. Settings › Notifications › Updates picks the events, such as pushes and CI results, or turns them off.",
                  picture: "A notification: a pull request merged by someone else, with Nothing to do as its next step.", art: .merged, guide: "notifications"),
        GuidePage(news: "rule-delay", introduced: "0.15.0",
                  title: "A rule can wait before it starts",
                  text: "Wait before starting, in the rule editor, holds an automatic run for minutes, hours or up to 7 days. Then it starts only if the pull request still asks for it. Run Now and Cancel are on its pop-up and in its details.",
                  picture: "A review request whose pop-up says when its automation starts, with Run Now and Cancel.", art: .ruleDelay, guide: "agents"),
        GuidePage(news: "update-notices", introduced: "0.20.0",
                  title: "Update choices and movable pop-ups",
                  text: "Choose when to hear about updates in Settings. Drag a pop-up to move it, or use Snooze to bring it back later.",
                  picture: "A pull request pop-up with its actions.", art: .notifications, guide: "pop-up-style"),
        GuidePage(news: "fixes", introduced: "0.13.2", updated: "0.19.1", changed: "Lists the fixes in this update",
                  title: "Fixes in this update",
                  text: "A report or a request you typed but did not send is back when you open its window again, also after a quit, an update or a crash.",
                  picture: "A notification panel: a review request.", art: .notifications)
    ]
}

/// One picture per page; a What's New page adds its case here and its view in `GuidePicture`.
enum GuideArt: CaseIterable { case menuBar, accounts, needsMe, notifications, window, remindMe, agents, popupLadder, openWithoutShowing, newItems, discussion, merged, ruleDelay, repositories, limits, copyForAgent, notices }

/// One page's picture: PullPing's own rows and notification panels with made-up pull requests, or a drawn copy of a
/// menu, the sidebar or a form with the app's real labels. Never the user's accounts or pull requests, inert, fits 512 × 250.
struct GuidePicture: View {
    let art: GuideArt

    var body: some View {
        switch art {
        case .menuBar: menuBar
        case .accounts: accounts
        case .needsMe: needsMe
        case .notifications: notifications
        case .copyForAgent: panel(Self.widgetReview)
        case .window: window
        case .remindMe: remindMe
        case .agents: agents
        case .openWithoutShowing: panel(Self.review, actions: Self.handle)
        case .newItems: newItems
        case .discussion: panel(Self.question)
        case .merged: panel(Self.mergedByOther)
        case .ruleDelay: panel(Self.review, starts: (RunLine(phase: .waiting, text: "Starts at 14:30 · Review for me"), [
            PanelAction(id: Automation.handlerID, title: "Run Now", run: {}, symbol: "play.fill"), PanelAction(id: Automation.handlerID, title: "Cancel", run: {}),
        ]))
        case .repositories: repositories
        case .popupLadder: popupLadder
        case .limits: limits
        case .notices: NoticesPicture()
        }
    }

    // MARK: made-up data

    private static let now = Date()  // the pop-ups count their ages from the real clock
    private static let account = UUID(uuidString: "00000000-0000-4000-8000-0000000000a1")!

    private static func pr(_ id: String, _ repo: String, _ number: Int, _ title: String, author: String, roles: Set<Role>,
                           edit: (inout TrackedPR) -> Void) -> TrackedPR {
        var pr = TrackedPR(id: id, accountID: account, firstTrackedAt: now.addingTimeInterval(-86_400))
        pr.repo = repo
        pr.number = number
        pr.title = title
        pr.url = URL(string: "https://example.com/\(repo)/pull/\(number)")!
        pr.authorLogin = author
        pr.roles = roles
        pr.mergeState = "CLEAN"
        pr.ci = .success
        edit(&pr)
        pr.updatedAt = pr.events.last?.at ?? now
        return pr
    }

    private static func event(_ id: String, _ prID: String, _ kind: EventKind, _ actor: String, minutesAgo: Double,
                              _ summary: String = "") -> PREvent {
        PREvent(id: id, prID: prID, kind: kind, actor: actor, at: now.addingTimeInterval(-minutesAgo * 60), summary: summary,
                url: nil, isOwn: false)
    }

    /// Someone asks for your review: "Review requested by @riley".
    private static let review = pr("G1", "acme/api", 214, "Add rate limits to the export endpoint", author: "riley",
                                   roles: [.reviewRequested]) {
        $0.reviewers = [ReviewSummary(login: "alex", state: "", submittedAt: nil, requested: true)]
        $0.events = [event("G1a", "G1", .reviewRequested, "riley", minutesAgo: 25)]
    }

    /// Handle with Agent and its chevron.
    private static let handle = [PanelAction(id: Automation.handlerID, title: "Handle with Agent", run: {}, quiet: {}),
                                 PanelAction(id: Automation.handlerMenuActionID, title: "More agent options", run: {}, menu: { NSMenu() })]

    private static let widgetReview = pr("G12", "octo-org/widgets", 12, "Keep widgets from falling off", author: "riley",
                                         roles: [.reviewRequested]) {
        $0.events = [event("G12a", "G12", .reviewRequested, "riley", minutesAgo: 2)]
    }

    /// Yours, with changes requested: "Changes requested by @sam".
    private static let fix = pr("G2", "acme/web-app", 482, "Fix login redirect", author: "alex", roles: [.author]) {
        $0.reviewDecision = "CHANGES_REQUESTED"
        $0.reviewers = [ReviewSummary(login: "sam", state: "CHANGES_REQUESTED", submittedAt: now.addingTimeInterval(-40 * 60), requested: false)]
        $0.events = [event("G2a", "G2", .reviewChangesRequested, "sam", minutesAgo: 40, "Handle the expired session case too.")]
    }

    /// Yours, approved and green: "Approved · Ready to merge", already read.
    private static let merge = pr("G3", "acme/web-app", 479, "Update the onboarding copy", author: "alex", roles: [.author]) {
        $0.reviewDecision = "APPROVED"
        $0.reviewers = [ReviewSummary(login: "jordan", state: "APPROVED", submittedAt: now.addingTimeInterval(-90 * 60), requested: false)]
        $0.events = [event("G3a", "G3", .reviewApproved, "jordan", minutesAgo: 90, "Looks good.")]
        $0.lastReadAt = now
    }

    /// Your question in a watched repository, with a reply.
    private static let question = pr("G4", "acme/api", 57, "How do I raise the export limit?", author: "alex", roles: [.author]) {
        ($0.isDiscussion, $0.category) = (true, "Q&A")
        $0.events = [event("reply:G4a", "G4", .comment, "riley", minutesAgo: 6, "Set EXPORT_LIMIT, then restart the worker.")]
    }

    private static let mergedByOther = pr("G5", "acme/web-app", 471, "Remove the old theme switch", author: "alex", roles: [.author]) {
        $0.state = .merged
        $0.events = [event("G5a", "G5", .merged, "jordan", minutesAgo: 3)]
    }

    // MARK: pictures

    private func row(_ pr: TrackedPR) -> some View {
        PDRow(LookRow.content(pr, account: nil, counting: Set(NeedReason.counted), now: Self.now), size: .dense).pdCard()
    }

    /// A list section's heading, "To Review 1".
    private func header(_ title: String, _ count: Int) -> some View {
        (Text(title) + Text(verbatim: "  \(count)").foregroundStyle(Theme.look.secondaryInk)).font(PDType.font(13, .heavy)).foregroundStyle(Theme.look.ink)
    }

    private func card<Content: View>(@ViewBuilder _ content: () -> Content) -> some View {
        content()
            .background(Theme.look.window)
            .clipShape(RoundedRectangle(cornerRadius: 12))
            .overlay(RoundedRectangle(cornerRadius: 12).strokeBorder(Theme.look.stroke))
    }

    private var newItems: some View {
        card {
            VStack(alignment: .leading, spacing: 8) {
                HStack(spacing: 8) {
                    Text(verbatim: "PullPing · Personal").font(PDType.heading).foregroundStyle(Theme.look.accent)
                    Text(verbatim: "2 new").font(PDType.font(11.5, .bold)).foregroundStyle(Theme.look.onAccent)
                        .padding(.horizontal, 8).frame(height: 24).background(Capsule().fill(Theme.look.accent))
                    Spacer()
                }
                .padding(.horizontal, 10).frame(height: 42).background(Theme.look.hero)
                VStack(alignment: .leading, spacing: 8) {
                    HStack(spacing: 6) {
                        Circle().fill(Theme.look.accent).frame(width: 7, height: 7)
                        Text("Only what is new").foregroundStyle(Theme.look.ink)
                        Spacer()
                        Text("Mark All as Read").foregroundStyle(Theme.look.accent)
                        Text("Show All").foregroundStyle(Theme.look.accent).padding(.leading, 8)
                    }
                    .font(PDType.font(12, .bold))
                    row(Self.review)
                    row(Self.fix)
                }
                .padding(.horizontal, 9).padding(.bottom, 9)
            }
        }
        .frame(width: 380)
        .fixedSize(horizontal: false, vertical: true)
    }

    private var menuBar: some View {
        let prs = [Self.review, Self.fix, Self.merge]
        return VStack(alignment: .trailing, spacing: 6) {
            HStack(spacing: 14) {
                Image(systemName: "wifi")
                HStack(spacing: 3) { Image(systemName: "arrow.triangle.pull"); Text(verbatim: "\(prs.count)").monospacedDigit() }
                    .padding(.horizontal, 6).padding(.vertical, 2)
                    .background(.quaternary, in: RoundedRectangle(cornerRadius: 4))
                Text("Mon 9:41")
            }
            .font(.system(size: 13))
            .padding(.horizontal, 12).frame(height: 24)
            .frame(maxWidth: .infinity, alignment: .trailing)
            .background(.bar)
            card {
                VStack(alignment: .leading, spacing: 5) {
                    HStack(spacing: 10) {
                        PDRing([PDCount(.fix, 1), PDCount(.turn, 1), PDCount(.ready, 1)], size: 34)
                        Text(verbatim: LookText.headline(needs: prs.count, open: 5, accounts: true, firstSync: false, failed: false)).font(PDType.font(15, .heavy))
                            .foregroundStyle(Theme.look.ink)
                        Spacer()
                    }
                    .padding(.horizontal, 10).frame(height: 46).background(Theme.look.hero)
                    VStack(alignment: .leading, spacing: 5) {
                        header("To Review", 1)
                        row(Self.review)
                        header("Your Pull Requests", 2)
                        row(Self.fix)
                    }
                    .padding(.horizontal, 9).padding(.bottom, 9)
                }
            }
            .frame(width: 350)
            .fixedSize(horizontal: false, vertical: true)
            .padding(.trailing, 50)
        }
        .padding(.top, 4)
        .frame(maxHeight: .infinity, alignment: .top)
    }

    private var accounts: some View {
        VStack(alignment: .leading, spacing: 8) {
            Text("Accounts").font(.headline)
            VStack(spacing: 0) {
                accountRow("alex", label: "Personal")
                Divider().padding(.leading, 44)
                accountRow("alex-work", label: "Work")
            }
            .background(.background.secondary, in: RoundedRectangle(cornerRadius: 8))
            .overlay(RoundedRectangle(cornerRadius: 8).strokeBorder(.separator))
            HStack {
                Text("Tokens are stored in your login keychain.").font(.caption).foregroundStyle(.secondary)
                Spacer()
                Button("Add Account…") {}
            }
        }
        .frame(width: 460)
    }

    /// The Watched Repositories rows of Settings › Repositories.
    private var repositories: some View {
        VStack(alignment: .leading, spacing: 8) {
            Text("Watched Repositories").font(.headline)
            VStack(spacing: 0) {
                repositoryRow("My Repositories", level: "New Items")
                Divider().padding(.leading, 10)
                repositoryRow("acme/web-app", level: "Everything")
            }
            .background(.background.secondary, in: RoundedRectangle(cornerRadius: 8))
            .overlay(RoundedRectangle(cornerRadius: 8).strokeBorder(.separator))
        }
        .frame(width: 440)
    }

    /// The first rows of Settings › Automations › Limits, with their defaults.
    private var limits: some View {
        PDGroup("Limits") {
            ForEach([Limit.maxRunsPerPR, .minutesBetweenRuns, .failedStarts], id: \.self) { limit in
                PDLine(limit.title()) {
                    HStack(spacing: 8) {
                        if limit == .maxRunsPerPR { Picker(limit.title(), selection: .constant(0)) { Text("At most").tag(0) }.labelsHidden().fixedSize() }
                        NumberField(limit.title(), value: .constant(limit.builtIn), in: limit.range, unit: limit.unit(limit.builtIn))
                    }
                }
            }
        }
        .frame(width: 460)
    }

    private func repositoryRow(_ name: String, level: String) -> some View {
        HStack(spacing: 8) {
            Text(verbatim: name)
            Spacer(minLength: 8)
            Picker("Notify about", selection: .constant(level)) { Text(verbatim: level).tag(level) }.labelsHidden().fixedSize()
            Button("Events…") {}
        }
        .padding(.horizontal, 10).padding(.vertical, 8)
    }

    private func accountRow(_ login: String, label: String) -> some View {
        HStack(spacing: 10) {
            Image(systemName: "person.crop.circle.fill").font(.title2).foregroundStyle(.secondary).frame(width: 24)
            VStack(alignment: .leading, spacing: 2) {
                Text(verbatim: "@\(login)")
                Label("Connected", systemImage: "checkmark.circle").font(.caption).foregroundStyle(.secondary)
            }
            Spacer(minLength: 8)
            Text(label)
                .padding(.horizontal, 6).padding(.vertical, 2)
                .frame(width: 96, alignment: .leading)
                .background(.background, in: RoundedRectangle(cornerRadius: 5))
                .overlay(RoundedRectangle(cornerRadius: 5).strokeBorder(.separator))
            Toggle("Enabled", isOn: .constant(true)).labelsHidden().toggleStyle(.switch).controlSize(.mini)
            Button("Remove…") {}
        }
        .padding(.horizontal, 10).padding(.vertical, 8)
    }

    private var needsMe: some View {
        card {
            VStack(alignment: .leading, spacing: 4) {
                header("To Review", 1)
                row(Self.review)
                header("Your Pull Requests", 2)
                row(Self.fix)
                row(Self.merge)
            }
            .padding(10)
        }
        .frame(width: 440)
    }

    private func panel(_ pr: TrackedPR, actions: [PanelAction] = [], starts: (line: RunLine, actions: [PanelAction])? = nil) -> some View {
        let model = PanelModel(pr: pr, events: pr.events, alert: true, account: "@alex", actions: actions)
        model.starts = starts
        return NotificationContent(model: model, onOpen: {}, onSnooze: { _ in }, onMute: {}, onDismiss: {}, onHover: { _ in }, forceExpanded: true)
            .frame(height: 200, alignment: .top)  // the card, not the panel's empty room below it
    }

    private var notifications: some View {
        panel(Self.review)
    }

    private var window: some View {
        HStack(spacing: 0) {
            VStack(alignment: .leading, spacing: 7) {
                Text("All Accounts").font(.caption.weight(.semibold)).foregroundStyle(.secondary)
                sidebarRow(.needsMe, count: 3, selected: true)
                sidebarRow(.myPRs, count: 2)
                sidebarRow(.reviews, count: 1)
                sidebarRow(.issues)
                sidebarRow(.watching)
                sidebarRow(.closed)
                Label("Activity", systemImage: "clock.arrow.circlepath").padding(.horizontal, 6)
                Spacer(minLength: 0)
            }
            .font(.callout)
            .padding(10)
            .frame(width: 180)
            .background(.background.secondary)
            Divider()
            VStack(alignment: .leading, spacing: 4) {
                header("To Review", 1)
                row(Self.review)
                header("Your Pull Requests", 2)
                row(Self.fix)
                Spacer(minLength: 0)
            }
            .padding(10)
        }
        .frame(width: 500, height: 230)
        .background(.background)
        .clipShape(RoundedRectangle(cornerRadius: 10))
        .overlay(RoundedRectangle(cornerRadius: 10).strokeBorder(.separator))
    }

    private func sidebarRow(_ filter: Filter, count: Int = 0, selected: Bool = false) -> some View {
        HStack {
            Label(filter.title, systemImage: filter.symbol)
            Spacer()
            if count > 0 { Text(verbatim: "\(count)").foregroundStyle(.secondary).monospacedDigit() }
        }
        .padding(.horizontal, 6).padding(.vertical, 2)
        .background(selected ? Color.primary.opacity(0.1) : .clear, in: RoundedRectangle(cornerRadius: 5))
    }

    private var remindMe: some View {
        // The row you right-clicked, its menu at the click and Remind Me's submenu.
        ZStack(alignment: .topLeading) {
            card { row(Self.fix).padding(.horizontal, 10).padding(.vertical, 6) }
                .frame(width: 320)
            menu([("Open in Browser", false, false), ("Mark as Read", false, false), ("Remind Me", true, true),
                  ("Mute", false, false), ("Mute acme/web-app", false, false), ("Dismiss", false, false),
                  ("Snooze Notifications", true, false), ("Run Automation", true, false), ("—", false, false),
                  ("Stop Tracking", false, false)], dimmed: ["Run Automation"])  // dimmed without rules
                .frame(width: 190)
                .offset(x: 120, y: 40)
            menu([("In 1 Hour", false, false), ("In 3 Hours", false, false), ("Tomorrow at 9:00", false, true),
                  ("Next Week at 9:00", false, false), ("—", false, false), ("Custom…", false, false)])
                .frame(width: 150)
                .offset(x: 306, y: 80)
        }
        .frame(width: 470, height: 240, alignment: .topLeading)
    }

    /// A drawn menu: (title, submenu, highlighted); "—" is a separator.
    private func menu(_ items: [(String, Bool, Bool)], dimmed: Set<String> = []) -> some View {
        VStack(alignment: .leading, spacing: 0) {
            ForEach(Array(items.enumerated()), id: \.offset) { _, item in
                if item.0 == "—" {
                    Divider().padding(.vertical, 3)
                } else {
                    HStack {
                        Text(item.0).foregroundStyle(item.2 ? AnyShapeStyle(.white) : dimmed.contains(item.0) ? AnyShapeStyle(.tertiary) : AnyShapeStyle(.primary))
                            .lineLimit(1)
                        Spacer(minLength: 4)
                        if item.1 { Image(systemName: "chevron.right").font(.caption).foregroundStyle(item.2 ? AnyShapeStyle(.white) : AnyShapeStyle(.secondary)) }
                    }
                    .font(.system(size: 13))
                    .padding(.horizontal, 8).frame(height: 20)
                    .background(item.2 ? Color.accentColor : .clear, in: RoundedRectangle(cornerRadius: 4))
                }
            }
        }
        .padding(5)
        .background(.regularMaterial, in: RoundedRectangle(cornerRadius: 8))
        .overlay(RoundedRectangle(cornerRadius: 8).strokeBorder(.separator))
        .shadow(color: .black.opacity(0.15), radius: 6, y: 2)
    }

    /// A real panel of `c` in `style`, as it first appears (Capsule and Island collapsed), without its transparent inset.
    private func popup(_ c: PopupCase, _ style: AlertStyle, scale: CGFloat) -> some View {
        let model = PanelModel.sample(c)
        model.style = style
        let view = NotificationContent(model: model, onOpen: {}, onSnooze: { _ in }, onMute: {}, onDismiss: {}, onHover: { _ in })
        // An open card sizes to its text inside the panel's frame: the sample's card is under 215 pt.
        let height = style.notice.collapsedHeight ?? 215
        return view
            .frame(width: Theme.panelWidth, height: height, alignment: .top)
            .scaleEffect(scale, anchor: .topLeading)
            .frame(width: Theme.panelWidth * scale, height: height * scale, alignment: .topLeading)
    }

    /// The default ladder (each style with the cases it covers) beside the real rows of Settings › Pop-ups.
    private var popupLadder: some View {
        HStack(alignment: .top, spacing: 12) {
            VStack(alignment: .leading, spacing: 8) {
                ForEach([(AlertStyle.island, PopupCase.direct, "every case"), (.hairline, .review, "a choice"),
                         (.capsule, .fix, "a choice")], id: \.0) { style, c, cases in
                    VStack(alignment: .leading, spacing: 3) {
                        (Text(style.name).fontWeight(.semibold) + Text(verbatim: " · \(cases)").foregroundStyle(.secondary)).font(.caption)
                        popup(c, style, scale: style == .capsule ? 0.38 : 0.3)
                    }
                }
            }
            .padding(.top, 22)  // level with the form's first row
            VStack(spacing: 14) {
                PDGroup { PopupStyleRows(styles: .constant([:])) }
                PDGroup { GroupRowsPicker(rows: .constant(.clickToExpand)) }
            }
            .frame(width: 560, height: 450, alignment: .top)
            .scaleEffect(0.54, anchor: .topLeading)
            .frame(width: 560 * 0.54, height: 450 * 0.54, alignment: .topLeading)
        }
    }

    private var agents: some View {
        VStack(spacing: 4) {
            HStack(spacing: 10) {  // Settings › Automations › Handle with Agent, with its defaults
                VStack(alignment: .leading, spacing: 2) {
                    Text("Handle with Agent").fontWeight(.semibold)
                    Text(verbatim: "claude in Terminal · {repo_dir}").font(.caption).foregroundStyle(.secondary)
                }
                Spacer(minLength: 8)
                Toggle("Handle with Agent", isOn: .constant(true)).labelsHidden().toggleStyle(.switch).controlSize(.mini)
                Button("Edit…") {}
            }
            .padding(.horizontal, 12).padding(.vertical, 8)
            .frame(width: Theme.panelWidth)
            .background(.background.secondary, in: RoundedRectangle(cornerRadius: 8))
            .overlay(RoundedRectangle(cornerRadius: 8).strokeBorder(.separator))
            panel(Self.review, actions: Self.handle)
        }
    }
}

/// Activity's Notifications with a missed review request open, drawn by the page itself from made-up entries.
private struct NoticesPicture: View {
    @State private var feed = NoticeFeed(history: Self.sample())
    private static let open = UUID()

    private static func sample() -> NoticeHistory {
        let history = NoticeHistory(url: nil), now = Date()
        func add(_ id: UUID, _ kind: String, _ title: String, _ place: String, _ steps: [(Double, NoticeStep.What, NoticeStep.Who, String?)]) {
            history.beginNow(NoticeEntry(id: id, kind: kind, title: title, place: place, steps: steps.map { step in
                NoticeStep(at: now.addingTimeInterval(-step.0 * 60), what: step.1, who: step.2, code: step.3)
            }))
        }
        add(UUID(), "pull", "Cache the widget list", "octo-org/widgets #31 · CI failed", [(70, .shown, .app, nil), (69, .acted, .you, "opened")])
        add(open, "pull", "Retry the upload after a timeout", "octo-org/widgets #42 · Review requested", [(20, .shown, .app, nil), (19.8, .timedOut, .app, nil)])
        return history
    }

    var body: some View {
        NoticeHistoryPage(feed: feed, app: NoticeHistoryApp(
            live: { entry in
                guard entry.id == Self.open else { return NoticeLive() }
                return NoticeLive(buttons: [
                    NoticeButton(id: "resume", title: "Resume Session", symbol: "play.fill", prominent: true) {},
                    NoticeButton(id: "open", title: "Open", symbol: "arrow.up.right.square") {},
                    NoticeButton(id: "snooze", title: "Snooze", symbol: "moon.zzz", menu: [])
                ])
            },
            words: PullNotices.words, icon: { _ in PDKind.pullRequest.icon }), days: 30, search: .constant(""))
            .environment(\.pdTheme, Theme.look)
            .frame(width: 560, height: 384, alignment: .top)
            .scaleEffect(0.65, anchor: .top)
            .frame(width: 364, height: 250, alignment: .top)
            .clipShape(RoundedRectangle(cornerRadius: PDRadius.card, style: .continuous))
            .allowsHitTesting(false)
            .onAppear { feed.openID = Self.open }
    }
}
