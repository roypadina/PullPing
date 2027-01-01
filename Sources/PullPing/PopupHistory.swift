import Foundation

/// The notification recorder. A ticket lets a result arrive before a row finishes waiting for the pointer.
@MainActor
final class PopupHistory {
    @MainActor final class Ticket {
        let proposed = UUID()
        private(set) var id: UUID?
        private(set) var settled = false
        /// Clicked in the history: what comes of it shows on its own pop-up only, never on a newer one about the same item.
        let fromHistory: Bool
        private var events: Set<String> = []
        private var waiting: [(UUID?, Set<String>) -> Void] = []

        init(id: UUID? = nil, fromHistory: Bool = false) {
            self.id = id
            self.fromHistory = fromHistory
            settled = id != nil
        }

        func whenSettled(_ action: @escaping (UUID?, Set<String>) -> Void) {
            if settled { action(id, events) } else { waiting.append(action) }
        }

        func finish(_ id: UUID?, events: Set<String> = []) {
            guard !settled else { return }
            self.id = id
            self.events = events
            settled = true
            let actions = waiting
            waiting = []
            for action in actions { action(id, events) }
        }
    }

    struct Note {
        let kind: String
        let title: String?
        let place: String
        let refs: [String: String]
        /// The run that failed, when no other entry has it.
        let failure: NoticeStep?

        init(_ kind: String, title: String? = nil, pr: TrackedPR? = nil, refs: [String: String] = [:], failure: NoticeStep? = nil) {
            self.failure = failure
            self.kind = kind
            self.title = title
            place = pr.map { "\($0.repo) #\($0.number)" } ?? ""
            var refs = refs
            if let pr {
                refs["item"] = pr.id
                refs["account"] = pr.accountID.uuidString
                refs["ref"] = "\(pr.repo)#\(pr.number)"
                refs["itemKind"] = pr.isIssue ? "issue" : pr.isDiscussion ? "discussion" : "pull"
                refs["last"] = pr.events.last.map(PopupHistory.key)
            }
            self.refs = refs
        }
    }

    let file: NoticeHistory
    lazy var feed = NoticeFeed(history: file)
    var enabled = true
    var fromCLI = false
    private(set) var clicked: UUID?
    private var buttonRecorded = false
    private var inHistory = false
    /// The click left a step, or took a ticket that will.
    private var answered = false
    private var byEvent: [String: UUID] = [:]
    private var byNotice: [UUID: Set<String>] = [:]
    private var pending: [String: Ticket] = [:]
    private var indexing = false
    private var startupTickets: [String: [(ticket: Ticket, live: UUID?)]] = [:]
    private var updates: [String: UUID] = [:]
    private var notes: [String: UUID] = [:]
    var deliveries: [String: Ticket] = [:]
    var deliveryFailures: Set<String> = []
    /// Deliveries a click on their note tries again: that attempt is the note's and the user's, not the first event's.
    var retried: Set<String> = []
    var backgrounds: [String: Ticket] = [:]

    init(url: URL?) { file = NoticeHistory(url: url) }

    func start(days: Int, keeping snoozed: Set<UUID>, activity: URL?) {
        // The app can show a row during startup. The file keeps the order: its steps come after the interruption.
        indexing = true
        file.interruptOpen(where: { !snoozed.contains($0.id) })
        let file = file
        Task { [weak self] in
            let loaded = await Task.detached(priority: .utility) {
                _ = try? file.trim(days: days)
                return (file.loadNow(), activity.map(ActivityLog.read) ?? [])
            }.value
            guard let self else { return }
            self.restoreIndex(loaded.0.entries, activity: loaded.1)
            self.indexing = false
            for (key, waiting) in self.startupTickets {
                for (ticket, live) in waiting { ticket.finish(self.byEvent[key] ?? live) }
            }
            self.startupTickets.removeAll()
        }
    }

    func trim(days: Int, now: Date) {
        guard enabled, !indexing else { return }
        let file = file
        Task.detached(priority: .utility) { _ = try? file.trim(days: days, now: now) }
    }

    func restoreIndex(_ entries: [NoticeEntry], activity: [ActivityEntry]) {
        let ids = Set(entries.map(\.id))
        let rows = Dictionary(grouping: activity.filter { $0.notice.map(ids.contains) == true }, by: { $0.notice! })
        var restored: [String: (id: UUID, at: Date)] = [:]
        for entry in entries.sorted(by: { ($0.lastShown ?? .distantPast) > ($1.lastShown ?? .distantPast) }) {
            if let key = Self.noteKey(entry), notes[key] == nil { notes[key] = entry.id }
            let at = entry.lastShown ?? entry.steps.first?.at ?? .distantPast
            var keys = Self.keys(entry)
            for row in rows[entry.id] ?? [] {
                guard row.kind == .event, let item = row.prID, let event = row.eventID else { continue }
                let key = PullNotices.eventKey(prID: item, eventID: event)
                keys.insert(key)
                if (restored[key]?.at ?? .distantPast) <= row.at { restored[key] = (entry.id, row.at) }
            }
            for key in keys where (restored[key]?.at ?? .distantPast) <= at { restored[key] = (entry.id, at) }
            byNotice[entry.id, default: []].formUnion(keys)
        }
        for (key, value) in restored where byEvent[key] == nil { byEvent[key] = value.id }
    }

    private static func keys(_ entry: NoticeEntry) -> Set<String> {
        Set((entry.refs["events"] ?? "").split(separator: ",").map(String.init))
    }

    func known(_ entry: NoticeEntry) -> Set<String> {
        Self.keys(entry).union(byNotice[entry.id] ?? [])
    }

    func reserve(_ events: [PREvent]) {
        guard enabled else { return }
        for (_, group) in Dictionary(grouping: events, by: \.prID) {
            let ticket = Ticket()
            for event in group { pending[Self.key(event)] = ticket }
        }
    }

    func take(_ events: [PREvent]) -> Ticket {
        var reservation: Ticket?
        for event in events {
            let ticket = pending.removeValue(forKey: Self.key(event))
            if reservation == nil { reservation = ticket }
        }
        return reservation ?? Ticket()
    }

    /// The entry whose button is running.
    var click: Ticket? { clicked.map { Ticket(id: $0, fromHistory: inHistory) } }

    func ticket(prID: String, event: PREvent?, live: UUID?) -> Ticket? {
        guard enabled else { return nil }
        if let click {
            answered = true
            return click
        }
        if let event {
            let key = PullNotices.eventKey(prID: prID, eventID: event.id)
            if let ticket = pending[key] {
                let eventTicket = Ticket()
                ticket.whenSettled { id, keys in eventTicket.finish(keys.contains(key) ? id : nil) }
                return eventTicket
            }
            if let id = byEvent[key] { return Ticket(id: id) }
            if indexing {
                let ticket = Ticket()
                startupTickets[key, default: []].append((ticket, live))
                return ticket
            }
        }
        return live.map { Ticket(id: $0) }
    }

    nonisolated static func key(_ event: PREvent) -> String {
        PullNotices.eventKey(prID: event.prID, eventID: event.id)
    }

    /// The pop-up an Activity row belongs to: its own link, else the one that showed exactly this event. Never by time.
    func notice(of row: ActivityEntry) -> UUID? {
        row.notice ?? row.prID.flatMap { item in row.eventID.flatMap { byEvent[PullNotices.eventKey(prID: item, eventID: $0)] } }
    }

    func index(_ events: [PREvent], on id: UUID) {
        guard enabled else { return }
        for event in events {
            let key = Self.key(event)
            byEvent[key] = id
            byNotice[id, default: []].insert(key)
        }
    }

    private static func noteKey(_ entry: NoticeEntry) -> String? {
        switch entry.kind {
        case "draft": return entry.refs["run"].map { "draft:\($0)" }
        case "delivery": return entry.refs["delivery"].map { "delivery:\($0)" }
        default: return nil
        }
    }

    func noteID(kind: String, key: String) -> UUID? { notes["\(kind):\(key)"] }

    /// A note ends once.
    func takeNote(kind: String, key: String) -> UUID? { notes.removeValue(forKey: "\(kind):\(key)") }

    func begin(_ entry: NoticeEntry, _ step: NoticeStep) {
        guard enabled else { return }
        if let key = Self.noteKey(entry) { notes[key] = entry.id }
        var entry = entry
        entry.steps = [step]
        file.begin(entry)
    }

    func beginItem(_ id: UUID, pr: TrackedPR, events: [PREvent], _ step: NoticeStep) {
        begin(PullNotices.entry(id: id, pr: pr, events: events, panelTitle: { $0.panelTitle }), step)
        index(events, on: id)
    }

    /// A snoozed pop-up is back. Its entry may have been cleared meanwhile: then it starts again.
    func present(_ id: UUID, pr: TrackedPR, events: [PREvent]) {
        guard enabled else { return }
        file.present(PullNotices.entry(id: id, pr: pr, events: events, panelTitle: { $0.panelTitle }))
        index(events, on: id)
    }

    func step(_ id: UUID?, _ step: NoticeStep) {
        guard enabled, let id else { return }
        if id == clicked { answered = true }
        file.step(id, step)
    }

    func step(_ ticket: Ticket?, _ step: NoticeStep) {
        ticket?.whenSettled { [weak self] id, _ in self?.step(id, step) }
    }

    func phone(_ ticket: Ticket, event: PREvent, sent: Bool) {
        let key = Self.key(event)
        let step = NoticeStep(what: sent ? .phoneSent : .phoneFailed, who: .app)
        ticket.whenSettled { [weak self] id, events in
            if events.contains(key) { self?.step(id, step) }
        }
    }

    func gesture(_ what: NoticeStep.What, _ code: String? = nil, name: String? = nil, until: Date? = nil) -> NoticeStep {
        NoticeStep(what: what, who: fromCLI ? .elsewhere : .you, code: code, name: name, until: until)
    }

    func gesture(on id: UUID?, _ step: NoticeStep) {
        if buttonRecorded, id == clicked { return }
        self.step(id, step)
    }

    /// Only around a button's own action, never around a menu that is open: what else happens meanwhile is not this entry's.
    /// `name`: the button's, for an action that leaves no step of its own (a search, a run that was refused without a word).
    func withNotice(_ id: UUID?, button: Bool = false, inHistory: Bool = false, name: String? = nil, _ run: () -> Void) {
        guard let id else { return run() }
        let previous = (clicked, buttonRecorded, self.inHistory, answered)
        (clicked, buttonRecorded, self.inHistory, answered) = (id, button, inHistory || self.inHistory, button)
        run()
        // A Resume button can name its session by the id, which stays out of the file.
        if let name, !answered { step(id, gesture(.acted, "button", name: name.hasPrefix("Resume ") ? "Resume Session" : name)) }
        (clicked, buttonRecorded, self.inHistory, answered) = (previous.0, previous.1, previous.2, previous.3 || answered && id == previous.0)
    }

    func update(_ version: String, _ event: UpdateNotice.Event) {
        switch event {
        case .shown:
            if let id = updates[version] {
                step(id, NoticeStep(what: .shownAgain, who: .app, code: "updateShown"))
            } else {
                let id = UUID()
                updates[version] = id
                begin(PullNotices.note(id: id, kind: "update", title: "PullPing \(version) is available", refs: ["version": version]),
                      NoticeStep(what: .shown, who: .app, code: "updateShown"))
            }
        // The updater's own window can still say Later: the entry goes on.
        case .openedWhatsNew: step(clicked ?? updates[version], gesture(.acted, "updateOpened"))
        case .closed: step(updates.removeValue(forKey: version), gesture(.closed, "updateClosed"))
        case .later(let until): step(updates[version], gesture(.snoozed, "updateLater", until: until))
        }
    }
}
